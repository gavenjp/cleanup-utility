using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;

namespace CleanupUtility.Core;

public sealed class DirNode
{
    public DirNode(string name, string fullPath, DirNode? parent)
    {
        Name = name;
        FullPath = fullPath;
        Parent = parent;
    }

    public string Name { get; }
    public string FullPath { get; }
    public DirNode? Parent { get; internal set; }

    /// <summary>True for the "This PC" node that holds several drives; it has no real path.</summary>
    public bool IsVirtual { get; internal set; }
    public List<DirNode> Children { get; } = new();

    /// <summary>Files directly in this folder that are at or above the tracking threshold.</summary>
    public List<FileEntry>? LargeFiles { get; internal set; }

    /// <summary>Bytes of files directly in this folder.</summary>
    public long OwnSize { get; internal set; }
    public long OwnFiles { get; internal set; }
    public DateTime OwnNewestWriteUtc { get; internal set; }

    /// <summary>Bytes of everything under this folder.</summary>
    public long Size { get; internal set; }
    public long Files { get; internal set; }
    public DateTime NewestWriteUtc { get; internal set; }

    public bool AccessDenied { get; internal set; }
}

public sealed record FileEntry(
    string FullPath, long Size, DateTime CreatedUtc, DateTime WrittenUtc, DateTime AccessedUtc,
    FileAttributes Attributes)
{
    public string Name => Path.GetFileName(FullPath);
    public string Extension => Path.GetExtension(FullPath).ToLowerInvariant();
}

/// <summary>Total bytes and file count for one extension ("" for files without one).</summary>
public sealed record ExtensionStat(string Extension, long Bytes, long Count);

/// <summary>Live counters a UI can poll while a scan runs.</summary>
public sealed class ScanProgress
{
    internal long files, dirs, bytes;
    public long Files => Interlocked.Read(ref files);
    public long Dirs => Interlocked.Read(ref dirs);
    public long Bytes => Interlocked.Read(ref bytes);
    public volatile string Phase = "Scanning";
}

public sealed class ScanResult
{
    public required DirNode Root { get; init; }
    /// <summary>Every file at or above the tracking threshold.</summary>
    public required List<FileEntry> Files { get; init; }
    /// <summary>Every file on the drive grouped by extension, largest first.</summary>
    public required List<ExtensionStat> Extensions { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required long DeniedDirs { get; init; }
}

/// <summary>
/// Walks a drive or folder once. Folder totals and per-extension totals are kept for
/// everything; individual files only above a size threshold, which keeps memory low.
/// </summary>
public sealed class DiskScanner
{
    // Cloud placeholders (OneDrive "online-only") report a size but use no disk space.
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudOnly = FileAttributes.Offline | RecallOnDataAccess;

    private static readonly EnumerationOptions DirOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private readonly record struct Raw(
        string? Name, bool IsDir, long Length, FileAttributes Attr, DateTime Created, DateTime Written, DateTime Accessed);

    private sealed class Counter { public long Bytes, Count; }

    /// <summary>Per-thread extension totals. Short ASCII extensions are packed into a ulong so counting allocates nothing.</summary>
    private sealed class ExtTable
    {
        public readonly Dictionary<ulong, Counter> Packed = new();
        public readonly Dictionary<string, Counter> Other = new(StringComparer.Ordinal);

        public void Add(ReadOnlySpan<char> fileName, long size)
        {
            Counter? c;
            if (TryPack(fileName, out var key))
            {
                if (!Packed.TryGetValue(key, out c)) Packed[key] = c = new Counter();
            }
            else
            {
                var ext = Path.GetExtension(fileName).ToString().ToLowerInvariant();
                if (!Other.TryGetValue(ext, out c)) Other[ext] = c = new Counter();
            }
            c.Bytes += size;
            c.Count++;
        }

        private static bool TryPack(ReadOnlySpan<char> name, out ulong key)
        {
            key = 0;
            int dot = name.LastIndexOf('.');
            if (dot < 0) return true; // no extension: key 0
            var ext = name[(dot + 1)..];
            if (ext.Length == 0 || ext.Length > 8) return false;
            foreach (char ch in ext)
            {
                if (ch > 127) return false;
                char lower = ch is >= 'A' and <= 'Z' ? (char)(ch | 0x20) : ch;
                key = (key << 8) | lower;
            }
            return true;
        }

        public static string Unpack(ulong key)
        {
            if (key == 0) return "";
            Span<char> buf = stackalloc char[9];
            int n = 0;
            for (int shift = 56; shift >= 0; shift -= 8)
            {
                var b = (char)((key >> shift) & 0xFF);
                if (b != 0) buf[1 + n++] = b;
            }
            buf[0] = '.';
            return new string(buf[..(n + 1)]);
        }
    }

    private long _trackMin;
    private ConcurrentBag<FileEntry> _files = new();
    private ThreadLocal<ExtTable> _ext = new(() => new ExtTable(), trackAllValues: true);
    private ScanProgress _progress = new();
    private CancellationToken _ct;
    private ParallelOptions _parallel = new();
    private long _denied;

    public ScanResult Scan(string root, long trackFilesAtLeast, ScanProgress? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        _trackMin = trackFilesAtLeast;
        _files = new ConcurrentBag<FileEntry>();
        _ext = new ThreadLocal<ExtTable>(() => new ExtTable(), trackAllValues: true);
        _progress = progress ?? new ScanProgress();
        _ct = ct;
        _parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount };
        _denied = 0;

