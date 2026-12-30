using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanupUtility.Core;

public enum SnapshotKind { Junk, Removal, AutoClean }

public sealed class SnapshotItem
{
    public string OriginalPath { get; set; } = "";
    /// <summary>Where the item sits in the vault; null when it was deleted outright (junk with no keep period, Recycle Bin).</summary>
    public string? VaultPath { get; set; }
    public long Size { get; set; }
    public bool IsFolder { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    public string? Note { get; set; }
    public bool Restored { get; set; }
}

/// <summary>One cleanup: what was removed, where it went, and until when it can be restored.</summary>
public sealed class Snapshot
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public SnapshotKind Kind { get; set; }
    public string Title { get; set; } = "";
    public DateTime PurgeAfterUtc { get; set; }
    public bool Purged { get; set; }
    public long FreedNow { get; set; }
    public long HeldInVault { get; set; }
    public List<string> VaultDirs { get; set; } = new();
    public List<SnapshotItem> Items { get; set; } = new();

    [JsonIgnore] public bool CanRestore => !Purged && Items.Any(i => i.VaultPath != null && !i.Restored);

    /// <summary>Drives this snapshot's vault lives on that are not plugged in right now (USB sticks).</summary>
    [JsonIgnore]
    public List<string> MissingDrives => VaultDirs
        .Select(d => Path.GetPathRoot(d)!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(r => !Directory.Exists(r))
        .ToList();
    [JsonIgnore] public long TotalSize => Items.Sum(i => i.Size);

    public static Snapshot Create(SnapshotKind kind, string title, int keepDays)
    {
        var now = DateTime.UtcNow;
        return new Snapshot
        {
            Id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
            CreatedUtc = now,
            Kind = kind,
            Title = title,
            PurgeAfterUtc = now.AddDays(Math.Max(0, keepDays)),
        };
    }

    /// <summary>This snapshot's folder inside the vault on the same drive as <paramref name="path"/>.</summary>
    public string VaultDirFor(string path)
    {
        var vault = AppPaths.VaultRootFor(path);
        var dir = Path.Combine(vault, Id);
        if (!VaultDirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
        {
            VaultDirs.Add(dir);
            if (!Directory.Exists(vault) && vault.EndsWith(AppPaths.OtherDriveVaultName, StringComparison.OrdinalIgnoreCase))
            {
                // On other drives the vault sits at the root; keep it out of sight in File Explorer.
                var di = Directory.CreateDirectory(vault);
                di.Attributes |= FileAttributes.Hidden;
            }
        }
        return dir;
    }
}

public sealed class RestoreResult
{
    public int Restored { get; set; }
    public int Skipped { get; set; }
    public List<string> Problems { get; } = new();
}

public static class SnapshotStore
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static readonly object Gate = new();

    public static void Save(Snapshot s)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(AppPaths.SnapshotsDir);
            var file = Path.Combine(AppPaths.SnapshotsDir, s.Id + ".json");
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
            File.Move(tmp, file, overwrite: true);
        }
    }

    public static List<Snapshot> LoadAll()
    {
        var list = new List<Snapshot>();
        if (!Directory.Exists(AppPaths.SnapshotsDir)) return list;
        foreach (var file in Directory.EnumerateFiles(AppPaths.SnapshotsDir, "*.json"))
        {
            try
            {
                var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(file), Json);
                if (s == null) continue;
                s.VaultDirs = s.VaultDirs.Select(d => AppPaths.Remap(d)!).ToList();
                foreach (var i in s.Items) i.VaultPath = AppPaths.Remap(i.VaultPath);
                list.Add(s);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                ActivityLog.Write($"Could not read snapshot {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        return list.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    /// <summary>Moves vaulted items back where they came from.</summary>
    public static RestoreResult Restore(Snapshot s, IEnumerable<SnapshotItem>? only = null)
    {
        var result = new RestoreResult();
        var items = (only ?? s.Items).Where(i => i.VaultPath != null && !i.Restored).ToList();

        foreach (var item in items)
        {
            try
            {
                var vaultDrive = Path.GetPathRoot(item.VaultPath!)!;
                if (!Directory.Exists(vaultDrive))
                {
                    result.Skipped++;
                    result.Problems.Add($"Plug in drive {vaultDrive.TrimEnd('\\')} to restore {item.OriginalPath}");
                    continue;
                }
                if (!Exists(item.VaultPath!, item.IsFolder))
                {
                    result.Skipped++;
                    result.Problems.Add($"Missing from vault: {item.OriginalPath}");
                    continue;
                }

                var target = item.OriginalPath;
                if (Exists(target, item.IsFolder) || Exists(target, !item.IsFolder))
                {
                    // Junk caches are rebuilt by their apps; a fresh copy already exists, keep it.
                    if (s.Kind == SnapshotKind.Junk || item.Note == "junk")
                    {
                        result.Skipped++;
                        continue;
                    }
                    target = FreeName(target);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                NtfsCompression.SetTree(item.VaultPath!, item.IsFolder, compress: false);
                if (item.IsFolder) Directory.Move(item.VaultPath!, target);
                else
                {
                    File.Move(item.VaultPath!, target);
                    if (item.LastWriteUtc is { } t) File.SetLastWriteTimeUtc(target, t);
                }
                item.Restored = true;
                result.Restored++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Skipped++;
                result.Problems.Add($"{item.OriginalPath}: {ex.Message}");
            }
        }

        // What the vault still holds for this cleanup (a partial restore shrinks it). Only when every
        // vault drive is plugged in; otherwise the part on the missing drive can't be measured.
        if (result.Restored > 0 && s.MissingDrives.Count == 0)
            s.HeldInVault = s.VaultDirs.Where(Directory.Exists).Sum(SafeDelete.OnDiskSize);
        Save(s);
        ActivityLog.Write($"Restored {result.Restored} items from \"{s.Title}\" ({s.Id}); {result.Skipped} skipped.");
        return result;
    }

    /// <summary>Permanently deletes this snapshot's vault contents. Returns bytes freed on disk.</summary>
    public static long Purge(Snapshot s, string reason)
    {
        // Never mark a snapshot purged while part of its vault is on an unplugged drive:
        // those files would sit there forever. Try again when the drive is back.
        if (s.MissingDrives.Count > 0)
        {
            ActivityLog.Write($"Purge of \"{s.Title}\" ({s.Id}) waits for drive {string.Join(", ", s.MissingDrives)}.");
            return 0;
        }
        long freed = 0;
        foreach (var dir in s.VaultDirs)
        {
            freed += SafeDelete.OnDiskSize(dir);
            SafeDelete.Tree(dir);
            RemoveEmptyDriveVault(dir);
        }
        s.Purged = true;
        s.HeldInVault = 0;
        Save(s);
        ActivityLog.Write($"Purged \"{s.Title}\" ({s.Id}), {Fmt.Size(freed)} freed: {reason}.");
        return freed;
    }

    /// <summary>Leaves no empty hidden vault folder behind on a USB stick or second drive.</summary>
    private static void RemoveEmptyDriveVault(string snapshotVaultDir)
    {
        var parent = Path.GetDirectoryName(snapshotVaultDir);
        if (parent == null || !string.Equals(Path.GetFileName(parent), AppPaths.OtherDriveVaultName, StringComparison.OrdinalIgnoreCase))
            return;
        // Only the vault at a drive's root, never a folder that merely shares the name.
        if (!string.Equals(Path.GetDirectoryName(parent), Path.GetPathRoot(parent), StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static long PurgeExpired()
    {
        long freed = 0;
        foreach (var s in LoadAll().Where(s => !s.Purged && s.PurgeAfterUtc <= DateTime.UtcNow))
            freed += Purge(s, "keep period ended");
        return freed;
    }

    /// <summary>When a drive is nearly full, purge oldest snapshots first until it has <paramref name="wantFreeBytes"/> free.</summary>
    public static long PurgeForSpace(string driveRoot, long wantFreeBytes)
    {
        long freed = 0;
        foreach (var s in LoadAll().Where(s => !s.Purged).OrderBy(s => s.CreatedUtc))
        {
            var free = new DriveInfo(driveRoot).AvailableFreeSpace;
            if (free >= wantFreeBytes) break;
            if (!s.VaultDirs.Any(d => KnownLocations.IsUnder(d, driveRoot.TrimEnd('\\')))) continue;
            freed += Purge(s, $"drive {driveRoot} was nearly full ({Fmt.Size(free)} free)");
        }
        return freed;
    }

    public static long VaultOnDiskBytes() => AppPaths.AllVaultRoots().Sum(SafeDelete.OnDiskSize);

    private static bool Exists(string path, bool folder) => folder ? Directory.Exists(path) : File.Exists(path);

    private static string FreeName(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, i == 1 ? $"{stem} (restored){ext}" : $"{stem} (restored {i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
