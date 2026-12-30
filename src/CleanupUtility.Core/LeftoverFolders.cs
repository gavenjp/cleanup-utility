namespace CleanupUtility.Core;

/// <summary>
/// Names of everything that is installed on this PC, gathered from several places so a
/// program counts as installed if any one of them mentions it: the Uninstall list (every
/// entry, hidden ones too), folders in Program Files and ProgramData, Start menu shortcuts,
/// Store app packages and running programs.
/// </summary>
public sealed class InstalledNames
{
    private readonly List<string> _names;

    private InstalledNames(IEnumerable<string> raw)
    {
        _names = raw.Select(LeftoverFolders.Normalize).Where(n => n.Length >= 2).Distinct().ToList();
    }

    public int Count => _names.Count;

    /// <summary>For tests: a fixed list of names.</summary>
    public static InstalledNames From(IEnumerable<string> names) => new(names);

    private static readonly object Gate = new();
    private static InstalledNames? _cached;
    private static DateTime _cachedAt;

    /// <summary>What is installed right now, re-read at most every two minutes.</summary>
    public static InstalledNames Current()
    {
        lock (Gate)
        {
            if (_cached == null || DateTime.UtcNow - _cachedAt > TimeSpan.FromMinutes(2))
            {
                _cached = new InstalledNames(Gather());
                _cachedAt = DateTime.UtcNow;
            }
            return _cached;
        }
    }

