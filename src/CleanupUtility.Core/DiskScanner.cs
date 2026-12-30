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
    public DirNode? Parent { get; }
    public List<DirNode> Children { get; } = new();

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
    public required TimeSpan Elapsed { get; init; }
    public required long DeniedDirs { get; init; }
}

/// <summary>
/// Walks a drive or folder once. Folder totals are kept for every folder; individual
/// files are kept only above a size threshold, which keeps memory low on big drives.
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

    private long _trackMin;
    private ConcurrentBag<FileEntry> _files = new();
    private ScanProgress _progress = new();
    private CancellationToken _ct;
    private ParallelOptions _parallel = new();
    private long _denied;

    public ScanResult Scan(string root, long trackFilesAtLeast, ScanProgress? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        _trackMin = trackFilesAtLeast;
        _files = new ConcurrentBag<FileEntry>();
        _progress = progress ?? new ScanProgress();
        _ct = ct;
        _parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount };
        _denied = 0;

        var full = Path.GetFullPath(root);
        var node = new DirNode(full, full, null);
        ScanDir(node, 0);

        return new ScanResult
        {
            Root = node,
            Files = _files.ToList(),
            Elapsed = sw.Elapsed,
            DeniedDirs = _denied,
        };
    }

    private Raw ToRaw(ref FileSystemEntry e)
    {
        bool dir = e.IsDirectory;
        long len = dir ? 0 : e.Length;
        // Only allocate a name string when we will keep it.
        string? name = dir || len >= _trackMin ? e.FileName.ToString() : null;
        return new Raw(name, dir, len, e.Attributes,
            e.CreationTimeUtc.UtcDateTime, e.LastWriteTimeUtc.UtcDateTime, e.LastAccessTimeUtc.UtcDateTime);
    }

    private void ScanDir(DirNode node, int depth)
    {
        _ct.ThrowIfCancellationRequested();
        long ownSize = 0, ownFiles = 0;
        DateTime newest = default;

        try
        {
            var en = new FileSystemEnumerable<Raw>(node.FullPath, ToRaw, DirOptions);
            foreach (var r in en)
            {
                if (r.IsDir)
                {
                    // Junctions and symlinks point at folders counted elsewhere.
                    if ((r.Attr & FileAttributes.ReparsePoint) != 0) continue;
                    node.Children.Add(new DirNode(r.Name!, Path.Join(node.FullPath, r.Name), node));
                    continue;
                }

                long size = (r.Attr & CloudOnly) != 0 ? 0 : r.Length;
                ownSize += size;
                ownFiles++;
                if (r.Written > newest) newest = r.Written;
                if (r.Name != null && size >= _trackMin)
                    _files.Add(new FileEntry(Path.Join(node.FullPath, r.Name), size, r.Created, r.Written, r.Accessed, r.Attr));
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

        long size2 = ownSize, files = ownFiles;
        foreach (var c in node.Children)
        {
            size2 += c.Size;
            files += c.Files;
            if (c.NewestWriteUtc > newest) newest = c.NewestWriteUtc;
        }
        node.Size = size2;
        node.Files = files;
        node.NewestWriteUtc = newest;
        node.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
    }
}
