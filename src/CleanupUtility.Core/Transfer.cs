using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace CleanupUtility.Core;

/// <summary>A folder to carry to the new PC: one of the personal folders, or one the user added.</summary>
public sealed record SourceFolder(string Key, string Name, string Path);

public sealed class TransferFolder
{
    public string Key { get; set; } = "";          // Desktop, Documents, Pictures, Music, Videos, Downloads or Custom
    public string Name { get; set; } = "";         // its folder name inside the transfer
    public string OriginalPath { get; set; } = "";
    public int Files { get; set; }
    public long Bytes { get; set; }
}

public sealed class TransferFile
{
    public int F { get; set; }                     // index into Folders
    public string P { get; set; } = "";            // path relative to that folder
    public long S { get; set; }
    public DateTime W { get; set; }                // last write, UTC
    public DateTime C { get; set; }                // created, UTC
    public string H { get; set; } = "";            // SHA-256, hex
}

public sealed class InstalledProgram
{
    public string Name { get; set; } = "";
    public string? Publisher { get; set; }
    public string? Version { get; set; }
}

public sealed class TransferManifest
{
    public string Format { get; set; } = Transfer.FormatName;
    public int Version { get; set; } = 1;
    public string Computer { get; set; } = "";
    public string User { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool Complete { get; set; }
    public List<TransferFolder> Folders { get; set; } = new();
    public List<TransferFile> Files { get; set; } = new();
    public List<InstalledProgram> Programs { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
    public long TotalBytes => Files.Sum(f => f.S);
}

public sealed class TransferProgress
{
    public int FilesDone;
    public int FilesTotal;
    public long BytesDone;
    public long BytesTotal;
    public string Current = "";
}

public sealed class TransferResult
{
    public string Folder { get; set; } = "";
    public int Copied { get; set; }
    public long CopiedBytes { get; set; }
    public int AlreadyThere { get; set; }
    public int KeptBoth { get; set; }
    public int CloudOnly { get; set; }
    public List<string> Problems { get; } = new();
    public bool Cancelled { get; set; }
}

public sealed class FolderMeasure
{
    public int Files;
    public long Bytes;
    public int CloudOnly;
}

/// <summary>A transfer found on a plugged-in drive, ready to load onto this PC.</summary>
public sealed record FoundTransfer(string Folder, TransferManifest Manifest)
{
    public string Describe() =>
        $"From {Manifest.Computer}, {Manifest.CreatedUtc.ToLocalTime():MMM d, yyyy}: {Manifest.Files.Count:N0} files, " +
        $"{Fmt.Size(Manifest.TotalBytes)}{(Manifest.Complete ? "" : " (copy was stopped early)")}  ({Folder})";
}

/// <summary>
/// Move to a new PC: copies personal folders to a USB or external drive with a checksum for every
/// file, plus a list of installed programs; then loads them onto the new PC, checking each file
/// and never overwriting anything already there. Programs themselves can't be moved (they need
/// reinstalling). Offline: files that live only in OneDrive's cloud are skipped, not downloaded.
/// </summary>
public static class Transfer
{
    public const string FormatName = "reclaimer-transfer";
    public const string ManifestName = "transfer.json";
    public const string ProgramsFileName = "Programs to reinstall.txt";
    private const long FatMaxFile = 4L * 1024 * 1024 * 1024 - 1;

    // Online-only (cloud) files: reading them would make OneDrive download them.
    private const FileAttributes CloudOnlyBits = (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */
                                                 | (FileAttributes)0x40000 /* RECALL_ON_OPEN */ | FileAttributes.Offline;

    private static readonly string[] SkipNames = { "desktop.ini", "thumbs.db" };
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static List<SourceFolder> DefaultFolders()
    {
        var loc = new KnownLocations();
        var list = new List<SourceFolder>();
        void Add(string key, string? path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            if (list.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(new SourceFolder(key, key, path));
        }
        Add("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        Add("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        Add("Downloads", loc.Downloads);
        return list;
    }

    public static SourceFolder Custom(string path, IEnumerable<SourceFolder> existing)
    {
        var baseName = Path.GetFileName(path.TrimEnd('\\'));
        if (string.IsNullOrEmpty(baseName)) baseName = "Drive " + path[0];
        var name = baseName;
        for (int i = 2; existing.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = $"{baseName} ({i})";
        return new SourceFolder("Custom", name, path.TrimEnd('\\'));
    }

    /// <summary>Walks a folder without following folder shortcuts (junctions), skipping files we don't carry.</summary>
    private static IEnumerable<FileInfo> Walk(string root, string? exclude, CancellationToken ct)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos("*", opts).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var e in entries)
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0 && (e.Attributes & CloudOnlyBits) == 0) continue;
                if (e is DirectoryInfo d)
                {
                    if (d.Name.Equals(AppPaths.OtherDriveVaultName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (exclude != null && KnownLocations.IsUnder(d.FullName, exclude)) continue;
                    stack.Push(d);
                }
                else if (e is FileInfo f && !SkipNames.Contains(f.Name.ToLowerInvariant()) && !f.Name.StartsWith("~$"))
                    yield return f;
            }
        }
    }

    private static bool IsCloudOnly(FileInfo f) => (f.Attributes & CloudOnlyBits) != 0;

    public static FolderMeasure Measure(string path, CancellationToken ct)
    {
        var m = new FolderMeasure();
        foreach (var f in Walk(path, null, ct))
        {
            if (IsCloudOnly(f)) { m.CloudOnly++; continue; }
            m.Files++;
            m.Bytes += f.Length;
        }
        return m;
    }

    /// <summary>Null if files can be copied to this folder; otherwise why not.</summary>
    public static string? WhyNotDestination(string dest, IEnumerable<SourceFolder> sources)
    {
        if (string.IsNullOrWhiteSpace(dest)) return "Pick where to copy to";
        string full;
        try { full = Path.GetFullPath(dest); } catch (Exception) { return "That isn't a valid folder"; }
        if (full.StartsWith(@"\\")) return "Network folders aren't supported (Reclaimer stays offline)";
        if (!Directory.Exists(Path.GetPathRoot(full))) return $"Drive {Path.GetPathRoot(full)} isn't plugged in";
        foreach (var s in sources)
            if (KnownLocations.IsUnder(full, s.Path) || KnownLocations.IsUnder(s.Path, full))
                return $"The copy can't go inside {s.Name}, which is being copied";
        return null;
    }

    public static List<InstalledProgram> InstalledPrograms()
    {
        var found = new Dictionary<string, InstalledProgram>(StringComparer.OrdinalIgnoreCase);
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(key);
                if (uninstall == null) continue;
                foreach (var sub in uninstall.GetSubKeyNames())
                {
                    using var k = uninstall.OpenSubKey(sub);
                    if (k?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue; // an update to another program
                    if (k.GetValue("ReleaseType") is string rt && rt.Contains("Update", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.StartsWith("Update for", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Security Update", StringComparison.OrdinalIgnoreCase)) continue;
                    found.TryAdd(name.Trim(), new InstalledProgram
                    {
                        Name = name.Trim(), Publisher = (k.GetValue("Publisher") as string)?.Trim(), Version = (k.GetValue("DisplayVersion") as string)?.Trim(),
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return found.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---- Copy off this PC ------------------------------------------------------------------

    public static TransferResult Export(IReadOnlyList<SourceFolder> folders, string destParent, TransferProgress progress, CancellationToken ct)
    {
        var result = new TransferResult();
        var why = WhyNotDestination(destParent, folders);
        if (why != null) { result.Problems.Add(why); return result; }

        var baseName = $"Reclaimer transfer - {Environment.MachineName} - {DateTime.Now:yyyy-MM-dd}";
        var dir = Path.Combine(destParent, baseName);
        for (int i = 2; Directory.Exists(dir); i++) dir = Path.Combine(destParent, $"{baseName} ({i})");

        // Plan first: what goes, how much, and whether it fits. Stopping here leaves nothing behind.
        var plan = new List<(int folder, FileInfo file)>();
        var manifest = new TransferManifest
        {
            Computer = Environment.MachineName, User = Environment.UserName, CreatedUtc = DateTime.UtcNow,
        };
        try
        {
            for (int i = 0; i < folders.Count; i++)
            {
                var s = folders[i];
                manifest.Folders.Add(new TransferFolder { Key = s.Key, Name = s.Name, OriginalPath = s.Path });
                foreach (var f in Walk(s.Path, dir, ct))
                {
                    if (IsCloudOnly(f)) { result.CloudOnly++; continue; }
                    plan.Add((i, f));
                }
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; return result; }
        long need = plan.Sum(p => p.file.Length);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destParent))!);
        bool fat = drive.DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
        if (drive.AvailableFreeSpace < need + (64L << 20))
        {
            result.Problems.Add($"Not enough room: the files need {Fmt.Size(need)} and {drive.Name.TrimEnd('\\')} has {Fmt.Size(drive.AvailableFreeSpace)} free.");
            return result;
        }

        progress.FilesTotal = plan.Count;
        progress.BytesTotal = need;
        Directory.CreateDirectory(dir);
        result.Folder = dir;
        manifest.Programs = InstalledPrograms();
        WritePrograms(Path.Combine(dir, ProgramsFileName), manifest);

        var buf = new byte[1 << 20];
        try
        {
            foreach (var (fi, file) in plan)
            {
                ct.ThrowIfCancellationRequested();
                var folder = manifest.Folders[fi];
                var rel = Path.GetRelativePath(folders[fi].Path, file.FullName);
                progress.Current = Path.Combine(folder.Name, rel);
                if (fat && file.Length > FatMaxFile)
                {
                    Skip($"{file.FullName}: over 4 GB, too big for a FAT32 drive (format it as exFAT to carry big files)");
                    continue;
                }
                var target = Path.Combine(dir, folder.Name, rel);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var hash = Copy(file.FullName, target, buf, progress, ct, quiet: true);
                    File.SetCreationTimeUtc(target, file.CreationTimeUtc);
                    File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc);
                    manifest.Files.Add(new TransferFile { F = fi, P = rel, S = file.Length, W = file.LastWriteTimeUtc, C = file.CreationTimeUtc, H = hash });
                    folder.Files++;
                    folder.Bytes += file.Length;
                    result.Copied++;
                    result.CopiedBytes += file.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDelete(target);
                    Skip($"{file.FullName}: {ex.Message}");
                }
                progress.FilesDone++;
            }
            manifest.Complete = true;
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        finally
        {
            // Saved even when stopped early, so what did get copied can still be loaded.
            DriveJobs.Save(Path.Combine(dir, ManifestName), manifest);
            ActivityLog.Write($"Transfer copy to {dir}: {result.Copied:N0} files ({Fmt.Size(result.CopiedBytes)}), " +
                              $"{result.Problems.Count} skipped, {result.CloudOnly} online-only{(result.Cancelled ? ", stopped early" : "")}.");
        }
        return result;

        void Skip(string why) { result.Problems.Add(why); manifest.Skipped.Add(why); }
    }

    private static void WritePrograms(string path, TransferManifest m)
    {
        var lines = new List<string>
        {
            $"Programs installed on {m.Computer} on {m.CreatedUtc.ToLocalTime():MMMM d, yyyy}",
            "Programs can't be copied to another PC; reinstall the ones you still use.",
            "",
        };
        lines.AddRange(m.Programs.Select(p => $"[ ] {p.Name}" + (p.Publisher is { Length: > 0 } ? $"  ({p.Publisher})" : "")));
        File.WriteAllLines(path, lines);
    }

    // ---- Load onto this PC -----------------------------------------------------------------

    public static TransferManifest? ReadManifest(string dir)
    {
        var file = Path.Combine(dir, ManifestName);
        if (!File.Exists(file)) return null;
        try
        {
            var m = JsonSerializer.Deserialize<TransferManifest>(File.ReadAllText(file), Json);
            return m?.Format == FormatName ? m : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Transfers sitting at the top of any plugged-in drive (or one folder down).</summary>
    public static List<FoundTransfer> FindOnDrives()
    {
        var found = new List<FoundTransfer>();
        foreach (var d in Drives.Usable())
        {
            IEnumerable<string> candidates;
            try
            {
                var top = Directory.EnumerateDirectories(d.RootDirectory.FullName).ToList();
                candidates = top.Concat(top.Where(t => !t.Contains("$") && !t.EndsWith("System Volume Information"))
                    .SelectMany(t => { try { return Directory.EnumerateDirectories(t); } catch (Exception) { return Enumerable.Empty<string>(); } }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var c in candidates.Where(c => Path.GetFileName(c).StartsWith("Reclaimer transfer", StringComparison.OrdinalIgnoreCase)))
                if (ReadManifest(c) is { } m) found.Add(new FoundTransfer(c, m));
        }
        return found.OrderByDescending(f => f.Manifest.CreatedUtc).ToList();
    }

    /// <summary>Where a carried folder lands on this PC: the matching personal folder, or a "From OLD-PC" folder.</summary>
    public static string DefaultTarget(TransferFolder f, TransferManifest m)
    {
        var loc = new KnownLocations();
        string? known = f.Key switch
        {
            "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "Videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "Downloads" => loc.Downloads,
            _ => null,
        };
        return string.IsNullOrEmpty(known) ? Path.Combine(loc.Profile, $"From {m.Computer}", f.Name) : known;
    }

    public static TransferResult Import(string dir, TransferManifest m, Func<TransferFolder, string> targetFor, TransferProgress progress, CancellationToken ct)
    {
        var result = new TransferResult { Folder = dir };
        progress.FilesTotal = m.Files.Count;
        progress.BytesTotal = m.TotalBytes;
        var created = new List<string>();
        var buf = new byte[1 << 20];
        var targets = m.Folders.Select(targetFor).ToList();
        try
        {
            foreach (var f in m.Files)
            {
                ct.ThrowIfCancellationRequested();
                var folder = m.Folders[f.F];
                var src = Path.Combine(dir, folder.Name, f.P);
                var target = Path.Combine(targets[f.F], f.P);
                progress.Current = Path.Combine(folder.Name, f.P);
                try
                {
                    if (!File.Exists(src)) { result.Problems.Add($"{src}: missing from the transfer drive"); continue; }
                    if (File.Exists(target))
                    {
                        if (SameContent(target, f, buf)) { result.AlreadyThere++; progress.BytesDone += f.S; continue; }
                        target = FreeName(target, m.Computer, f, buf, out bool same);
                        if (same) { result.AlreadyThere++; progress.BytesDone += f.S; continue; }
                        result.KeptBoth++;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var hash = Copy(src, target, buf, progress, ct, quiet: false);
                    if (!hash.Equals(f.H, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(target);
                        result.Problems.Add($"{src}: damaged on the transfer drive (its checksum doesn't match), not copied");
                        continue;
                    }
                    File.SetCreationTimeUtc(target, f.C);
                    File.SetLastWriteTimeUtc(target, f.W);
                    created.Add(target);
                    result.Copied++;
                    result.CopiedBytes += f.S;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Problems.Add($"{target}: {ex.Message}");
                }
                finally { progress.FilesDone++; }
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        finally
        {
            try
            {
                var logDir = Path.Combine(AppPaths.DataDir, "transfers");
                Directory.CreateDirectory(logDir);
                File.WriteAllLines(Path.Combine(logDir, $"loaded-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                    new[] { $"Loaded from {dir} ({m.Computer})", "" }.Concat(created));
            }
            catch (IOException) { }
            ActivityLog.Write($"Transfer loaded from {dir}: {result.Copied:N0} files ({Fmt.Size(result.CopiedBytes)}), " +
                              $"{result.AlreadyThere:N0} already here, {result.KeptBoth:N0} kept side by side, {result.Problems.Count} problems" +
                              $"{(result.Cancelled ? ", stopped early" : "")}.");
        }
        return result;
    }

    private static bool SameContent(string path, TransferFile f, byte[] buf)
    {
        var info = new FileInfo(path);
        if (info.Length != f.S) return false;
        return Hash(path, buf).Equals(f.H, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"report.docx" is taken by a different file: use "report (from OLD-PC).docx", then "(from OLD-PC 2)"...</summary>
    private static string FreeName(string path, string computer, TransferFile f, byte[] buf, out bool same)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, i == 1 ? $"{stem} (from {computer}){ext}" : $"{stem} (from {computer} {i}){ext}");
            if (!File.Exists(candidate)) { same = false; return candidate; }
            if (SameContent(candidate, f, buf)) { same = true; return candidate; }
        }
    }

    private static string Copy(string src, string dst, byte[] buf, TransferProgress progress, CancellationToken ct, bool quiet)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using var input = quiet ? QuietRead.Open(src, 1, FileOptions.SequentialScan)
                : new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            using var output = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            int r;
            while ((r = input.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buf, 0, r);
                hash.AppendData(buf, 0, r);
                progress.BytesDone += r;
            }
        }
        catch (OperationCanceledException) { TryDelete(dst); throw; }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string Hash(string path, byte[] buf)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        int r;
        while ((r = input.Read(buf, 0, buf.Length)) > 0) hash.AppendData(buf, 0, r);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
