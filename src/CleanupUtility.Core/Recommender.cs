namespace CleanupUtility.Core;

public enum Risk { Low, Medium, High }

public sealed class Recommendation
{
    public required string Path { get; init; }
    public required bool IsFolder { get; init; }
    public required long Size { get; init; }
    public required string Category { get; set; }
    public int Score { get; set; }
    public Risk Risk { get; set; }
    public DateTime LastUsedUtc { get; init; }
    public List<string> Reasons { get; } = new();
    /// <summary>For duplicates: the copy that is kept.</summary>
    public string? DuplicateOf { get; set; }
}

public sealed class RecommenderOptions
{
    /// <summary>Files used more recently than this are never recommended (duplicates aside).</summary>
    public int MinIdleDays { get; init; } = 30;
    public long MinFileSize { get; init; } = 100L << 20;
    public long MinLowRiskFileSize { get; init; } = 10L << 20;
    public long MinFolderSize { get; init; } = 50L << 20;
    public long MinDuplicateSize { get; init; } = 10L << 20;
    public int MinDuplicateIdleDays { get; init; } = 7;
    public long MaxDuplicateBytesToHash { get; init; } = 64L << 30;
    public bool FindDuplicates { get; init; } = true;
    /// <summary>Look in AppData for folders left by programs that are no longer installed.</summary>
    public bool FindLeftoverFolders { get; init; } = true;
    public int MinScore { get; init; } = 35;
}

