using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace CleanupUtility.Core;

public enum JunkKind { Folder, RecycleBin }

/// <summary>
/// A place that only holds files apps and Windows rebuild on their own. Patterns use
/// environment variables, and * in a folder name matches any one folder.
/// </summary>
public sealed record JunkRule(
    string Id, string Name, string Category, string Description, string[] Patterns,
    bool NeedsAdmin = false, int MinAgeHours = 24, string? FileGlob = null, JunkKind Kind = JunkKind.Folder)
{
    /// <summary>
    /// Files written after this are left alone. A rule with no minimum age takes everything:
    /// FAT32 USB drives round times up to 2 seconds, so a file just written can look like it
    /// was written in the future.
    /// </summary>
    public static DateTime Cutoff(JunkRule rule, DateTime nowUtc) =>
        rule.MinAgeHours <= 0 ? DateTime.MaxValue : nowUtc.AddHours(-rule.MinAgeHours);
}

public sealed class JunkFinding
{
    public required JunkRule Rule { get; init; }
    public List<string> Roots { get; } = new();
    public long Bytes { get; internal set; }
    public long Files { get; internal set; }
    /// <summary>Files changed within the rule's minimum age, left alone because something may be using them.</summary>
    public long SkippedRecentFiles { get; internal set; }
    public long SkippedRecentBytes { get; internal set; }
    /// <summary>At least one folder could not be read without administrator rights.</summary>
    public bool NeedsElevation { get; internal set; }
}

public static class JunkCatalog
{
    private const string Chromium = @"%LOCALAPPDATA%\{0}\User Data\*\{1}";

    private static string[] ChromiumCaches(string vendorPath) => new[]
    {
        string.Format(Chromium, vendorPath, "Cache"),
        string.Format(Chromium, vendorPath, "Code Cache"),
        string.Format(Chromium, vendorPath, "GPUCache"),
    };

