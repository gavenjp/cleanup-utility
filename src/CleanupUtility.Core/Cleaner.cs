namespace CleanupUtility.Core;

public sealed record RemovalTarget(string Path, bool IsFolder, long Size, string Why);

public sealed class CleanOutcome
{
    public required Snapshot Snapshot { get; init; }
    public int Done { get; set; }
    public int Skipped { get; set; }
    public List<string> Problems { get; } = new();
    public long FreedNow => Snapshot.FreedNow;
    public long HeldInVault => Snapshot.HeldInVault;

    public string Summary()
    {
        var s = $"Freed {Fmt.Size(FreedNow)} now";
        if (HeldInVault > 0)
            s += $"; {Fmt.Size(HeldInVault)} more is held in the vault until {Snapshot.PurgeAfterUtc.ToLocalTime():MMM d}, so you can undo";
        if (Skipped > 0) s += $"; {Skipped:N0} items skipped (in use or protected)";
        return s + ".";
    }
}

/// <summary>
/// Last line of defence before anything is moved: re-checks every path at the moment of
/// removal, whatever the scan said earlier.
/// </summary>
public static class Safety
{
    /// <summary>Null when the path may be removed, otherwise the reason it may not.</summary>
    public static string? WhyNot(string path, bool isFolder, KnownLocations loc)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { return "invalid path"; }

        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return "network paths are not supported";
        if (KnownLocations.Norm(full).Length <= 3) return "a whole drive";
        if (loc.IsBoundary(full)) return "a main user folder";
        // The one exception inside AppData: a program's own folder that still looks left behind by an
        // uninstall (nothing installed by that name, untouched for months, no program files in it).
        if (loc.IsProtectedSystem(full)
            && !(isFolder && LeftoverFolders.IsRemovableLeftover(full, loc)))
            return "a Windows or program folder";
        if (KnownLocations.IsUnder(full, AppPaths.DataDir) || KnownLocations.IsUnder(full, AppPaths.LegacyDataDir))
            return "this app's own data";
        if (full.Contains(@"\" + AppPaths.OtherDriveVaultName, StringComparison.OrdinalIgnoreCase)) return "the vault";
        var exe = Environment.ProcessPath;
        if (exe != null && (KnownLocations.IsUnder(exe, full) || string.Equals(exe, full, StringComparison.OrdinalIgnoreCase)))
            return "this app itself";

        FileAttributes attr;
        try { attr = File.GetAttributes(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "no longer exists"; }

        bool isDir = (attr & FileAttributes.Directory) != 0;
        if (isDir != isFolder) return "changed since the scan";
        if ((attr & FileAttributes.ReparsePoint) != 0) return "a link to somewhere else";
        if ((attr & FileAttributes.System) != 0) return "a system file";
        return null;
    }
}

public static class Cleaner
{
    /// <summary>
    /// Cleans junk rules. With a keep period, files go to the vault (compressed) and can be
    /// restored; with 0 they are deleted. Files changed inside a rule's minimum age, or in
    /// use, are left alone.
    /// </summary>
    /// <param name="onlyDrives">Drive roots (e.g. C:\) to clean; anything on other drives is left
    /// alone. Null cleans wherever the rules point.</param>
    public static CleanOutcome CleanJunk(IEnumerable<JunkRule> rules, int keepDays, SnapshotKind kind,
        Action<string>? status, CancellationToken ct, IReadOnlyCollection<string>? onlyDrives = null)
    {
        var snap = Snapshot.Create(kind, kind == SnapshotKind.AutoClean ? "Auto Clean: junk" : "Junk cleanup", keepDays);
        var outcome = new CleanOutcome { Snapshot = snap };
        var vaulted = new List<string>();
        var now = DateTime.UtcNow;
        bool Allowed(string path) => JunkScanner.OnDrives(path, onlyDrives);

        foreach (var r in JunkScanner.Resolve(rules))
        {
            ct.ThrowIfCancellationRequested();
            status?.Invoke($"Cleaning {r.Rule.Name}");

            if (r.Rule.Kind == JunkKind.RecycleBin)
            {
                // One bin per drive: empty only the bins on allowed drives.
                IEnumerable<string?> bins = onlyDrives ?? (IEnumerable<string?>)new string?[] { null };
                foreach (var bin in bins)
                {
                    var (bytes, count) = RecycleBin.Query(bin);
                    if (count > 0 && RecycleBin.Empty(bin))
                    {
                        snap.FreedNow += bytes;
                        snap.Items.Add(new SnapshotItem
                        {
                            OriginalPath = bin == null ? "Recycle Bin" : $"Recycle Bin ({bin.TrimEnd('\\')})", Size = bytes,
                            Note = $"{count:N0} items emptied permanently",
                        });
                        outcome.Done++;
                    }
                }
                continue;
            }

            var cutoff = JunkRule.Cutoff(r.Rule, now);
            foreach (var root in r.Roots.Where(Allowed))
            {
                var files = JunkScanner.ListFiles(root, r.Rule.FileGlob, withPaths: true)
                    .Where(f => f.WrittenUtc <= cutoff)
                    .ToList();
                var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!KnownLocations.IsUnder(f.Path, root)) continue;
                    try
                    {
                        var attr = File.GetAttributes(f.Path);
                        if ((attr & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) { outcome.Skipped++; continue; }

                        if (keepDays <= 0)
                        {
                            if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(f.Path, attr & ~FileAttributes.ReadOnly);
                            File.Delete(f.Path);
                            snap.FreedNow += f.Length;
                            snap.Items.Add(new SnapshotItem { OriginalPath = f.Path, Size = f.Length, Note = "junk" });
                        }
                        else
                        {
                            var dest = VaultPath(snap, f.Path);
                            var destDir = Path.GetDirectoryName(dest)!;
                            if (createdDirs.Add(destDir)) Directory.CreateDirectory(destDir);
                            File.Move(f.Path, dest);
                            vaulted.Add(dest);
                            snap.Items.Add(new SnapshotItem
                            {
                                OriginalPath = f.Path, VaultPath = dest, Size = f.Length,
                                LastWriteUtc = f.WrittenUtc, Note = "junk",
                            });
                        }
                        outcome.Done++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        outcome.Skipped++; // usually open in a running app
                    }
                }
            }
        }

        Finish(outcome, vaulted, files: true, status, ct);
        return outcome;
    }

    /// <summary>Moves chosen files and folders into the vault. Every item is re-checked by <see cref="Safety"/> first.</summary>
    public static CleanOutcome Remove(IEnumerable<RemovalTarget> targets, int keepDays, SnapshotKind kind, string title,
        KnownLocations loc, Action<string>? status, CancellationToken ct)
    {
        var snap = Snapshot.Create(kind, title, Math.Max(1, keepDays));
        var outcome = new CleanOutcome { Snapshot = snap };
        var vaulted = new List<(string Path, bool Folder)>();

        foreach (var t in targets)
        {
            ct.ThrowIfCancellationRequested();
            var why = Safety.WhyNot(t.Path, t.IsFolder, loc);
            if (why != null)
            {
                outcome.Skipped++;
                outcome.Problems.Add($"{t.Path}: skipped, {why}");
                continue;
            }

            status?.Invoke($"Moving {Path.GetFileName(t.Path)} to the vault");
            try
            {
                var dest = VaultPath(snap, t.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                DateTime? written = t.IsFolder ? null : File.GetLastWriteTimeUtc(t.Path);
                if (t.IsFolder) Directory.Move(t.Path, dest); else File.Move(t.Path, dest);
                vaulted.Add((dest, t.IsFolder));
                snap.Items.Add(new SnapshotItem
                {
                    OriginalPath = t.Path, VaultPath = dest, Size = t.Size, IsFolder = t.IsFolder,
                    LastWriteUtc = written, Note = t.Why,
                });
                outcome.Done++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outcome.Skipped++;
                outcome.Problems.Add($"{t.Path}: {ex.Message}");
            }
        }

        foreach (var (p, folder) in vaulted)
        {
            if (ct.IsCancellationRequested) break;
            status?.Invoke($"Compressing {Path.GetFileName(p)} in the vault");
            NtfsCompression.SetTree(p, folder, compress: true, ct);
        }
        Finish(outcome, vaulted.Select(v => v.Path).ToList(), files: false, status, CancellationToken.None);
        return outcome;
    }

    private static void Finish(CleanOutcome o, List<string> vaulted, bool files, Action<string>? status, CancellationToken ct)
    {
        var snap = o.Snapshot;
        if (vaulted.Count > 0)
        {
            if (files)
            {
                status?.Invoke("Compressing the vault");
                foreach (var v in vaulted)
                {
                    if (ct.IsCancellationRequested) break;
                    NtfsCompression.SetTree(v, isFolder: false, compress: true);
                }
            }
            long held = snap.VaultDirs.Sum(SafeDelete.OnDiskSize);
            long moved = snap.Items.Where(i => i.VaultPath != null).Sum(i => i.Size);
            snap.HeldInVault = held;
            snap.FreedNow += Math.Max(0, moved - held); // what compression saved right away
        }

        if (snap.Items.Count > 0)
        {
            SnapshotStore.Save(snap);
            ActivityLog.Write($"{snap.Title} ({snap.Id}): {snap.Items.Count:N0} items. {o.Summary()}");
        }
        foreach (var p in o.Problems.Take(50)) ActivityLog.Write("  " + p);
    }

    /// <summary>C:\Users\me\x.zip becomes &lt;vault&gt;\&lt;snapshot&gt;\C\Users\me\x.zip.</summary>
    private static string VaultPath(Snapshot snap, string original)
    {
        var full = Path.GetFullPath(original);
        var root = Path.GetPathRoot(full)!;
        var drive = root.TrimEnd('\\', ':');
        return Path.Combine(snap.VaultDirFor(full), drive, full[root.Length..]);
    }
}
