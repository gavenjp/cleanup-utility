using System.Diagnostics;
using System.Security.Cryptography;
using CleanupUtility.Core;

/// <summary>
/// End-to-end check of the vault on throwaway files: remove, restore, purge, junk aging,
/// junction safety and refusals. Run with CLEANUP_UTILITY_DATA pointing at a scratch folder.
/// </summary>
internal static class SelfTest
{
    private static int _fails;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
        if (!ok) _fails++;
    }

    public static int Run(string scratch)
    {
        if (Environment.GetEnvironmentVariable("CLEANUP_UTILITY_DATA") is not { Length: > 0 })
        {
            Console.WriteLine("Set CLEANUP_UTILITY_DATA to a scratch folder first.");
            return 2;
        }
        var root = Path.Combine(Path.GetFullPath(scratch), "selftest");
        if (Directory.Exists(root)) SafeDelete.Tree(root);
        var area = Directory.CreateDirectory(Path.Combine(root, "area")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var sentinel = Path.Combine(outside, "must-survive.txt");
        File.WriteAllText(sentinel, "if this is deleted, a junction was followed");

        // Test data: a compressible file, a read-only file, a folder with a nested junction.
        var big = Path.Combine(area, "big-log.txt");
        File.WriteAllText(big, string.Concat(Enumerable.Repeat("compressible line of text 0123456789\n", 200_000)));
        var oldTime = DateTime.UtcNow.AddDays(-400);
        File.SetLastWriteTimeUtc(big, oldTime);
        var ro = Path.Combine(area, "readonly.bin");
        File.WriteAllBytes(ro, RandomNumberGenerator.GetBytes(50_000));
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        var folder = Directory.CreateDirectory(Path.Combine(area, "project", "node_modules")).FullName;
        for (int i = 0; i < 20; i++) File.WriteAllText(Path.Combine(folder, $"m{i}.js"), new string('x', 20_000 + i));
        var link = Path.Combine(folder, "link-outside");
        // FAT32 and exFAT (most USB sticks) cannot hold junctions, so those checks are skipped there.
        bool junctions = new DriveInfo(root).DriveFormat is "NTFS" or "ReFS";
        if (junctions)
        {
            RunCmd($"mklink /J \"{link}\" \"{outside}\"");
            Check(Directory.Exists(link), "test junction created");
        }
        else Console.WriteLine($"  SKIP  junction checks ({new DriveInfo(root).DriveFormat} drives have no junctions)");
        var driveVault = Path.Combine(Path.GetPathRoot(root)!, AppPaths.OtherDriveVaultName);
        bool driveVaultBefore = Directory.Exists(driveVault);

        var hashes = HashTree(area);
        var loc = new KnownLocations();

        Console.WriteLine("Remove to vault:");
        var targets = new[]
        {
            new RemovalTarget(big, false, new FileInfo(big).Length, "test"),
            new RemovalTarget(ro, false, 50_000, "test"),
            new RemovalTarget(folder, true, 0, "test"),
        };
        var removed = Cleaner.Remove(targets, 14, SnapshotKind.Removal, "self-test", loc, null, CancellationToken.None);
        Check(removed.Done == 3, $"3 items moved ({removed.Done}, problems: {string.Join(" | ", removed.Problems)})");
        Check(!File.Exists(big) && !File.Exists(ro) && !Directory.Exists(folder), "originals gone");
        Check(File.Exists(sentinel), "junction target untouched");
        var vaultBig = removed.Snapshot.Items.First(i => i.OriginalPath == big).VaultPath!;
        bool compressed = (File.GetAttributes(vaultBig) & FileAttributes.Compressed) != 0;
        Console.WriteLine($"        vault: {Fmt.Size(removed.HeldInVault)} on disk, freed now {Fmt.Size(removed.FreedNow)}, compressed={compressed}");
        Check(compressed ? removed.FreedNow > 0 : true, "compression saved space (if the drive is NTFS)");

        Console.WriteLine("Restore:");
        var snap = SnapshotStore.LoadAll().First(s => s.Id == removed.Snapshot.Id);
        var restored = SnapshotStore.Restore(snap);
        Check(restored.Restored == 3, $"3 items restored ({restored.Restored}; {string.Join(" | ", restored.Problems)})");
        var after = HashTree(area);
        Check(hashes.Count == after.Count && hashes.All(kv => after.TryGetValue(kv.Key, out var h) && h == kv.Value),
            $"every byte identical after restore ({after.Count} files)");
        Check(Math.Abs((File.GetLastWriteTimeUtc(big) - oldTime).TotalSeconds) < 2, "modified date kept");
        Check((File.GetAttributes(big) & FileAttributes.Compressed) == 0, "restored file decompressed");
        Check((!junctions || Directory.Exists(link)) && File.Exists(sentinel), "junction restored, target intact");

        Console.WriteLine("Purge:");
        var again = Cleaner.Remove(new[] { new RemovalTarget(folder, true, 0, "test") }, 14, SnapshotKind.Removal,
            "self-test purge", loc, null, CancellationToken.None);
        var snap2 = SnapshotStore.LoadAll().First(s => s.Id == again.Snapshot.Id);
        SnapshotStore.Purge(snap2, "self-test");
        Check(snap2.VaultDirs.All(d => !Directory.Exists(d)), "vault folder deleted");
        Check(File.Exists(sentinel), "purge did not follow the junction");

        Console.WriteLine("Safety refusals:");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var p in new[] { profile, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     loc.Downloads, Path.GetPathRoot(profile)!, AppPaths.DataDir, Environment.ProcessPath! })
        {
            bool isDir = Directory.Exists(p);
            Check(Safety.WhyNot(p, isDir, loc) != null, $"refuses {p} ({Safety.WhyNot(p, isDir, loc)})");
        }

        Console.WriteLine("Junk aging:");
        var junkDir = Directory.CreateDirectory(Path.Combine(root, "junk")).FullName;
        var oldJunk = Path.Combine(junkDir, "old.tmp");
        var newJunk = Path.Combine(junkDir, "new.tmp");
        File.WriteAllText(oldJunk, new string('j', 100_000));
        File.WriteAllText(newJunk, new string('n', 100_000));
        File.SetLastWriteTimeUtc(oldJunk, DateTime.UtcNow.AddDays(-3));
        var rule = new JunkRule("test", "Test junk", "Test", "", new[] { junkDir });
        var j = Cleaner.CleanJunk(new[] { rule }, 2, SnapshotKind.Junk, null, CancellationToken.None);
        Check(!File.Exists(oldJunk) && File.Exists(newJunk), "old junk vaulted, file from today left alone");
        var js = SnapshotStore.LoadAll().First(s => s.Id == j.Snapshot.Id);
        File.WriteAllText(oldJunk, "app rebuilt its cache");
        SnapshotStore.Restore(js);
        Check(File.ReadAllText(oldJunk) == "app rebuilt its cache", "restore keeps a rebuilt cache file instead of overwriting it");
        var j0 = Cleaner.CleanJunk(new[] { rule with { MinAgeHours = 0 } }, 0, SnapshotKind.Junk, null, CancellationToken.None);
        Check(!File.Exists(newJunk) && j0.HeldInVault == 0, "keep 0 days deletes outright");

        Console.WriteLine("Auto Clean drive limits:");
        var thisDrive = Path.GetPathRoot(Path.GetFullPath(root))!;
        var limitDir = Directory.CreateDirectory(Path.Combine(root, "limit")).FullName;
        var limitFile = Path.Combine(limitDir, "old.tmp");
        File.WriteAllText(limitFile, new string('l', 50_000));
        File.SetLastWriteTimeUtc(limitFile, DateTime.UtcNow.AddDays(-5));
        var limitRule = new JunkRule("test-limit", "Test limit", "Test", "", new[] { limitDir });
        Check(JunkScanner.Evaluate(new[] { limitRule }, CancellationToken.None, new[] { @"Z:\" }).Count == 0,
              "Junk page shows nothing for a drive that wasn't scanned");
        Check(JunkScanner.Evaluate(new[] { limitRule }, CancellationToken.None, new[] { thisDrive }).Single().Files == 1,
              "Junk page counts junk on the scanned drive");
        var other = Cleaner.CleanJunk(new[] { limitRule }, 2, SnapshotKind.AutoClean, null, CancellationToken.None, new[] { @"Z:\" });
        Check(File.Exists(limitFile) && other.Done == 0, "junk on a drive that isn't ticked is left alone");
        var same = Cleaner.CleanJunk(new[] { limitRule }, 2, SnapshotKind.AutoClean, null, CancellationToken.None, new[] { thisDrive });
        Check(!File.Exists(limitFile) && same.Done == 1, "junk on a ticked drive is cleaned");
        var none = Cleaner.CleanJunk(new[] { limitRule }, 2, SnapshotKind.AutoClean, null, CancellationToken.None, Array.Empty<string>());
        Check(none.Done == 0, "no drives ticked cleans nothing");

        var sysDrive = Drives.Usable().First(d => string.Equals(d.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));
        var fresh = new Settings();
        Check(fresh.AutoCleanAllows(sysDrive), "internal drives are ticked by default");
        var usb = Drives.Usable().FirstOrDefault(d => d.DriveType == DriveType.Removable);
        if (usb != null) Check(!fresh.AutoCleanAllows(usb), $"USB drive {usb.Name} is not ticked by default");
        Check(Drives.VolumeId(sysDrive) == Drives.VolumeId(Path.Combine(sysDrive.Name, "Windows")), "drive ID is the same for any path on the drive");
        if (usb != null) Check(Drives.VolumeId(usb) != Drives.VolumeId(sysDrive), "each drive has its own ID");
        fresh.SetAutoCleanDrive(sysDrive, false);
        Check(!fresh.AutoCleanAllows(sysDrive) && !fresh.AutoCleanRoots().Contains(sysDrive.Name, StringComparer.OrdinalIgnoreCase),
              "unticking a drive removes it");
        fresh.SetAutoCleanDrive(sysDrive, true);
        Check(fresh.AutoCleanAllows(sysDrive) && fresh.AutoCleanDrives!.Count(x => x == Drives.VolumeId(sysDrive)) == 1,
              "ticking it again adds it once");
        if (usb != null)
        {
            fresh.SetAutoCleanDrive(usb, true);
            Check(fresh.AutoCleanAllows(usb), "a USB drive can be ticked");
        }
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(fresh))!;
        Check(roundTrip.AutoCleanAllows(sysDrive) == fresh.AutoCleanAllows(sysDrive), "drive choices survive saving");
        Check(!AutoClean.IsDue(new Settings { AutoCleanDrives = new() }), "Auto Clean never wakes with no drives ticked");

        Console.WriteLine("Rename migration (Cleanup Utility -> Reclaimer):");
        var legacy = Path.Combine(root, "local", "CleanupUtility");
        var renamed = Path.Combine(root, "local", "Reclaimer");
        var vaulted = Path.Combine(legacy, "vault", "snap1", "C", "Users", "x", "big.iso");
        Directory.CreateDirectory(Path.GetDirectoryName(vaulted)!);
        File.WriteAllText(vaulted, "vaulted");
        Check(AppPaths.MoveLegacy(legacy, renamed) == renamed && !Directory.Exists(legacy), "old data folder renamed");
        var mapped = AppPaths.Remap(vaulted, legacy, renamed)!;
        Check(File.Exists(mapped) && File.ReadAllText(mapped) == "vaulted", "old snapshot path points at the moved file");
        Check(AppPaths.Remap(@"D:\.cleanup-vault\snap1\D\a.txt", legacy, renamed) == @"D:\.cleanup-vault\snap1\D\a.txt",
              "other-drive vault paths unchanged");
        Check(AppPaths.Remap(legacy + "Other\\a.txt", legacy, renamed) == legacy + "Other\\a.txt", "similar folder names not remapped");
        Check(AppPaths.MoveLegacy(legacy, renamed) == renamed && Directory.Exists(renamed), "second start keeps the new folder");
        Directory.CreateDirectory(legacy);
        Check(AppPaths.MoveLegacy(legacy, renamed) == renamed && Directory.Exists(legacy), "both present: new folder used, old left alone");
        Check(Safety.WhyNot(AppPaths.LegacyDataDir, true, loc) != null || !Directory.Exists(AppPaths.LegacyDataDir),
              "old data folder protected");

        foreach (var s in SnapshotStore.LoadAll().Where(s => !s.Purged)) SnapshotStore.Purge(s, "self-test cleanup");
        if (!driveVaultBefore)
            Check(!Directory.Exists(driveVault), "no empty vault folder left at the drive root");
        SafeDelete.Tree(root);
        Check(!Directory.Exists(root), "test folder cleaned up");

        Console.WriteLine(_fails == 0 ? "ALL PASSED" : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    private static Dictionary<string, string> HashTree(string dir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateFiles(dir, "*", opts).ToDictionary(
            f => Path.GetRelativePath(dir, f),
            f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
    }

    private static void RunCmd(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
    }
}
