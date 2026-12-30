using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanupUtility.Core;

/// <summary>
/// Everything the app writes lives under %LOCALAPPDATA%\CleanupUtility (plus a hidden
/// .cleanup-vault folder at the root of other drives you clean). Nothing is sent anywhere.
/// </summary>
public static class AppPaths
{
    /// <summary>CLEANUP_UTILITY_DATA overrides the location, so tests never touch real snapshots.</summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("CLEANUP_UTILITY_DATA") is { Length: > 0 } d
        ? Path.GetFullPath(d)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanupUtility");

    public static string SnapshotsDir => Path.Combine(DataDir, "snapshots");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "activity.log");
    public const string OtherDriveVaultName = ".cleanup-vault";

    /// <summary>
    /// The vault folder on the same drive as <paramref name="path"/>, so moving a file
    /// into it is an instant rename and never a copy.
    /// </summary>
    public static string VaultRootFor(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path))!;
        var dataRoot = Path.GetPathRoot(DataDir)!;
        return string.Equals(root, dataRoot, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(DataDir, "vault")
            : Path.Combine(root, OtherDriveVaultName);
    }

    public static IEnumerable<string> AllVaultRoots()
    {
        yield return Path.Combine(DataDir, "vault");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            var v = Path.Combine(d.RootDirectory.FullName, OtherDriveVaultName);
            if (Directory.Exists(v)) yield return v;
        }
    }
}

/// <summary>Plain-text activity log you can open and read.</summary>
public static class ActivityLog
{
    private static readonly object Gate = new();

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
        }
        catch (IOException) { /* logging must never break a cleanup */ }
        catch (UnauthorizedAccessException) { }
    }
}

public enum AutoSchedule { Daily, Weekly }

public sealed class Settings
{
    // Auto Clean
    public bool AutoCleanEnabled { get; set; }
    public AutoSchedule Schedule { get; set; } = AutoSchedule.Daily;
    public int ScheduleHour { get; set; } = 12;
    /// <summary>Auto Clean also runs when free space on the system drive drops below this (GB). 0 = off.</summary>
    public int LowSpaceGb { get; set; } = 10;
    public bool NotifyAfterAutoClean { get; set; } = true;
    /// <summary>Junk rules Auto Clean leaves alone. The Recycle Bin is skipped by default because emptying it is permanent.</summary>
    public List<string> AutoSkipRules { get; set; } = new() { "recycle-bin" };
    /// <summary>Also move low-risk, high-score recommendations to the vault during Auto Clean.</summary>
    public bool AutoRemoveRecommendations { get; set; }
    public int AutoRecommendationMinScore { get; set; } = 80;

    // Vault
    /// <summary>Days cleaned junk stays restorable. 0 deletes junk right away.</summary>
    public int JunkKeepDays { get; set; } = 2;
    /// <summary>Days removed files and folders stay restorable (at least 1).</summary>
    public int RemovedKeepDays { get; set; } = 14;
    /// <summary>When a drive is nearly full, purge the oldest vault items early to get back to this many GB free.</summary>
    public int EmergencyFreeGb { get; set; } = 5;

    public DateTime? LastAutoCleanUtc { get; set; }
    public string? LastAutoCleanSummary { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new Settings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            ActivityLog.Write("Settings file unreadable, using defaults: " + ex.Message);
        }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var tmp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
    }
}
