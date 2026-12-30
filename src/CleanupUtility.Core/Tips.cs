namespace CleanupUtility.Core;

public sealed record Tip(string Title, string Detail, long Bytes);

/// <summary>Big space users that Windows itself should remove, so the app only points at them.</summary>
public static class Tips
{
    public static List<Tip> Find(ScanResult? scan)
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

        var old = scan?.Root.Children.FirstOrDefault(c => c.Name.Equals("Windows.old", StringComparison.OrdinalIgnoreCase));
        if (old != null && old.Size > 0)
            tips.Add(new Tip("Previous Windows install (Windows.old)",
                "Remove it in Settings > System > Storage > Temporary files > Previous Windows installation(s).", old.Size));

        return tips;
    }

    private static long SizeOf(string path)
    {
        try { var fi = new FileInfo(path); return fi.Exists ? fi.Length : 0; }
        catch { return 0; }
    }
}
