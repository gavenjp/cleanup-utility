using System.Runtime.InteropServices;

namespace CleanupUtility.Core;

/// <summary>
/// Where things live on this PC: personal folders, cloud-synced folders, and
/// system areas that recommendations must never touch.
/// </summary>
public sealed class KnownLocations
{
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>Path segments that mark system or app-store areas on any drive.</summary>
    private static readonly string[] ProtectedSegments =
    {
        @"\$Recycle.Bin", @"\System Volume Information", @"\WindowsApps", @"\$WinREAgent",
        @"\$SysReset", @"\$Windows.~BT", @"\$Windows.~WS", @"\.cleanup-vault",
    };

    /// <summary>Folder names that hold installed games or apps.</summary>
    private static readonly string[] AppSegments =
    {
        @"\steamapps\", @"\SteamLibrary\", @"\Epic Games\", @"\XboxGames\", @"\GOG Games\",
        @"\GOG Galaxy\", @"\Riot Games\", @"\Battle.net\", @"\EA Games\", @"\Ubisoft\",
    };

    private readonly HashSet<string> _removableRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders on Windows installation USB drives (sources, boot, efi...). Deleting them breaks the installer.</summary>
    public IReadOnlyList<string> InstallMediaFolders { get; }
    public IReadOnlyList<string> InstallMediaRoots { get; }

    public string Profile { get; }
    public string AppData { get; }
    public string Downloads { get; }
    public IReadOnlyList<string> Personal { get; }
    public IReadOnlyList<string> Cloud { get; }
    public IReadOnlyList<string> SystemRoots { get; }

    public KnownLocations()
    {
        Profile = Norm(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        AppData = Path.Combine(Profile, "AppData");
        Downloads = Norm(GetKnownFolder(DownloadsFolderId) ?? Path.Combine(Profile, "Downloads"));

        Personal = new[]
            {
                Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos,
                Environment.SpecialFolder.MyMusic,
            }
            .Select(Environment.GetFolderPath)
            .Where(p => p.Length > 0)
            .Select(Norm)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Cloud = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable)
            .OfType<string>()
            .Concat(new[] { "Dropbox", "Google Drive", "iCloudDrive", "Box" }.Select(n => Path.Combine(Profile, n)))
            .Where(Directory.Exists)
            .Select(Norm)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sysDrive = Norm(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        SystemRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                AppData,
                Path.Combine(sysDrive, "Recovery"),
                Path.Combine(sysDrive, "Windows.old"),
                Path.Combine(sysDrive, "PerfLogs"),
            }
            .Where(p => p.Length > 0)
            .Select(Norm)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var mediaRoots = new List<string>();
        var mediaFolders = new List<string>();
        foreach (var d in Drives.Usable())
        {
            var root = d.RootDirectory.FullName;
            if (d.DriveType == DriveType.Removable) _removableRoots.Add(root);
            if (IsWindowsInstallMedia(root))
            {
                mediaRoots.Add(root);
                foreach (var f in new[] { "sources", "boot", "efi", "support", "x64", "x86" })
                {
                    var p = Path.Combine(root, f);
                    if (Directory.Exists(p)) mediaFolders.Add(p);
                }
            }
        }
        InstallMediaRoots = mediaRoots;
        InstallMediaFolders = mediaFolders;
    }

    private static bool IsWindowsInstallMedia(string root)
    {
        try
        {
            return File.Exists(Path.Combine(root, "bootmgr"))
                && Directory.Exists(Path.Combine(root, "sources"))
                && Directory.EnumerateFiles(Path.Combine(root, "sources"), "install.*")
                    .Any(f => f.EndsWith(".esd", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".swm", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool IsRemovable(string path) =>
        Path.GetPathRoot(path) is { } root && _removableRoots.Contains(root);

    public bool IsInstallMedia(string path) => InstallMediaFolders.Any(f => IsUnder(path, f));

    public static string Norm(string path) => path.Length <= 3 ? path : path.TrimEnd('\\', '/');

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or inside it.</summary>
    public static bool IsUnder(string path, string root)
    {
        root = root.TrimEnd('\\');
        if (path.Length == root.Length) return path.Equals(root, StringComparison.OrdinalIgnoreCase);
        return path.Length > root.Length
            && path[root.Length] == '\\'
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsProtectedSystem(string path)
    {
        foreach (var r in SystemRoots) if (IsUnder(path, r)) return true;
        foreach (var r in InstallMediaFolders) if (IsUnder(path, r)) return true;
        foreach (var s in ProtectedSegments)
            if (path.Contains(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public bool IsKnownAppArea(string path)
    {
        foreach (var s in AppSegments)
            if (path.Contains(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public bool IsInDownloads(string path) => IsUnder(path, Downloads);
    public bool IsPersonal(string path) => Personal.Any(p => IsUnder(path, p));
    public bool IsCloudSynced(string path) => Cloud.Any(p => IsUnder(path, p));
    public bool IsInProfile(string path) => IsUnder(path, Profile);

    /// <summary>
    /// Folders that are containers of many unrelated things. "This folder holds an app"
    /// marking stops climbing when it reaches one of these.
    /// </summary>
    public bool IsBoundary(string dir)
    {
        dir = Norm(dir);
        if (dir.Length <= 3) return true;
        if (dir.Equals(Profile, StringComparison.OrdinalIgnoreCase)) return true;
        if (dir.Equals(Downloads, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in Personal) if (dir.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in Cloud) if (dir.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    private static string? GetKnownFolder(Guid id)
    {
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) != 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}
