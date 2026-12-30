namespace CleanupUtility.Core;

public sealed record Tip(string Title, string Detail, long Bytes);

/// <summary>Big space users that Windows itself should handle, so the app only points at them.</summary>
public static class Tips
{
    public static List<Tip> Find(ScanResult? scan, KnownLocations? loc = null)
    {
        var tips = new List<Tip>();
        var sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        var hiber = SizeOf(Path.Combine(sysDrive, "hiberfil.sys"));
        if (hiber > 1L << 30)
            tips.Add(new Tip("Hibernation file",
                "If you never hibernate, run 'powercfg /h off' as administrator (Fast Startup also turns off).", hiber));

        var page = SizeOf(Path.Combine(sysDrive, "pagefile.sys"));
        if (page > 8L << 30)
            tips.Add(new Tip("Page file (virtual memory)",
                "Windows sizes this itself. You can cap it in System > About > Advanced system settings > Performance > Advanced > Virtual memory, but a small page file can make apps crash when memory runs out.", page));

        var sysNode = scan == null ? null : FindDrive(scan.Root, sysDrive);
        var old = sysNode?.Children.FirstOrDefault(c => c.Name.Equals("Windows.old", StringComparison.OrdinalIgnoreCase));
        if (old != null && old.Size > 0)
            tips.Add(new Tip("Previous Windows install (Windows.old)",
                "Remove it in Settings > System > Storage > Temporary files > Previous Windows installation(s).", old.Size));

        loc ??= new KnownLocations();
        foreach (var root in loc.InstallMediaRoots)
        {
            var node = scan == null ? null : FindDrive(scan.Root, root);
            long size = node?.Children
                .Where(c => loc.InstallMediaFolders.Contains(c.FullPath, StringComparer.OrdinalIgnoreCase))
                .Sum(c => c.Size) ?? 0;
            tips.Add(new Tip($"{root.TrimEnd('\\')} is a Windows installation USB",
                "Its installer files (sources, boot, efi) are protected so the drive keeps working for installing or repairing Windows. " +
                "If you no longer need it as an installer, copy everything else off it first, then delete those folders yourself in File Explorer.", size));
        }

        return tips;
    }

    /// <summary>The scan node for a drive root, whether the scan was of that drive or of "This PC".</summary>
    private static DirNode? FindDrive(DirNode root, string driveRoot)
    {
        if (root.FullPath.Equals(driveRoot, StringComparison.OrdinalIgnoreCase)) return root;
        return root.IsVirtual
            ? root.Children.FirstOrDefault(c => c.FullPath.Equals(driveRoot, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private static long SizeOf(string path)
    {
        try { var fi = new FileInfo(path); return fi.Exists ? fi.Length : 0; }
        catch { return 0; }
    }
}