    public static readonly IReadOnlyList<JunkRule> Rules = new JunkRule[]
    {
        new("recycle-bin", "Recycle Bin", "System", "Files you already deleted.",
            Array.Empty<string>(), MinAgeHours: 0, Kind: JunkKind.RecycleBin),
        new("user-temp", "Your temp folder", "System", "Scratch files apps leave behind.",
            new[] { "%TEMP%" }),
        new("windows-temp", "Windows temp folder", "System", "Scratch files from Windows and installers.",
            new[] { @"%SystemRoot%\Temp" }, NeedsAdmin: true),
        new("wu-download", "Windows Update downloads", "System", "Update packages that are already installed.",
            new[] { @"%SystemRoot%\SoftwareDistribution\Download" }, NeedsAdmin: true, MinAgeHours: 72),
        new("delivery-opt", "Delivery Optimization cache", "System", "Update pieces shared with other PCs.",
            new[] { @"%SystemRoot%\ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache" },
            NeedsAdmin: true),
        new("crash-dumps", "Crash dumps and error reports", "System", "Memory dumps and reports from crashed apps.",
            new[]
            {
                @"%LOCALAPPDATA%\CrashDumps", @"%LOCALAPPDATA%\Microsoft\Windows\WER",
                @"%ProgramData%\Microsoft\Windows\WER\ReportArchive", @"%ProgramData%\Microsoft\Windows\WER\ReportQueue",
                @"%SystemRoot%\Minidump",
            }),
        new("thumb-cache", "Thumbnail cache", "System", "Picture previews Explorer redraws when needed.",
            new[] { @"%LOCALAPPDATA%\Microsoft\Windows\Explorer" }, FileGlob: "thumbcache_*.db"),
        new("shader-cache", "Graphics shader caches", "Graphics", "Compiled shaders games and the GPU driver rebuild.",
            new[]
            {
                @"%LOCALAPPDATA%\D3DSCache", @"%LOCALAPPDATA%\NVIDIA\DXCache", @"%LOCALAPPDATA%\NVIDIA\GLCache",
                @"%LOCALAPPDATA%\AMD\DxCache", @"%LOCALAPPDATA%\AMD\DxcCache", @"%LOCALAPPDATA%\AMD\GLCache",
                @"%LOCALAPPDATA%\Intel\ShaderCache", @"%USERPROFILE%\AppData\LocalLow\Intel\ShaderCache",
            }),
        new("chrome-cache", "Chrome cache", "Browsers", "Saved copies of web pages and scripts.",
            ChromiumCaches(@"Google\Chrome")),
        new("edge-cache", "Edge cache", "Browsers", "Saved copies of web pages and scripts.",
            ChromiumCaches(@"Microsoft\Edge")),
        new("brave-cache", "Brave cache", "Browsers", "Saved copies of web pages and scripts.",
            ChromiumCaches(@"BraveSoftware\Brave-Browser")),
        new("firefox-cache", "Firefox cache", "Browsers", "Saved copies of web pages and scripts.",
            new[] { @"%LOCALAPPDATA%\Mozilla\Firefox\Profiles\*\cache2" }),
        new("app-caches", "App caches (VS Code, Discord, Slack, Teams)", "Apps", "Web caches inside desktop apps.",
            new[]
            {
                @"%APPDATA%\Code\Cache", @"%APPDATA%\Code\CachedData", @"%APPDATA%\Code\Code Cache",
                @"%APPDATA%\discord\Cache", @"%APPDATA%\discord\Code Cache",
                @"%APPDATA%\Slack\Cache", @"%APPDATA%\Slack\Code Cache",
                @"%APPDATA%\Microsoft\Teams\Cache", @"%APPDATA%\Microsoft\Teams\Code Cache",
            }),
        new("itunes-updates", "iPhone and iPad update files (iTunes)", "Apps",
            "iOS restore and update images iTunes downloaded. It fetches them again if it ever needs one.",
            new[]
            {
                @"%ProgramData%\Apple Computer\iTunes\iPhone Temporary Files",
                @"%APPDATA%\Apple Computer\iTunes\iPhone Software Updates",
                @"%APPDATA%\Apple Computer\iTunes\iPad Software Updates",
                @"%APPDATA%\Apple Computer\iTunes\iPod Software Updates",
            },
            MinAgeHours: 7 * 24),
        new("google-updater", "Google updater downloads", "Apps", "Installers Google's updater already used.",
            new[] { @"%ProgramFiles(x86)%\Google\GoogleUpdater\crx_cache", @"%ProgramFiles%\Google\GoogleUpdater\crx_cache" },
            NeedsAdmin: true, MinAgeHours: 7 * 24),
        new("removable-mac", "Mac leftovers on USB drives", "USB drives",
            "Trash and search-index folders a Mac leaves on USB drives. Windows never uses them.",
            new[] { @"{removable}\.Trashes", @"{removable}\.Spotlight-V100", @"{removable}\.fseventsd", @"{removable}\.TemporaryItems" },
            MinAgeHours: 0),
        new("dev-caches", "Developer package caches", "Developer", "Downloaded packages npm, pip, NuGet and Gradle fetch again.",
            new[]
            {
                @"%LOCALAPPDATA%\npm-cache", @"%APPDATA%\npm-cache", @"%LOCALAPPDATA%\pip\Cache",
                @"%LOCALAPPDATA%\NuGet\v3-cache", @"%LOCALAPPDATA%\NuGet\plugins-cache",
                @"%LOCALAPPDATA%\Yarn\Cache", @"%LOCALAPPDATA%\pnpm-cache", @"%USERPROFILE%\.gradle\caches",
            }),
    };
}

public readonly record struct JunkFile(string Path, long Length, DateTime WrittenUtc);

public sealed record ResolvedRule(JunkRule Rule, List<string> Roots, bool NeedsElevation)
{
    /// <summary>Folders that exist but need administrator rights to read.</summary>
    public List<string> DeniedRoots { get; init; } = new();
}

public static class JunkScanner
{
    /// <summary>
    /// Turns rule patterns into real folders. A folder inside another rule's folder is
    /// skipped so nothing is counted or cleaned twice.
    /// </summary>
    public static List<ResolvedRule> Resolve(IEnumerable<JunkRule> rules)
    {
        var seen = new List<string>();
        var list = new List<ResolvedRule>();
        foreach (var rule in rules)
        {
            var roots = new List<string>();
            var denied = new List<string>();
            foreach (var root in rule.Patterns.SelectMany(PathPattern.Expand)
                         .Select(KnownLocations.Norm).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (seen.Any(s => KnownLocations.IsUnder(root, s))) continue;
                seen.Add(root);
                if (CanList(root)) roots.Add(root); else denied.Add(root);
            }
            list.Add(new ResolvedRule(rule, roots, denied.Count > 0) { DeniedRoots = denied });
        }
        return list;
    }

