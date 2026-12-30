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

    /// <summary>
    /// For UI tests: leaves one live cleanup in the vault (throwaway files only) so the Snapshots
    /// drop-down has something to show and restore. Refuses to run against the real data folder.
    /// </summary>
    public static int Fixture(string scratch)
    {
        if (Environment.GetEnvironmentVariable("CLEANUP_UTILITY_DATA") is not { Length: > 0 })
        {
            Console.WriteLine("Set CLEANUP_UTILITY_DATA to a scratch folder first.");
            return 2;
        }
        var area = Path.Combine(Path.GetFullPath(scratch), "ui-fixture");
        if (Directory.Exists(area)) SafeDelete.Tree(area);
        Directory.CreateDirectory(area);
        var targets = new List<RemovalTarget>();
        for (int i = 1; i <= 3; i++)
        {
            var f = Path.Combine(area, $"old-installer-{i}.msi");
            File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(200_000 * i));
            targets.Add(new RemovalTarget(f, false, new FileInfo(f).Length, "fixture"));
        }
        var dir = Directory.CreateDirectory(Path.Combine(area, "old-build-output")).FullName;
        for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(dir, $"part{i}.obj"), new string('o', 50_000));
        targets.Add(new RemovalTarget(dir, true, 250_000, "fixture"));
        var r = Cleaner.Remove(targets, 14, SnapshotKind.Removal, "UI test: old installers and a build folder",
            new KnownLocations(), null, CancellationToken.None);
        Console.WriteLine($"fixture: {r.Done} items in the vault, snapshot {r.Snapshot.Id}, area {area}");
        return r.Done == 4 ? 0 : 1;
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

        Console.WriteLine("Restore one item at a time (Snapshots drop-down):");
        var bigHash = hashes[Path.GetRelativePath(area, big)];
        var three = Cleaner.Remove(new[]
        {
            new RemovalTarget(big, false, new FileInfo(big).Length, "test"),
            new RemovalTarget(ro, false, 50_000, "test"),
            new RemovalTarget(folder, true, 0, "test"),
        }, 14, SnapshotKind.Removal, "self-test single", loc, null, CancellationToken.None);
        var s3 = SnapshotStore.LoadAll().First(s => s.Id == three.Snapshot.Id);
        long heldBefore = s3.HeldInVault;
        var one = SnapshotStore.Restore(s3, new[] { s3.Items.First(i => i.OriginalPath == big) });
        Check(one.Restored == 1 && File.Exists(big) && !File.Exists(ro) && !Directory.Exists(folder),
            "restoring one file brings back only that file");
        Check(Sha(big) == bigHash, "that file is byte-identical");
        var s3b = SnapshotStore.LoadAll().First(s => s.Id == three.Snapshot.Id);
        Check(s3b.Items.Count(i => i.Restored) == 1 && s3b.CanRestore, "snapshot remembers which item came back; the rest stay restorable");
        Check(s3b.HeldInVault < heldBefore && s3b.HeldInVault > 0, $"in-vault size shrinks ({Fmt.Size(heldBefore)} -> {Fmt.Size(s3b.HeldInVault)})");
        var again1 = SnapshotStore.Restore(s3b, new[] { s3b.Items.First(i => i.OriginalPath == big) });
        Check(again1.Restored == 0 && File.Exists(big) && !File.Exists(FreeNameProbe(big)), "restoring the same item twice does nothing");
        var folderItem = s3b.Items.First(i => i.OriginalPath == folder);
        SnapshotStore.Restore(s3b, new[] { folderItem });
        Check(Directory.Exists(folder) && !File.Exists(ro), "restoring one folder brings back only that folder");
        SnapshotStore.Restore(s3b);
        var after3 = HashTree(area);
        Check(hashes.Count == after3.Count && hashes.All(kv => after3.TryGetValue(kv.Key, out var h) && h == kv.Value),
            "restoring the rest leaves every file identical");
        Check(SnapshotStore.LoadAll().First(s => s.Id == three.Snapshot.Id).Items.All(i => i.Restored), "all items marked restored");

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

        LeftoverChecks(root, loc);
        ToolsChecks(root, junctions, outside, sentinel);

        foreach (var s in SnapshotStore.LoadAll().Where(s => !s.Purged)) SnapshotStore.Purge(s, "self-test cleanup");
        if (!driveVaultBefore)
            Check(!Directory.Exists(driveVault), "no empty vault folder left at the drive root");
        SafeDelete.Tree(root);
        Check(!Directory.Exists(root), "test folder cleaned up");

        Console.WriteLine(_fails == 0 ? "ALL PASSED" : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    /// <summary>Sets every file and folder under <paramref name="dir"/> (and the folder itself) to <paramref name="days"/> ago.</summary>
    private static void MakeOld(string dir, int days)
    {
        var t = DateTime.UtcNow.AddDays(-days);
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            File.SetCreationTimeUtc(f, t);
            File.SetLastWriteTimeUtc(f, t);
        }
        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).Reverse().Append(dir))
        {
            Directory.SetCreationTimeUtc(d, t);
            Directory.SetLastWriteTimeUtc(d, t);
        }
    }

    private static void BigFile(string path, long bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        fs.SetLength(bytes);
    }

    /// <summary>Folders left by uninstalled programs: a fake AppData for the finder, and throwaway folders in the real one for Safety.</summary>
    private static void LeftoverChecks(string root, KnownLocations loc)
    {
        Console.WriteLine("Leftover folders from uninstalled programs:");
        var installed = InstalledNames.From(new[] { "Mozilla Firefox", "Microsoft Visual Studio Code", "OBS Studio", "Blender" });
        Check(installed.Matches("Mozilla") && installed.Matches("Code") && installed.Matches("obs-studio"),
              "names of installed programs match their folders");
        Check(installed.Matches("Blender Foundation"), "a folder named after an installed program plus more still matches");
        Check(installed.Matches("vlc"), "names of three letters or fewer always count as installed");
        Check(!installed.Matches("OldPhotoEditor"), "an unknown name doesn't match");

        var fake = Path.Combine(root, "fake-appdata");
        var roaming = Path.Combine(fake, "Roaming");
        var local = Path.Combine(fake, "Local");
        var roots = new[] { roaming, local };
        long big = 60L << 20;
        BigFile(Path.Combine(roaming, "OldPhotoEditor", "cache", "thumbs.bin"), big);
        BigFile(Path.Combine(local, "Mozilla", "profile.bin"), big);
        BigFile(Path.Combine(local, "RecentlyUsedThing", "cache.bin"), big);
        BigFile(Path.Combine(local, "PortableTool", "data.bin"), big);
        File.WriteAllText(Path.Combine(local, "PortableTool", "tool.exe"), "MZ");
        BigFile(Path.Combine(local, "TinyOldThing", "a.bin"), 1L << 20);
        BigFile(Path.Combine(local, "Microsoft", "old.bin"), big);
        BigFile(Path.Combine(roaming, "SomeVendor", "OldGame", "save.bin"), big);
        MakeOld(fake, 400);
        File.SetLastWriteTimeUtc(Path.Combine(local, "RecentlyUsedThing", "cache.bin"), DateTime.UtcNow.AddDays(-3));

        var now = DateTime.UtcNow;
        string? Why(string p) => LeftoverFolders.WhyKeep(p, installed, loc, now, roots);
        Check(Why(Path.Combine(roaming, "OldPhotoEditor")) == null, "an old folder no installed program uses looks left over");
        Check(Why(Path.Combine(local, "Mozilla")) != null, $"kept: folder of an installed program ({Why(Path.Combine(local, "Mozilla"))})");
        Check(Why(Path.Combine(local, "RecentlyUsedThing")) != null, $"kept: something in it changed this week ({Why(Path.Combine(local, "RecentlyUsedThing"))})");
        Check(Why(Path.Combine(local, "PortableTool")) != null, $"kept: it holds a program ({Why(Path.Combine(local, "PortableTool"))})");
        Check(Why(Path.Combine(local, "Microsoft")) != null, $"kept: Windows' own folder ({Why(Path.Combine(local, "Microsoft"))})");
        Check(Why(Path.Combine(roaming, "SomeVendor", "OldGame")) != null, "kept: only top-level AppData folders are considered");
        Check(Why(fake) != null && Why(roaming) != null, "kept: AppData and Roaming themselves");

        var scan = new DiskScanner().Scan(fake, 1L << 20, null, CancellationToken.None);
        var found = LeftoverFolders.Find(scan.Root, roots, installed, loc, now, CancellationToken.None);
        Check(found.Count == 2 && found.Any(r => r.Path.EndsWith(@"\OldPhotoEditor", StringComparison.OrdinalIgnoreCase))
              && found.Any(r => r.Path.EndsWith(@"\SomeVendor", StringComparison.OrdinalIgnoreCase)),
              $"finder lists OldPhotoEditor and SomeVendor, nothing else ({string.Join(", ", found.Select(r => Path.GetFileName(r.Path)))})");
        Check(found.All(r => r.Risk == Risk.Medium && r.Category == LeftoverFolders.Category && r.IsFolder),
              "always medium risk, so Auto Clean never takes them");
        Check(found.All(r => r.Score >= new RecommenderOptions().MinScore), "scores high enough to be listed");

        // Real AppData: only throwaway folders made here are ever allowed, and nothing is removed.
        var realLocal = Path.Combine(loc.AppData, "Local");
        Check(Safety.WhyNot(realLocal, true, loc) != null, "refuses AppData\\Local itself");
        Check(Safety.WhyNot(Path.Combine(loc.AppData, "Roaming"), true, loc) != null, "refuses AppData\\Roaming itself");
        if (Directory.Exists(Path.Combine(realLocal, "Microsoft")))
            Check(Safety.WhyNot(Path.Combine(realLocal, "Microsoft"), true, loc) != null, "refuses AppData\\Local\\Microsoft");
        var probe = Path.Combine(realLocal, "Zqxv Remnant Probe " + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(probe, "cache")).FullName, "old.dat"), "x");
            MakeOld(probe, 400);
            Check(Safety.WhyNot(probe, true, loc) == null, $"allows an old, unused AppData folder ({Safety.WhyNot(probe, true, loc)})");
            Check(Safety.WhyNot(Path.Combine(probe, "cache"), true, loc) != null, "still refuses a folder deeper inside it");
            Check(Safety.WhyNot(Path.Combine(probe, "cache", "old.dat"), false, loc) != null, "still refuses a single file in AppData");

            bool vaultOnThisDrive = string.Equals(Path.GetPathRoot(AppPaths.DataDir), Path.GetPathRoot(probe), StringComparison.OrdinalIgnoreCase);
            if (vaultOnThisDrive)
            {
                var moved = Cleaner.Remove(new[] { new RemovalTarget(probe, true, 1, "test") }, 14, SnapshotKind.Removal,
                    "self-test leftover", loc, null, CancellationToken.None);
                Check(moved.Done == 1 && !Directory.Exists(probe), $"moves it to the vault ({string.Join(" | ", moved.Problems)})");
                var back = SnapshotStore.Restore(SnapshotStore.LoadAll().First(s => s.Id == moved.Snapshot.Id));
                Check(back.Restored == 1 && File.ReadAllText(Path.Combine(probe, "cache", "old.dat")) == "x", "undo puts it back intact");
                MakeOld(probe, 400);
            }
            else Console.WriteLine("  SKIP  vault round trip for AppData (the test data folder is on another drive)");

            File.WriteAllText(Path.Combine(probe, "app.exe"), "MZ");
            MakeOld(probe, 400);
            Check(Safety.WhyNot(probe, true, loc) != null, "refuses it once it holds a program file");
            File.Delete(Path.Combine(probe, "app.exe"));
            File.WriteAllText(Path.Combine(probe, "cache", "new.dat"), "y");
            Check(Safety.WhyNot(probe, true, loc) != null, "refuses it once something in it changes");
        }
        finally
        {
            if (Directory.Exists(probe)) SafeDelete.Tree(probe);
        }
        Check(!Directory.Exists(probe), "throwaway AppData folder cleaned up");

        Console.WriteLine("Web browsers are never touched:");
        var browserMarks = new[] { @"\Google\", @"\Microsoft\Edge", "Mozilla", "Firefox", "Chrome", "Chromium", "BraveSoftware",
                                   "Opera", "Vivaldi", "Yandex", "GoogleUpdater" };
        var touching = JunkCatalog.Rules.Where(r => r.Category == "Browsers"
            || r.Patterns.Any(p => browserMarks.Any(m => p.Contains(m, StringComparison.OrdinalIgnoreCase)))).Select(r => r.Id).ToList();
        Check(touching.Count == 0, $"no junk rule points into a browser ({string.Join(", ", touching)})");
        var resolved = JunkScanner.Resolve(JunkCatalog.Rules).SelectMany(r => r.Roots)
            .Where(p => browserMarks.Any(m => p.Contains(m, StringComparison.OrdinalIgnoreCase))).ToList();
        Check(resolved.Count == 0, $"no junk folder on this PC is a browser folder ({string.Join(", ", resolved.Take(3))})");
        var nothingInstalled = InstalledNames.From(Array.Empty<string>());
        foreach (var b in new[] { "Google", "Mozilla", "BraveSoftware", "Opera Software", "Vivaldi", "Chromium" })
        {
            var dir = Path.Combine(local, b);
            BigFile(Path.Combine(dir, "User Data", "Default", "Bookmarks"), big);
            MakeOld(dir, 400);
            Check(LeftoverFolders.WhyKeep(dir, nothingInstalled, loc, now, roots) != null,
                  $"kept: {b}, even with no browser installed");
        }

        var real = InstalledNames.Current();
        Console.WriteLine($"        {real.Count:N0} installed names found on this PC");
        Check(real.Count > 20, "reads what is installed on this PC");
    }

    /// <summary>Tools page: transfer round trip, image writing against plain memory, ISO detection, drive refusals. No drive is erased.</summary>
    private static void ToolsChecks(string root, bool junctions, string outside, string sentinel)
    {
        Console.WriteLine("Move to a new PC (copy, then load):");
        var src = Directory.CreateDirectory(Path.Combine(root, "old-pc", "Docs")).FullName;
        Directory.CreateDirectory(Path.Combine(src, "Taxes", "2025"));
        var files = new Dictionary<string, byte[]>
        {
            ["report.docx"] = RandomNumberGenerator.GetBytes(300_000),
            [Path.Combine("Taxes", "2025", "return.pdf")] = RandomNumberGenerator.GetBytes(1_500_000),
            [Path.Combine("Taxes", "notes.txt")] = System.Text.Encoding.UTF8.GetBytes("keep these"),
            ["same.txt"] = System.Text.Encoding.UTF8.GetBytes("same on both PCs"),
            ["clash.txt"] = System.Text.Encoding.UTF8.GetBytes("old PC version"),
            ["empty.bin"] = Array.Empty<byte>(),
        };
        foreach (var (rel, data) in files) File.WriteAllBytes(Path.Combine(src, rel), data);
        var oldWrite = new DateTime(2019, 5, 4, 3, 2, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(src, "report.docx"), oldWrite);
        File.WriteAllText(Path.Combine(src, "desktop.ini"), "[.ShellClassInfo]");
        if (junctions) RunCmd($"mklink /J \"{Path.Combine(src, "link-outside")}\" \"{outside}\"");

        var dest = Directory.CreateDirectory(Path.Combine(root, "usb")).FullName;
        var folder = Transfer.Custom(src, Array.Empty<SourceFolder>());
        Check(Transfer.WhyNotDestination(Path.Combine(src, "Taxes"), new[] { folder }) != null, "refuses to copy a folder into itself");
        Check(Transfer.WhyNotDestination(@"\\server\share", new[] { folder }) != null, "refuses network folders");
        Check(Transfer.WhyNotDestination(dest, new[] { folder }) == null, "accepts a separate folder");
        var m0 = Transfer.Measure(src, CancellationToken.None);
        Check(m0.Files == files.Count, $"measures {files.Count} files, skipping desktop.ini and junctions ({m0.Files})");

        var progress = new TransferProgress();
        var ex = Transfer.Export(new[] { folder }, dest, progress, CancellationToken.None);
        Check(ex.Copied == files.Count && ex.Problems.Count == 0 && !ex.Cancelled, $"copied every file ({ex.Copied}; {string.Join(" | ", ex.Problems)})");
        Check(progress.BytesDone == files.Values.Sum(v => (long)v.Length), "progress adds up to the total");
        var manifest = Transfer.ReadManifest(ex.Folder);
        Check(manifest is { Complete: true } && manifest.Files.Count == files.Count, "transfer.json written and complete");
        Check(File.Exists(Path.Combine(ex.Folder, Transfer.ProgramsFileName)), "programs checklist written");
        Check(manifest!.Programs.Count > 0, $"installed programs listed ({manifest.Programs.Count})");
        var copyRoot = Path.Combine(ex.Folder, folder.Name);
        Check(files.All(kv => File.Exists(Path.Combine(copyRoot, kv.Key)) && File.ReadAllBytes(Path.Combine(copyRoot, kv.Key)).AsSpan().SequenceEqual(kv.Value)),
            "every copied byte matches");
        Check(manifest.Files.All(f => f.H == Sha(Path.Combine(copyRoot, f.P))), "every checksum in transfer.json matches the copy");
        Check(Math.Abs((File.GetLastWriteTimeUtc(Path.Combine(copyRoot, "report.docx")) - oldWrite).TotalSeconds) < 3, "modified date kept on the copy");
        Check(!File.Exists(Path.Combine(copyRoot, "desktop.ini")) && !Directory.Exists(Path.Combine(copyRoot, "link-outside")),
            "desktop.ini and folder shortcuts not carried");

        Console.WriteLine("        load onto the new PC:");
        var target = Directory.CreateDirectory(Path.Combine(root, "new-pc", "Documents")).FullName;
        File.WriteAllBytes(Path.Combine(target, "same.txt"), files["same.txt"]);
        File.WriteAllText(Path.Combine(target, "clash.txt"), "new PC version");
        var im = Transfer.Import(ex.Folder, manifest, _ => target, new TransferProgress(), CancellationToken.None);
        Check(im.Copied == files.Count - 1 && im.AlreadyThere == 1 && im.KeptBoth == 1 && im.Problems.Count == 0,
            $"loaded {im.Copied}, already there {im.AlreadyThere}, kept both {im.KeptBoth} ({string.Join(" | ", im.Problems)})");
        Check(File.ReadAllText(Path.Combine(target, "clash.txt")) == "new PC version", "a different file with the same name is never overwritten");
        var kept = Path.Combine(target, $"clash (from {manifest.Computer}).txt");
        Check(File.Exists(kept) && File.ReadAllText(kept) == "old PC version", "the old PC's version is kept beside it");
        Check(files.Where(kv => kv.Key != "clash.txt").All(kv => File.ReadAllBytes(Path.Combine(target, kv.Key)).AsSpan().SequenceEqual(kv.Value)),
            "every loaded byte matches the original");
        Check(Math.Abs((File.GetLastWriteTimeUtc(Path.Combine(target, "report.docx")) - oldWrite).TotalSeconds) < 3, "modified date kept on the new PC");
        var im2 = Transfer.Import(ex.Folder, manifest, _ => target, new TransferProgress(), CancellationToken.None);
        Check(im2.Copied == 0 && im2.AlreadyThere == files.Count, "loading twice copies nothing new");
        Check(Transfer.DefaultTarget(new TransferFolder { Key = "Custom", Name = "Docs" }, manifest).Contains($"From {manifest.Computer}"),
            "added folders land in \"From <old PC>\"");
        Check(Transfer.DefaultTarget(new TransferFolder { Key = "Documents", Name = "Documents" }, manifest) ==
              Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documents lands in this PC's Documents");

        // Damage one file in the copy: it must be refused, not loaded.
        var damaged = Path.Combine(copyRoot, "Taxes", "2025", "return.pdf");
        var bytes = File.ReadAllBytes(damaged);
        bytes[1000] ^= 0xFF;
        File.WriteAllBytes(damaged, bytes);
        var target2 = Directory.CreateDirectory(Path.Combine(root, "new-pc2")).FullName;
        var im3 = Transfer.Import(ex.Folder, manifest, _ => target2, new TransferProgress(), CancellationToken.None);
        Check(im3.Problems.Count == 1 && im3.Problems[0].Contains("damaged") && !File.Exists(Path.Combine(target2, "Taxes", "2025", "return.pdf")),
            "a file damaged on the transfer drive is caught and not loaded");

        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            int before = Directory.GetDirectories(dest).Length;
            var cut = Transfer.Export(new[] { folder }, dest, new TransferProgress(), stop.Token);
            Check(cut.Cancelled && cut.Folder == "" && Directory.GetDirectories(dest).Length == before, "stopping before the copy starts leaves nothing behind");
        }
        Check(File.Exists(sentinel), "junction target untouched by the transfer");

        Console.WriteLine("Write an ISO (into memory, not a drive):");
        var img = Path.Combine(root, "test.img");
        var imgBytes = RandomNumberGenerator.GetBytes((9 << 20) + 123); // not a whole number of sectors
        File.WriteAllBytes(img, imgBytes);
        var disk = new byte[10 << 20];
        var order = new List<long>();
        int ReadMem(long off, Span<byte> buf) { int n = (int)Math.Min(buf.Length, disk.Length - off); disk.AsSpan((int)off, n).CopyTo(buf); return n; }
        var err = ImageWriter.Write(img, (off, data) => { order.Add(off); data.CopyTo(disk.AsSpan((int)off)); }, ReadMem,
            512, null, () => false, verify: true);
        Check(err == null, $"writes and checks the image ({err})");
        Check(disk.AsSpan(0, imgBytes.Length).SequenceEqual(imgBytes), "every byte matches");
        long padded = (imgBytes.Length + 511) / 512 * 512;
        Check(disk.AsSpan(imgBytes.Length, (int)(padded - imgBytes.Length)).ToArray().All(b => b == 0), "last sector padded with zeros");
        Check(order.Count > 1 && order[^1] == 0 && order.Take(order.Count - 1).All(o => o != 0), "partition table piece written last");
        var bad = ImageWriter.Write(img, (off, data) => data.CopyTo(disk.AsSpan((int)off)),
            (off, buf) => { int n = ReadMem(off, buf); if (off == 0) buf[5] ^= 1; return n; }, 512, null, () => false, verify: true);
        Check(bad != null, "a bad read-back is reported");
        var shortRead = ImageWriter.Write(img, (off, data) => { }, (off, buf) => 0, 512, null, () => false, verify: true);
        Check(shortRead != null, "a drive smaller than it claims is reported");
        bool threw = false;
        try { ImageWriter.Write(img, (off, data) => { }, (off, buf) => buf.Length, 512, null, () => true, verify: true); }
        catch (OperationCanceledException) { threw = true; }
        Check(threw, "Stop works");

        Console.WriteLine("ISO detection:");
        byte[] Iso(bool mbr, string name)
        {
            var b = new byte[34 * 2048];
            b[0x8000] = 1;
            System.Text.Encoding.ASCII.GetBytes("CD001").CopyTo(b, 0x8001);
            System.Text.Encoding.ASCII.GetBytes(name.PadRight(32)).CopyTo(b, 0x8000 + 40);
            if (mbr) { b[510] = 0x55; b[511] = 0xAA; b[446 + 4] = 0x17; }
            return b;
        }
        var hybrid = Path.Combine(root, "linux.iso");
        File.WriteAllBytes(hybrid, Iso(true, "TEST_LINUX"));
        var hi = IsoInfo.Inspect(hybrid);
        Check(hi.IsIso && hi.IsHybrid && hi.Method == DriveJobKind.WriteIsoImage && hi.VolumeName == "TEST_LINUX", "Linux-style ISO written as is");
        var winIso = Path.Combine(root, "windows.iso");
        File.WriteAllBytes(winIso, Iso(false, "CCCOMA_X64FRE"));
        var wi = IsoInfo.Inspect(winIso);
        Check(wi.IsIso && !wi.IsHybrid && wi.Method == DriveJobKind.WriteIsoFiles, "Windows-style ISO gets its files copied");
        var notIso = Path.Combine(root, "photo.iso");
        File.WriteAllBytes(notIso, RandomNumberGenerator.GetBytes(80_000));
        Check(!IsoInfo.Inspect(notIso).IsIso, "a file that isn't an ISO is spotted");

        Console.WriteLine("Format choices:");
        Check(!DriveJobs.FileSystemsFor(64L << 30).Contains("FAT32") && DriveJobs.FileSystemsFor(16L << 30).Contains("FAT32"),
            "FAT32 offered only up to 32 GB");
        var lbl = DriveJobs.CleanLabel("my stick: 2026/backup", "FAT32");
        Check(lbl.Length <= 11 && lbl == lbl.ToUpperInvariant() && !lbl.Contains(':') && !lbl.Contains('/'), $"FAT32 name cleaned ({lbl})");
        Check(DriveJobs.CleanLabel(new string('n', 40), "NTFS").Length == 32, "NTFS name capped at 32");

        Console.WriteLine("Drive safety (read-only, nothing is erased):");
        var list = RemovableDisks.List();
        Console.WriteLine($"        {list.Count} plug-in drives: " + string.Join("; ", list.Select(c => $"{c.Describe()} {(c.Allowed ? "allowed" : "refused: " + c.WhyNot)}")));
        int systemDisk = RemovableDisks.DiskOf(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        int appDisk = RemovableDisks.DiskOf(Environment.ProcessPath);
        Check(systemDisk >= 0 && list.All(c => c.DiskNumber != systemDisk || !c.Allowed), "the Windows disk is never offered");
        Check(list.All(c => c.DiskNumber != appDisk || !c.Allowed), "the disk Reclaimer runs from is never offered");
        Check(list.All(c => c.DiskNumber != RemovableDisks.DiskOf(AppPaths.DataDir) || !c.Allowed), "the disk with Reclaimer's data is never offered");
        Check(RemovableDisks.Recheck(Path.GetPathRoot(Environment.SystemDirectory)!, systemDisk, 0) != null, "re-check refuses the Windows drive");
        Check(RemovableDisks.Recheck(Path.GetPathRoot(Environment.ProcessPath!)!, appDisk, 0) != null, "re-check refuses the drive Reclaimer runs from");
        Check(RemovableDisks.Recheck(@"Q:\", 42, 1) != null, "re-check refuses a drive that isn't there");
        Check(DriveJobs.WhyNotIso(winIso, RemovableDisks.DiskOf(winIso)) != null, "refuses an ISO stored on the drive being erased");
        Check(DriveJobs.WhyNotIso(Path.Combine(root, "missing.iso"), 99) != null, "refuses a missing ISO");
    }

    private static string Sha(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    /// <summary>The name a restore would pick if the original spot were taken.</summary>
    private static string FreeNameProbe(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + " (restored)" + Path.GetExtension(path));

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