/// <summary>
/// Scores files and folders by how safe and worthwhile they are to remove. A score
/// only ranks things for the user to review; it never deletes anything by itself.
/// </summary>
public sealed class Recommender
{
    private static readonly HashSet<string> Installers = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle" };
    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".xz", ".bz2" };
    private static readonly HashSet<string> DiskImages = new(StringComparer.OrdinalIgnoreCase)
        { ".iso", ".img", ".dmg" };
    private static readonly HashSet<string> Leftovers = new(StringComparer.OrdinalIgnoreCase)
        { ".log", ".dmp", ".mdmp", ".etl", ".tmp", ".temp", ".bak", ".old", ".chk" };
    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".mts" };
    /// <summary>Files that are live app data even when old: deleting breaks something.</summary>
    private static readonly HashSet<string> NeverTouch = new(StringComparer.OrdinalIgnoreCase)
        { ".vhd", ".vhdx", ".vmdk", ".vdi", ".pst", ".ost", ".db", ".sqlite", ".kdbx", ".wallet", ".pfx", ".key" };

    private readonly KnownLocations _loc;
    private readonly UsageSignals _usage;
    private readonly RecommenderOptions _opt;
    private readonly HashSet<string> _appDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _now = DateTime.UtcNow;

    public Recommender(KnownLocations loc, UsageSignals usage, RecommenderOptions? options = null)
    {
        _loc = loc;
        _usage = usage;
        _opt = options ?? new RecommenderOptions();
    }

    public List<Recommendation> Build(ScanResult scan, Action<string>? status, CancellationToken ct)
    {
        status?.Invoke("Scoring files");
        MarkAppFolders(scan.Files);

        var candidates = scan.Files.Where(IsCandidate).ToList();
        var recs = new Dictionary<string, Recommendation>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var r = ScoreFile(f);
            if (r != null) recs[f.FullPath] = r;
        }

        if (_opt.FindDuplicates)
        {
            status?.Invoke("Looking for duplicate files");
            // Files used this week may be open in a game or editor; leave them out.
            var userFiles = candidates.Where(f => !IsInAppFolder(f.FullPath)
                                                  && (_now - _usage.LastUsed(f)).TotalDays >= _opt.MinDuplicateIdleDays);
            foreach (var group in DuplicateFinder.Find(userFiles, _opt.MinDuplicateSize, _opt.MaxDuplicateBytesToHash, status, ct))
            {
                // A copy on another drive (say, a USB stick) is usually a deliberate backup:
                // only copies on the same drive count as duplicates.
                foreach (var sameDrive in group.GroupBy(f => Path.GetPathRoot(f.FullPath), StringComparer.OrdinalIgnoreCase))
                {
                    var copies = sameDrive.ToList();
                    if (copies.Count > 1) AddDuplicates(copies, recs);
                }
            }
        }

        status?.Invoke("Looking for old build folders");
        WalkDevFolders(scan.Root, recs, ct);

        if (_opt.FindLeftoverFolders)
        {
            status?.Invoke("Looking for folders left by uninstalled programs");
            foreach (var r in LeftoverFolders.Find(scan.Root, LeftoverFolders.Roots(_loc), InstalledNames.Current(), _loc, _now, ct))
                recs[r.Path] = r;
        }

        return recs.Values
            .Where(r => r.Score >= _opt.MinScore)
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Size)
            .ToList();
    }

    // A folder holding a DLL is an installed program; protect it and up to two parents
    // (games keep DLLs in Binaries\Win64 and data in Content\Paks), stopping at user roots.
    private void MarkAppFolders(IEnumerable<FileEntry> files)
    {
        foreach (var f in files)
        {
            if (f.Extension != ".dll") continue;
            var d = Path.GetDirectoryName(f.FullPath);
            for (int i = 0; i < 3 && d != null && !_loc.IsBoundary(d); i++)
            {
                _appDirs.Add(d);
                d = Path.GetDirectoryName(d);
            }
        }
    }

    private bool IsInAppFolder(string path)
    {
        if (_loc.IsKnownAppArea(path)) return true;
        var d = Path.GetDirectoryName(path);
        while (d != null)
        {
            if (_appDirs.Contains(d)) return true;
            d = Path.GetDirectoryName(d);
        }
        return false;
    }

    private bool IsCandidate(FileEntry f) =>
        (f.Attributes & (FileAttributes.System | FileAttributes.ReparsePoint)) == 0
        && !_loc.IsProtectedSystem(f.FullPath)
        && !NeverTouch.Contains(f.Extension)
        && !f.FullPath.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase)
        && !f.FullPath.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase);

    private Recommendation? ScoreFile(FileEntry f)
    {
        var lastUsed = _usage.LastUsed(f);
        var idleDays = (_now - lastUsed).TotalDays;
        if (idleDays < _opt.MinIdleDays) return null;

        var ext = f.Extension;
        bool inApp = IsInAppFolder(f.FullPath);
        bool inDownloads = _loc.IsInDownloads(f.FullPath);
        var reasons = new List<string>();
        string category;
        int score;
        Risk risk;
        bool lowRiskKind = false;

        if (Installers.Contains(ext) && !inApp)
        {
            category = "Old installer"; score = 40; risk = Risk.Low; lowRiskKind = true;
            reasons.Add("Installer you can download again");
            if (_loc.IsRemovable(f.FullPath))
            {
                reasons.Add("On a removable drive");
            }
            else if (!_loc.IsInProfile(f.FullPath))
            {
                // Outside your user folders, installers are often placed there by the PC maker or IT.
                score -= 10;
                risk = Risk.Medium;
                reasons.Add("Outside your user folders: may have been put there by the PC maker or IT");
            }
        }
        else if (Archives.Contains(ext) && !inApp)
        {
            var extractedTo = Path.Combine(Path.GetDirectoryName(f.FullPath)!, Path.GetFileNameWithoutExtension(f.FullPath));
            if (Directory.Exists(extractedTo))
            {
                category = "Extracted archive"; score = 50; risk = Risk.Low; lowRiskKind = true;
                reasons.Add("Already extracted to the folder next to it");
            }
            else
            {
                category = "Archive"; score = 20; risk = Risk.Medium;
                reasons.Add("Compressed archive");
            }
        }
        else if (DiskImages.Contains(ext) && !inApp)
        {
            category = "Disk image"; score = 30; risk = Risk.Medium;
            reasons.Add("Disk image, usually an installer you can download again");
        }
        else if (Leftovers.Contains(ext))
        {
            category = "Leftover file"; score = 45; risk = Risk.Low; lowRiskKind = true;
            reasons.Add("Log, crash dump or backup leftover");
        }
        else if (inApp)
        {
            return null; // part of an installed program
        }
        else if (Videos.Contains(ext))
        {
            category = "Old video"; score = 10; risk = Risk.High;
            reasons.Add("Video file");
        }
        else
        {
            category = "Large file"; score = 5; risk = Risk.Medium;
        }

        long minSize = lowRiskKind ? _opt.MinLowRiskFileSize : _opt.MinFileSize;
        if (f.Size < minSize) return null;

        if (inDownloads) { score += 15; reasons.Add("Sitting in Downloads"); }
        if (_loc.IsPersonal(f.FullPath))
        {
            score -= 15;
            if (risk < Risk.Medium) risk = Risk.Medium;
            reasons.Add("In a personal folder");
        }
        if (_loc.IsCloudSynced(f.FullPath))
        {
            score -= 20;
            risk = Risk.High;
            reasons.Add("Cloud-synced: deleting also removes the cloud copy");
        }

        score += IdleBonus(idleDays) + SizeBonus(f.Size);
        reasons.Add($"Not {_usage.UsedWord} in {Fmt.Span(idleDays)}");

        var r = new Recommendation
        {
            Path = f.FullPath, IsFolder = false, Size = f.Size, Category = category,
            Score = Math.Clamp(score, 0, 100), Risk = risk, LastUsedUtc = lastUsed,
        };
        r.Reasons.AddRange(reasons);
        return r;
    }

    private void AddDuplicates(List<FileEntry> group, Dictionary<string, Recommendation> recs)
    {
        // Keep the copy that looks most "filed away": personal folders over Downloads, then the oldest.
        var keeper = group
            .OrderByDescending(f => (_loc.IsPersonal(f.FullPath) ? 4 : 0)
                                    + (_loc.IsCloudSynced(f.FullPath) ? 2 : 0)
                                    - (_loc.IsInDownloads(f.FullPath) ? 3 : 0))
            .ThenBy(f => f.CreatedUtc)
            .First();

        foreach (var f in group)
        {
            if (ReferenceEquals(f, keeper)) continue;
            var reason = $"Exact copy of {keeper.FullPath}";
            int score = Math.Clamp(60 + SizeBonus(f.Size), 0, 100);
            var risk = _loc.IsCloudSynced(f.FullPath) ? Risk.Medium : Risk.Low;

            if (recs.TryGetValue(f.FullPath, out var existing))
            {
                existing.Reasons.Insert(0, reason);
                existing.Score = Math.Max(existing.Score, score);
                existing.Risk = (Risk)Math.Min((int)existing.Risk, (int)risk);
                existing.Category = "Duplicate";
                existing.DuplicateOf = keeper.FullPath;
                continue;
            }

            var r = new Recommendation
            {
                Path = f.FullPath, IsFolder = false, Size = f.Size, Category = "Duplicate",
                Score = score, Risk = risk, LastUsedUtc = _usage.LastUsed(f), DuplicateOf = keeper.FullPath,
            };
            r.Reasons.Add(reason);
            recs[f.FullPath] = r;
        }
    }

    // ---- Developer build folders -------------------------------------------------

    private sealed record DevKind(string Category, string Reason, Risk Risk);

    private void WalkDevFolders(DirNode node, Dictionary<string, Recommendation> recs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!node.IsVirtual && (_loc.IsProtectedSystem(node.FullPath) || IsInAppFolder(node.FullPath + "\\x"))) return;

        foreach (var child in node.Children)
        {
            if (!IsDevName(child.Name)) { WalkDevFolders(child, recs, ct); continue; }
            if (child.Size < _opt.MinFolderSize) continue;

            var kind = DetectDev(child, node);
            if (kind == null) { WalkDevFolders(child, recs, ct); continue; }

            // How long since anything else in the project changed.
            var newest = node.OwnNewestWriteUtc;
            foreach (var s in node.Children)
                if (!ReferenceEquals(s, child) && !IsDevName(s.Name) && s.NewestWriteUtc > newest)
                    newest = s.NewestWriteUtc;
            var idle = (_now - newest).TotalDays;
            if (idle < _opt.MinIdleDays) continue;

            var r = new Recommendation
            {
                Path = child.FullPath, IsFolder = true, Size = child.Size, Category = kind.Category,
                Score = Math.Clamp(50 + IdleBonus(idle) + SizeBonus(child.Size), 0, 100),
                Risk = kind.Risk, LastUsedUtc = newest,
            };
            r.Reasons.Add(kind.Reason);
            r.Reasons.Add($"Project untouched for {Fmt.Span(idle)}");
            recs[child.FullPath] = r;
        }
    }

    private static bool IsDevName(string name) => name.ToLowerInvariant() switch
    {
        "node_modules" or "target" or "bin" or "obj" or ".venv" or "venv" or "library" or ".godot"
            or ".gradle" or "build" => true,
        _ => false,
    };

    private static DevKind? DetectDev(DirNode dir, DirNode parent)
    {
        string p = parent.FullPath;
        bool Has(string file) => File.Exists(Path.Combine(p, file));
        bool HasAny(string pattern)
        {
            try { return Directory.EnumerateFiles(p, pattern).Any(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        switch (dir.Name.ToLowerInvariant())
        {
            case "node_modules" when Has("package.json"):
                return new("Node packages", "node_modules: npm install brings it back", Risk.Low);
            case "target" when Has("Cargo.toml"):
                return new("Build output", "Rust build output: cargo build recreates it", Risk.Low);
            case "bin" or "obj" when HasAny("*.csproj") || HasAny("*.fsproj") || HasAny("*.vbproj"):
                return new("Build output", ".NET build output: a rebuild recreates it", Risk.Low);
            case ".gradle" or "build" when Has("build.gradle") || Has("build.gradle.kts"):
                return new("Build output", "Gradle build output: a rebuild recreates it", Risk.Low);
            case "library" when Directory.Exists(Path.Combine(p, "Assets")) && Directory.Exists(Path.Combine(p, "ProjectSettings")):
                return new("Build output", "Unity Library cache: Unity rebuilds it when the project opens", Risk.Low);
            case ".godot" when Has("project.godot"):
                return new("Build output", "Godot import cache: Godot rebuilds it when the project opens", Risk.Low);
            case ".venv" or "venv" when File.Exists(Path.Combine(dir.FullPath, "pyvenv.cfg")):
                return new("Python environment", "Python virtual environment: rebuild it from requirements.txt", Risk.Medium);
            default:
                return null;
        }
    }

    internal static int IdleBonus(double days) =>
        days >= 730 ? 30 : days >= 365 ? 25 : days >= 180 ? 18 : days >= 90 ? 12 : 5;

    // 10 MB -> 8, 100 MB -> 16, 1 GB -> 24, capped at 25.
    internal static int SizeBonus(long bytes) =>
        (int)Math.Min(25, Math.Log10(Math.Max(1.0, bytes / (double)(1 << 20))) * 8);
}
