using System.Security.Cryptography;

namespace CleanupUtility.Core;

/// <summary>
/// Finds files with identical content: group by size, then compare a quick hash of the
/// first and last 64 KB, then a full SHA-256 only for files that still match.
/// </summary>
public static class DuplicateFinder
{
    private const int Chunk = 64 * 1024;

    public static List<List<FileEntry>> Find(
        IEnumerable<FileEntry> files, long minSize, long maxBytesToHash, Action<string>? status, CancellationToken ct)
    {
        var groups = files.Where(f => f.Size >= minSize)
            .GroupBy(f => f.Size)
            .Where(g => g.Skip(1).Any())
            .OrderByDescending(g => g.Key)
            .ToList();

        var result = new List<List<FileEntry>>();
        long hashed = 0;

        foreach (var sizeGroup in groups)
        {
            ct.ThrowIfCancellationRequested();
            var quickMatches = sizeGroup
                .Select(f => (File: f, Hash: TryHash(f.FullPath, quick: true)))
                .Where(x => x.Hash != null)
                .GroupBy(x => x.Hash!, StringComparer.Ordinal)
                .Where(g => g.Skip(1).Any());

            foreach (var q in quickMatches)
            {
                var members = q.Select(x => x.File).ToList();
                long cost = sizeGroup.Key * members.Count;
                if (hashed + cost > maxBytesToHash) continue;
                hashed += cost;
                status?.Invoke($"Comparing possible duplicates ({Fmt.Size(hashed)} read)");

                var fullMatches = members
                    .Select(f => (File: f, Hash: TryHash(f.FullPath, quick: false)))
                    .Where(x => x.Hash != null)
                    .GroupBy(x => x.Hash!, StringComparer.Ordinal)
                    .Where(g => g.Skip(1).Any());

                foreach (var g in fullMatches) result.Add(g.Select(x => x.File).ToList());
            }
        }

        return result;
    }

    private static string? TryHash(string path, bool quick)
    {
        try
        {
            using var fs = QuietRead.Open(path, Chunk, quick ? FileOptions.RandomAccess : FileOptions.SequentialScan);
            if (!quick) return Convert.ToHexString(SHA256.HashData(fs));

            var buf = new byte[Chunk];
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            h.AppendData(buf, 0, n);
            if (fs.Length > Chunk * 2)
            {
                fs.Seek(-Chunk, SeekOrigin.End);
                n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
                h.AppendData(buf, 0, n);
            }
            return Convert.ToHexString(h.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
