using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace CleanupUtility.Core;

public sealed class AutoCleanResult
{
    public long FreedNow { get; set; }
    public long HeldInVault { get; set; }
    public long Purged { get; set; }
    public List<Snapshot> Snapshots { get; } = new();
    public string Summary { get; set; } = "";
}

/// <summary>
/// The hands-free run: purge expired vault items, clean junk, optionally vault low-risk
/// recommendations, then make room if the drive is still nearly full. Runs at background
/// priority so it never slows down what you are doing.
/// </summary>
public static class AutoClean
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetPriorityClass(IntPtr process, uint priority);
    private const uint ProcessModeBackgroundBegin = 0x00100000; // low CPU, disk and memory priority

    /// <summary>Categories safe enough to move to the vault without asking (they stay restorable).</summary>
    private static readonly HashSet<string> HandsFreeCategories = new()
        { "Old installer", "Extracted archive", "Leftover file", "Duplicate", "Build output", "Node packages" };

    public static AutoCleanResult Run(Settings s, Action<string>? status, CancellationToken ct)
    {
        SetPriorityClass(GetCurrentProcess(), ProcessModeBackgroundBegin);
        var result = new AutoCleanResult();
        var drives = s.AutoCleanRoots();
        ActivityLog.Write($"Auto Clean started on {(drives.Count == 0 ? "no drives" : string.Join(", ", drives.Select(d => d.TrimEnd('\\'))))}.");

        // Already-cleaned items finishing their keep period are emptied on every drive, so an
        // unticked drive's vault never sits there forever.
        status?.Invoke("Removing vault items past their keep period");
        result.Purged += SnapshotStore.PurgeExpired();

        var rules = JunkCatalog.Rules.Where(r => !s.AutoSkipRules.Contains(r.Id)).ToList();
        var junk = Cleaner.CleanJunk(rules, s.JunkKeepDays, SnapshotKind.AutoClean, status, ct, drives);
        if (junk.Snapshot.Items.Count > 0) result.Snapshots.Add(junk.Snapshot);
        result.FreedNow += junk.FreedNow;
        result.HeldInVault += junk.HeldInVault;

        if (s.AutoRemoveRecommendations)
        {
            var loc = new KnownLocations();
            var usage = UsageSignals.Load();
            var targets = new List<RemovalTarget>();
            foreach (var root in drives)
            {
                status?.Invoke($"Scanning {root} for old leftovers");
                var scan = new DiskScanner().Scan(root, 1 << 20, null, ct);
                var recs = new Recommender(loc, usage).Build(scan, status, ct);
                targets.AddRange(recs
                    .Where(r => r.Risk == Risk.Low && r.Score >= s.AutoRecommendationMinScore && HandsFreeCategories.Contains(r.Category))
                    .Where(r => !loc.IsCloudSynced(r.Path))
                    .Select(r => new RemovalTarget(r.Path, r.IsFolder, r.Size, string.Join("; ", r.Reasons))));
            }
            if (targets.Count > 0)
            {
                var removed = Cleaner.Remove(targets, s.RemovedKeepDays, SnapshotKind.AutoClean,
                    "Auto Clean: old leftovers", loc, status, ct);
                if (removed.Snapshot.Items.Count > 0) result.Snapshots.Add(removed.Snapshot);
                result.FreedNow += removed.FreedNow;
                result.HeldInVault += removed.HeldInVault;
            }
        }

        // Last resort: a nearly full drive is worse than losing the undo for old cleanups.
        if (s.EmergencyFreeGb > 0)
        {
            long want = (long)s.EmergencyFreeGb << 30;
            foreach (var root in drives)
            {
                try
                {
                    if (new DriveInfo(root).AvailableFreeSpace < want)
                        result.Purged += SnapshotStore.PurgeForSpace(root, want);
                }
                catch (IOException) { } // unplugged mid-run
            }
        }

        result.Summary = $"Freed {Fmt.Size(result.FreedNow + result.Purged)}" +
            (result.HeldInVault > 0 ? $", {Fmt.Size(result.HeldInVault)} kept restorable in the vault" : "") + ".";
        s.LastAutoCleanUtc = DateTime.UtcNow;
        s.LastAutoCleanSummary = result.Summary;
        s.Save();
        ActivityLog.Write("Auto Clean finished. " + result.Summary);
        return result;
    }

    /// <summary>
    /// Should a wake-up (scheduled time or logon) clean now? Yes when the schedule interval has
    /// passed since the last run, or at any time when an internal drive Auto Clean may clean is
    /// low on space. (Small USB sticks are often nearly full; that alone shouldn't wake it.)
    /// </summary>
    public static bool IsDue(Settings s)
    {
        if (s.AutoCleanRoots().Count == 0) return false;
        var interval = s.Schedule == AutoSchedule.Daily ? TimeSpan.FromHours(20) : TimeSpan.FromDays(6.5);
        if (s.LastAutoCleanUtc is not { } last || DateTime.UtcNow - last >= interval) return true;
        if (s.LowSpaceGb <= 0) return false;
        long low = (long)s.LowSpaceGb << 30;
        return Drives.Usable().Where(d => d.DriveType == DriveType.Fixed && s.AutoCleanAllows(d))
            .Any(d => { try { return d.AvailableFreeSpace < low; } catch (IOException) { return false; } });
    }
}

/// <summary>Registers Auto Clean with Windows Task Scheduler for the current user (no administrator needed).</summary>
public static class AutoCleanSchedule
{
    public const string TaskName = "Reclaimer Auto Clean";
    /// <summary>The task's name before the rename; removed whenever the new one is set up.</summary>
    private const string LegacyTaskName = "Cleanup Utility Auto Clean";

    public static bool Register(Settings s, string exePath, out string error)
    {
        var start = DateTime.Today.AddHours(s.ScheduleHour);
        var calendar = s.Schedule == AutoSchedule.Daily
            ? "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>"
            : "<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><Sunday /></DaysOfWeek></ScheduleByWeek>";
        var exe = SecurityElement.Escape(exePath);
        // Scoped to this user: a logon trigger for "any user" would need administrator rights.
        var user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);

        // Missed runs (PC off) happen as soon as possible; never on battery; one hour limit; low priority.
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Cleans junk files. Runs locally; nothing is sent anywhere.</Description></RegistrationInfo>
              <Triggers>
                <CalendarTrigger><StartBoundary>{start:yyyy-MM-ddTHH:mm:ss}</StartBoundary><Enabled>true</Enabled>{calendar}</CalendarTrigger>
                <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT10M</Delay></LogonTrigger>
              </Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>true</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <ExecutionTimeLimit>PT1H</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{exe}</Command><Arguments>--auto</Arguments></Exec>
              </Actions>
            </Task>
            """;
        // Both triggers run the same command; AutoClean.IsDue() decides whether a wake-up cleans.
        var file = Path.Combine(Path.GetTempPath(), $"reclaimer-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            bool ok = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out error);
            if (ok) RemoveLegacy();
            return ok;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    public static bool Unregister(out string error)
    {
        RemoveLegacy();
        return RunSchtasks($"/Delete /TN \"{TaskName}\" /F", out error);
    }

    private static void RemoveLegacy()
    {
        if (RunSchtasks($"/Query /TN \"{LegacyTaskName}\"", out _))
            RunSchtasks($"/Delete /TN \"{LegacyTaskName}\" /F", out _);
    }

    public static bool IsRegistered() => RunSchtasks($"/Query /TN \"{TaskName}\"", out _);

    private static bool RunSchtasks(string args, out string error)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        error = err.Trim();
        return p.ExitCode == 0;
    }
}