    /// <summary>Files under a rule folder. Never follows junctions or symlinks.</summary>
    public static IEnumerable<JunkFile> ListFiles(string root, string? fileGlob, bool withPaths)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = fileGlob == null,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        return new FileSystemEnumerable<JunkFile>(root, (ref FileSystemEntry e) =>
            new JunkFile(withPaths ? e.ToFullPath() : "", e.Length, e.LastWriteTimeUtc.UtcDateTime), opts)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
                !e.IsDirectory && (fileGlob == null || FileSystemName.MatchesSimpleExpression(fileGlob, e.FileName)),
        };
    }

    /// <param name="onlyDrives">Drive roots (e.g. C:\) to look at, matching the drive you scanned.
    /// Null looks wherever the rules point.</param>
    public static List<JunkFinding> Evaluate(IEnumerable<JunkRule> rules, CancellationToken ct,
        IReadOnlyCollection<string>? onlyDrives = null)
    {
        var list = new List<JunkFinding>();
        var now = DateTime.UtcNow;

        foreach (var r in Resolve(rules))
        {
            ct.ThrowIfCancellationRequested();
            var finding = new JunkFinding
            {
                Rule = r.Rule,
                NeedsElevation = r.DeniedRoots.Any(d => OnDrives(d, onlyDrives)),
            };

            if (r.Rule.Kind == JunkKind.RecycleBin)
            {
                // Each drive has its own bin.
                IEnumerable<string?> bins = onlyDrives ?? (IEnumerable<string?>)new string?[] { null };
                foreach (var bin in bins)
                {
                    var (bytes, items) = RecycleBin.Query(bin);
                    finding.Bytes += bytes;
                    finding.Files += items;
                }
                list.Add(finding);
                continue;
            }

            var cutoff = JunkRule.Cutoff(r.Rule, now);
            foreach (var root in r.Roots.Where(x => OnDrives(x, onlyDrives)))
            {
                finding.Roots.Add(root);
                foreach (var f in ListFiles(root, r.Rule.FileGlob, withPaths: false))
                {
                    if (f.WrittenUtc > cutoff) { finding.SkippedRecentFiles++; finding.SkippedRecentBytes += f.Length; }
                    else { finding.Files++; finding.Bytes += f.Length; }
                }
            }

            if (finding.Roots.Count > 0 || finding.NeedsElevation) list.Add(finding);
        }

        return list;
    }

    /// <summary>Is <paramref name="path"/> on one of these drives? Null means any drive.</summary>
    public static bool OnDrives(string path, IReadOnlyCollection<string>? drives) =>
        drives == null || drives.Any(d => string.Equals(Path.GetPathRoot(path), d, StringComparison.OrdinalIgnoreCase));

    private static bool CanList(string dir)
    {
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
            e.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }
}

/// <summary>Expands rule patterns like %LOCALAPPDATA%\Google\Chrome\User Data\*\Cache.</summary>
public static class PathPattern
{
    public const string RemovableToken = "{removable}";

    public static IEnumerable<string> Expand(string pattern)
    {
        // {removable}\x means "x at the root of every plugged-in USB / removable drive".
        if (pattern.StartsWith(RemovableToken, StringComparison.Ordinal))
            return Drives.Usable().Where(d => d.DriveType == DriveType.Removable)
                .SelectMany(d => Expand(d.RootDirectory.FullName.TrimEnd('\\') + pattern[RemovableToken.Length..]))
                .ToList();

        var parts = Environment.ExpandEnvironmentVariables(pattern).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Contains('%')) return Array.Empty<string>();

        IEnumerable<string> current = new[] { parts[0] + "\\" };
        for (int i = 1; i < parts.Length; i++)
        {
            var seg = parts[i];
            current = seg.Contains('*')
                ? current.SelectMany(d => SafeDirs(d, seg)).ToList()
                : current.Select(d => Path.Join(d, seg)).ToList();
        }
        return current.Where(Directory.Exists);
    }

    private static IEnumerable<string> SafeDirs(string dir, string pattern)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir, pattern) : Array.Empty<string>(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return Array.Empty<string>(); }
    }
}

public static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    /// <summary>
    /// Empties the Recycle Bin with no prompt, progress window or sound. Cannot be undone.
    /// With a drive root (e.g. C:\) only that drive's bin is emptied; with null, every drive's.
    /// </summary>
    public static bool Empty(string? driveRoot = null) =>
        SHEmptyRecycleBin(IntPtr.Zero, driveRoot, 0x1 | 0x2 | 0x4) is 0 or unchecked((int)0x8000FFFF);

    /// <summary>Bytes and item count in one drive's Recycle Bin, or across every drive's with null.</summary>
    public static (long Bytes, long Items) Query(string? driveRoot = null)
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBin(driveRoot, ref info) == 0 ? (info.i64Size, info.i64NumItems) : (0, 0);
    }
}
