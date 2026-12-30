using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanupUtility.Core;

/// <summary>
/// Everything the app writes lives under %LOCALAPPDATA%\Reclaimer (plus a hidden
/// .cleanup-vault folder at the root of other drives you clean). Nothing is sent anywhere.
/// </summary>
public static class AppPaths
{
    public const string AppName = "Reclaimer";

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Where versions before the rename (0.2 and earlier, "Cleanup Utility") kept their data.</summary>
    public static string LegacyDataDir => Path.Combine(LocalAppData, "CleanupUtility");

    /// <summary>CLEANUP_UTILITY_DATA overrides the location, so tests never touch real snapshots.</summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("CLEANUP_UTILITY_DATA") is { Length: > 0 } d
        ? Path.GetFullPath(d)
        : MoveLegacy(LegacyDataDir, Path.Combine(LocalAppData, AppName));

    /// <summary>
    /// Renames the old data folder to the new one if only the old one exists, and returns the
    /// folder to use. Same folder, same drive: an instant rename that keeps every snapshot and
    /// vaulted file. If something holds a file open (an old copy running Auto Clean), it keeps
    /// using the old folder this time and tries again on the next start.
    /// </summary>
    public static string MoveLegacy(string legacyDir, string newDir)
    {
        if (!Directory.Exists(newDir) && Directory.Exists(legacyDir))
        {
            try { Directory.Move(legacyDir, newDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return legacyDir; }
        }
        return newDir;
    }

    /// <summary>
    /// Snapshots saved before the rename record vault paths under the old data folder;
    /// this points them at the same files in the renamed folder.
    /// </summary>
    public static string? Remap(string? path) => Remap(path, LegacyDataDir, DataDir);

    public static string? Remap(string? path, string legacyDir, string dataDir)
    {
        if (path == null || string.Equals(legacyDir, dataDir, StringComparison.OrdinalIgnoreCase)) return path;
        var old = legacyDir.TrimEnd('\\') + "\\";
        return path.StartsWith(old, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(dataDir, path[old.Length..])
            : path;
    }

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
        foreach (var d in Drives.Usable())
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

public enum AppTheme { System, Light, Dark }

public sealed class Settings
{
    public AppTheme Theme { get; set; } = AppTheme.System;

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

    /// <summary>
    /// Drives Auto Clean may clean, by <see cref="Drives.VolumeId(DriveInfo)"/>. Empty until you choose:
    /// then every internal drive is included and USB / removable drives are not. Once chosen,
    /// a drive not in the list (including one plugged in later) is never touched.
    /// </summary>
    public List<string>? AutoCleanDrives { get; set; }

    public bool AutoCleanAllows(DriveInfo d) => AutoCleanDrives is { } chosen
        ? chosen.Contains(Drives.VolumeId(d), StringComparer.OrdinalIgnoreCase)
        : d.DriveType == DriveType.Fixed;

    /// <summary>Roots (e.g. C:\) of the plugged-in drives Auto Clean may clean right now.</summary>
    public List<string> AutoCleanRoots() =>
        Drives.Usable().Where(AutoCleanAllows).Select(d => d.RootDirectory.FullName).ToList();

    public void SetAutoCleanDrive(DriveInfo d, bool allowed)
    {
        // The first change turns the default into an explicit list of what is allowed now.
        AutoCleanDrives ??= Drives.Usable().Where(AutoCleanAllows).Select(Drives.VolumeId).ToList();
        var id = Drives.VolumeId(d);
        AutoCleanDrives.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (allowed) AutoCleanDrives.Add(id);
    }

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