    /// <summary>
    /// True when the folder name belongs to something installed. Errs towards yes: names of
    /// three letters or fewer are too vague to rule out, and a match either way round counts.
    /// </summary>
    public bool Matches(string folderName)
    {
        var f = LeftoverFolders.Normalize(folderName);
        if (f.Length <= 3) return true;
        foreach (var n in _names)
        {
            if (n.Contains(f, StringComparison.Ordinal)) return true;
            if (n.Length >= 4 && f.Contains(n, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static IEnumerable<string> Gather()
    {
        var all = new List<string>();
        void Try(Action a)
        {
            try { a(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { }
        }

        // Every Uninstall entry, including hidden components and updates: being too generous only keeps a folder.
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[]
                 {
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32),
                     (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
                 })
        {
            Try(() =>
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(key);
                if (uninstall == null) return;
                foreach (var sub in uninstall.GetSubKeyNames())
                {
                    all.Add(sub);
                    using var k = uninstall.OpenSubKey(sub);
                    if (k == null) continue;
                    foreach (var v in new[] { "DisplayName", "Publisher" })
                        if (k.GetValue(v) is string s) all.Add(s);
                    foreach (var v in new[] { "InstallLocation", "DisplayIcon", "UninstallString" })
                        if (k.GetValue(v) is string s) all.AddRange(PathNames(s));
                }
            });
        }

        // Folders in Program Files, ProgramData and the per-user Programs folder, two levels deep (Publisher\Product).
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var dir in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     Path.Combine(local, "Programs"),
                 }.Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Try(() =>
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    all.Add(Path.GetFileName(d));
                    Try(() => all.AddRange(Directory.EnumerateDirectories(d).Select(Path.GetFileName).OfType<string>()));
                }
            });
        }

        // Start menu shortcuts and their folders, for everyone and for this user.
        foreach (var menu in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                 }.Where(d => d.Length > 0))
        {
            Try(() =>
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 3 };
                foreach (var e in Directory.EnumerateFileSystemEntries(menu, "*", opts))
                    all.Add(Path.GetFileNameWithoutExtension(e));
            });
        }

        // Store apps: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0" gives SpotifyAB and SpotifyMusic.
        Try(() =>
        {
            foreach (var p in Directory.EnumerateDirectories(Path.Combine(local, "Packages")))
            {
                var family = Path.GetFileName(p).Split('_')[0];
                all.Add(family);
                all.AddRange(family.Split('.'));
            }
        });

        // Anything running right now.
        Try(() =>
        {
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                using (p) all.Add(p.ProcessName);
            }
        });

        return all;
    }

    /// <summary>Folder and file names in a path such as "C:\Program Files\Foo Bar\foo.exe",0.</summary>
    private static IEnumerable<string> PathNames(string value)
    {
        var s = value.Trim().Trim('"');
        int comma = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (comma > 0) s = s[..(comma + 4)];
        var parts = s.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // Skip the drive and the big shared folders; the rest name the program.
        foreach (var part in parts.Skip(1))
        {
            var name = Path.GetFileNameWithoutExtension(part.Trim('"'));
            if (name.Length == 0) continue;
            if (name.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Users", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AppData", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Local", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Roaming", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Programs", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System32", StringComparison.OrdinalIgnoreCase)
                || name.Equals("SysWOW64", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Package Cache", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Installer", StringComparison.OrdinalIgnoreCase)
                || name.Equals("msiexec", StringComparison.OrdinalIgnoreCase)
                || name.Equals("unins000", StringComparison.OrdinalIgnoreCase)
                || name.Equals("uninstall", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Update", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("{", StringComparison.Ordinal)
                || Environment.UserName.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            yield return name;
        }
    }
}

/// <summary>
/// Folders in AppData (Roaming and Local) left behind by programs that are no longer
/// installed. Only top-level folders are considered, and only when nothing installed
/// matches the name, nothing in them changed for half a year and they hold no program
/// files. Always medium risk, so Auto Clean never takes them.
/// </summary>
public static class LeftoverFolders
{
    public const string Category = "Uninstalled app leftovers";
    public const int MinIdleDays = 180;
    public const long MinSize = 50L << 20;
    private const int MaxEntriesToCheck = 400_000;

    /// <summary>Names Windows and common tools use in AppData that no Uninstall entry mentions.</summary>
    private static readonly HashSet<string> NeverLeftover = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        "Microsoft", "Packages", "Temp", "Programs", "Comms", "ConnectedDevicesPlatform", "D3DSCache", "CrashDumps",
        "PeerDistRepub", "PlaceholderTileLogoFolder", "Publishers", "VirtualStore", "Application Data", "History",
        "Temporary Internet Files", "Microsoft_Corporation", "MicrosoftEdge", "Diagnostics", "ElevatedDiagnostics",
        "fontconfig", "Downloaded Installations", "assembly", "Deployment", "Apps", "IsolatedStorage", "GroupPolicy",
        "OneDrive", "Package Cache", "Identities", "Media Center Programs", "SquirrelTemp", "Windows", "WindowsApps",
        "Sun", "Oracle", "CEF", "mbedtls", "speech", "Intel", "AMD", "NVIDIA", "NVIDIA Corporation", "Realtek",
        // Package managers and developer tools that are often portable or per-user
        "npm", "npm-cache", "pip", "pypa", "pypoetry", "Python", "NuGet", "Yarn", "pnpm", "pnpm-state", "pnpm-cache",
        "go", "go-build", "Composer", "node-gyp", "ms-playwright", "electron", "electron-builder", "uv", "deno", "bun",
        "dotnet", "Docker", "Godot", "gh", "GitHub CLI", "Git", "Claude", "claude-cli-nodejs", "AnthropicClaude",
        "Reclaimer", "CleanupUtility",
        // Web browsers and their makers: never touched, even after the browser is uninstalled (bookmarks and passwords live here)
        "Google", "Chromium", "Mozilla", "BraveSoftware", "Opera Software", "Vivaldi", "Yandex", "Waterfox", "LibreWolf",
        "Thorium", "Floorp", "Arc", "The Browser Company", "Comodo", "Maxthon", "Torch", "CentBrowser", "Epic Privacy Browser",
        "Tor Browser", "DuckDuckGo", "Ghostery", "Zen", "Mullvad", "Pale Moon", "Moonchild Productions", "SeaMonkey", "Iridium",
    };

    public static string Normalize(string s)
    {
        Span<char> buf = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        int n = 0;
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) buf[n++] = char.ToLowerInvariant(ch);
        return new string(buf[..n]);
    }

    /// <summary>AppData\Roaming and AppData\Local for this user.</summary>
    public static IReadOnlyList<string> Roots(KnownLocations loc) => new[]
    {
        Path.Combine(loc.AppData, "Roaming"),
        Path.Combine(loc.AppData, "Local"),
    };

    /// <summary>
    /// Null when the folder still looks like something an uninstalled program left behind, otherwise
    /// why it should stay. Checked again at the moment of removal, so a program installed since the
    /// scan, or a folder that came back into use, is left alone.
    /// </summary>
    public static string? WhyKeep(string folder, InstalledNames installed, KnownLocations loc, DateTime nowUtc,
        IReadOnlyList<string>? roots = null)
    {
        string full;
        try { full = KnownLocations.Norm(Path.GetFullPath(folder)); }
        catch (Exception) { return "invalid path"; }

        var parent = Path.GetDirectoryName(full);
        roots ??= Roots(loc);
        if (parent == null || !roots.Any(r => string.Equals(KnownLocations.Norm(r), parent, StringComparison.OrdinalIgnoreCase)))
            return "not a program's own folder in AppData";

        var name = Path.GetFileName(full);
        if (NeverLeftover.Contains(name)) return "used by Windows or a common tool";
        if (name.StartsWith('.') || name.StartsWith('{') || Guid.TryParse(name, out _)) return "name too vague to tell";
        if (KnownLocations.IsUnder(AppPaths.DataDir, full) || KnownLocations.IsUnder(full, AppPaths.DataDir)
            || KnownLocations.IsUnder(AppPaths.LegacyDataDir, full))
            return "this app's own data";
        if (Environment.ProcessPath is { } exe && KnownLocations.IsUnder(exe, full)) return "this app itself";
        if (loc.IsCloudSynced(full)) return "cloud-synced";
        if (installed.Matches(name)) return "an installed program uses this name";

        FileAttributes attr;
        try { attr = File.GetAttributes(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "no longer exists"; }
        if ((attr & FileAttributes.Directory) == 0) return "not a folder";
        if ((attr & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) return "a link or system folder";

        return LooksUnused(full, nowUtc);
    }

    /// <summary>For <see cref="Safety"/>: true only for a top-level AppData folder that still looks left behind.</summary>
    public static bool IsRemovableLeftover(string full, KnownLocations loc)
    {
        var parent = Path.GetDirectoryName(KnownLocations.Norm(full));
        if (parent == null || !Roots(loc).Any(r => string.Equals(r, parent, StringComparison.OrdinalIgnoreCase))) return false;
        return WhyKeep(full, InstalledNames.Current(), loc, DateTime.UtcNow) == null;
    }

    /// <summary>Walks the folder once: any program file or anything changed recently means keep.</summary>
    private static string? LooksUnused(string folder, DateTime nowUtc)
    {
        var cutoff = nowUtc.AddDays(-MinIdleDays);
        try
        {
            if (Directory.GetLastWriteTimeUtc(folder) > cutoff) return "changed recently";
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            int seen = 0;
            foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", opts))
            {
                if (++seen > MaxEntriesToCheck) return "too many files to check";
                if (e.LastWriteTimeUtc > cutoff || e.CreationTimeUtc > cutoff) return "changed recently";
                if (e is FileInfo f && IsProgramFile(f.Extension)) return "holds program files, so a program may still live here";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "could not look inside";
        }
        return null;
    }

    private static bool IsProgramFile(string ext) => ext.ToLowerInvariant() switch
    {
        ".exe" or ".dll" or ".sys" or ".msi" or ".com" or ".scr" or ".cpl" or ".ocx" or ".node" or ".pyd" or ".jar" => true,
        _ => false,
    };

    /// <summary>Recommendations for leftover folders inside the scanned area.</summary>
    public static List<Recommendation> Find(DirNode scanRoot, IReadOnlyList<string> roots, InstalledNames installed,
        KnownLocations loc, DateTime nowUtc, CancellationToken ct)
    {
        var found = new List<Recommendation>();
        foreach (var root in roots)
        {
            var node = FindNode(scanRoot, KnownLocations.Norm(root));
            if (node == null) continue;
            foreach (var child in node.Children)
            {
                ct.ThrowIfCancellationRequested();
                if (child.Size < MinSize || child.AccessDenied) continue;
                if ((nowUtc - child.NewestWriteUtc).TotalDays < MinIdleDays) continue; // quick check before the walk
                if (WhyKeep(child.FullPath, installed, loc, nowUtc, roots) != null) continue;

                var idle = (nowUtc - child.NewestWriteUtc).TotalDays;
                var where = Path.GetFileName(root);
                var r = new Recommendation
                {
                    Path = child.FullPath, IsFolder = true, Size = child.Size, Category = Category,
                    Score = Math.Clamp(40 + Recommender.IdleBonus(idle) + Recommender.SizeBonus(child.Size), 0, 100),
                    Risk = Risk.Medium, LastUsedUtc = child.NewestWriteUtc,
                };
                r.Reasons.Add($"No installed program goes by \"{child.Name}\"");
                r.Reasons.Add($"Settings or cache folder in AppData\\{where}, with no program files left in it");
                r.Reasons.Add($"Nothing in it changed for {Fmt.Span(idle)}");
                r.Reasons.Add("If you reinstall that program, its old settings go with this folder");
                found.Add(r);
            }
        }
        return found;
    }

    private static DirNode? FindNode(DirNode node, string path)
    {
        while (true)
        {
            if (!node.IsVirtual && string.Equals(KnownLocations.Norm(node.FullPath), path, StringComparison.OrdinalIgnoreCase))
                return node;
            DirNode? next = null;
            foreach (var c in node.Children)
            {
                if (KnownLocations.IsUnder(path, KnownLocations.Norm(c.FullPath))) { next = c; break; }
            }
            if (next == null) return null;
            node = next;
        }
    }
}