        var full = Path.GetFullPath(root);
        var node = new DirNode(full, full, null);
        try
        {
            ScanDir(node, 0);
            return new ScanResult
            {
                Root = node,
                Files = _files.ToList(),
                Extensions = MergeExtensions(),
                Elapsed = sw.Elapsed,
                DeniedDirs = _denied,
            };
        }
        finally
        {
            _ext.Dispose();
        }
    }

    public const string AllDrivesName = "This PC";

    /// <summary>
    /// Scans several drives at once (each drive is its own device, so they run in parallel)
    /// and joins them under one "This PC" folder.
    /// </summary>
    public static ScanResult ScanMany(IReadOnlyList<string> roots, long trackFilesAtLeast, ScanProgress? progress, CancellationToken ct)
    {
        if (roots.Count == 1) return new DiskScanner().Scan(roots[0], trackFilesAtLeast, progress, ct);

        var sw = Stopwatch.StartNew();
        var results = new ScanResult[roots.Count];
        Parallel.For(0, roots.Count, new ParallelOptions { CancellationToken = ct },
            i => results[i] = new DiskScanner().Scan(roots[i], trackFilesAtLeast, progress, ct));

        var pc = new DirNode(AllDrivesName, AllDrivesName, null) { IsVirtual = true };
        foreach (var r in results.OrderByDescending(r => r.Root.Size))
        {
            r.Root.Parent = pc;
            pc.Children.Add(r.Root);
            pc.Size += r.Root.Size;
            pc.Files += r.Root.Files;
            if (r.Root.NewestWriteUtc > pc.NewestWriteUtc) pc.NewestWriteUtc = r.Root.NewestWriteUtc;
        }

        var ext = results.SelectMany(r => r.Extensions)
            .GroupBy(e => e.Extension, StringComparer.Ordinal)
            .Select(g => new ExtensionStat(g.Key, g.Sum(e => e.Bytes), g.Sum(e => e.Count)))
            .OrderByDescending(e => e.Bytes)
            .ToList();

        return new ScanResult
        {
            Root = pc,
            Files = results.SelectMany(r => r.Files).ToList(),
            Extensions = ext,
            Elapsed = sw.Elapsed,
            DeniedDirs = results.Sum(r => r.DeniedDirs),
        };
    }

    private List<ExtensionStat> MergeExtensions()
    {
        var total = new Dictionary<string, (long Bytes, long Count)>(StringComparer.Ordinal);
        void Add(string ext, Counter c)
        {
            total.TryGetValue(ext, out var t);
            total[ext] = (t.Bytes + c.Bytes, t.Count + c.Count);
        }
        foreach (var table in _ext.Values)
        {
            foreach (var (k, c) in table.Packed) Add(ExtTable.Unpack(k), c);
            foreach (var (k, c) in table.Other) Add(k, c);
        }
        return total.Select(kv => new ExtensionStat(kv.Key, kv.Value.Bytes, kv.Value.Count))
            .OrderByDescending(e => e.Bytes)
            .ToList();
    }

    private void ScanDir(DirNode node, int depth)
    {
        _ct.ThrowIfCancellationRequested();
        long ownSize = 0, ownFiles = 0;
        DateTime newest = default;
        var ext = _ext.Value!;
        long trackMin = _trackMin;

        try
        {
            var en = new FileSystemEnumerable<Raw>(node.FullPath, (ref FileSystemEntry e) =>
            {
                bool dir = e.IsDirectory;
                long len = 0;
                if (!dir)
                {
                    len = (e.Attributes & CloudOnly) != 0 ? 0 : e.Length;
                    ext.Add(e.FileName, len);
                }
                // Only allocate a name string when we will keep it.
                string? name = dir || len >= trackMin ? e.FileName.ToString() : null;
                return new Raw(name, dir, len, e.Attributes,
                    e.CreationTimeUtc.UtcDateTime, e.LastWriteTimeUtc.UtcDateTime, e.LastAccessTimeUtc.UtcDateTime);
            }, DirOptions);

            foreach (var r in en)
            {
                if (r.IsDir)
                {
                    // Junctions and symlinks point at folders counted elsewhere.
                    if ((r.Attr & FileAttributes.ReparsePoint) != 0) continue;
                    node.Children.Add(new DirNode(r.Name!, Path.Join(node.FullPath, r.Name), node));
                    continue;
                }

                ownSize += r.Length;
                ownFiles++;
                if (r.Written > newest) newest = r.Written;
                if (r.Name != null)
                {
                    var fe = new FileEntry(Path.Join(node.FullPath, r.Name), r.Length, r.Created, r.Written, r.Accessed, r.Attr);
                    _files.Add(fe);
                    (node.LargeFiles ??= new List<FileEntry>()).Add(fe);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            node.AccessDenied = true;
            Interlocked.Increment(ref _denied);
        }

        Interlocked.Add(ref _progress.files, ownFiles);
        Interlocked.Add(ref _progress.bytes, ownSize);
        Interlocked.Increment(ref _progress.dirs);

        if (node.Children.Count > 1 && depth < 3)
            Parallel.ForEach(node.Children, _parallel, c => ScanDir(c, depth + 1));
        else
            foreach (var c in node.Children) ScanDir(c, depth + 1);

        node.OwnSize = ownSize;
        node.OwnFiles = ownFiles;
        node.OwnNewestWriteUtc = newest;
        node.LargeFiles?.Sort((a, b) => b.Size.CompareTo(a.Size));

        long size = ownSize, files = ownFiles;
        foreach (var c in node.Children)
        {
            size += c.Size;
            files += c.Files;
            if (c.NewestWriteUtc > newest) newest = c.NewestWriteUtc;
        }
        node.Size = size;
        node.Files = files;
        node.NewestWriteUtc = newest;
        node.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
    }
}
