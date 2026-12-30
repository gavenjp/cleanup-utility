using Microsoft.Win32;

namespace CleanupUtility.Core;

/// <summary>
/// Evidence of when a file was last used. Windows often stops updating "last accessed"
/// times, so this also reads the Recent Items shortcuts Explorer makes when you open a file.
/// </summary>
public sealed class UsageSignals
{
    private readonly Dictionary<string, DateTime> _recentByName;

    private UsageSignals(bool accessReliable, Dictionary<string, DateTime> recent)
    {
        AccessTimesReliable = accessReliable;
        _recentByName = recent;
    }

    /// <summary>True when NTFS is recording last-access times on this PC.</summary>
    public bool AccessTimesReliable { get; }
    public int RecentItemCount => _recentByName.Count;

    public static UsageSignals Load()
    {
        bool reliable = false;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            // Low bit set means updates are disabled (0x80000001 / 0x80000003 / 1).
            if (k?.GetValue("NtfsDisableLastAccessUpdate") is int v) reliable = (v & 1) == 0;
        }
        catch { /* unknown: treat as unreliable */ }

        var recent = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            foreach (var lnk in new DirectoryInfo(dir).EnumerateFiles("*.lnk"))
            {
                var name = Path.GetFileNameWithoutExtension(lnk.Name);
                var t = lnk.LastWriteTimeUtc;
                if (!recent.TryGetValue(name, out var old) || t > old) recent[name] = t;
            }
        }
        catch { /* no recent items */ }

        return new UsageSignals(reliable, recent);
    }

    /// <summary>The latest time there is evidence the file was created, changed or opened.</summary>
    public DateTime LastUsed(FileEntry f)
    {
        var t = f.CreatedUtc > f.WrittenUtc ? f.CreatedUtc : f.WrittenUtc;
        if (AccessTimesReliable && f.AccessedUtc > t) t = f.AccessedUtc;
        if (_recentByName.TryGetValue(f.Name, out var r) && r > t) t = r;
        return t;
    }

    public string UsedWord => AccessTimesReliable ? "opened" : "opened or changed";
}
