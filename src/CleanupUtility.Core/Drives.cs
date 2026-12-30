using System.Runtime.InteropServices;
using System.Text;

namespace CleanupUtility.Core;

/// <summary>
/// The drives the app works with: internal drives and plugged-in removable drives (USB
/// sticks, SD cards). Network drives are left out: they belong to other machines, can be
/// shared with other people, and are slow to scan.
/// </summary>
public static class Drives
{
    public static IEnumerable<DriveInfo> Usable()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            bool ready;
            try { ready = d.IsReady; } catch (IOException) { ready = false; }
            if (ready && d.DriveType is DriveType.Fixed or DriveType.Removable) yield return d;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string rootPath, StringBuilder? volumeName, int volumeNameSize,
        out uint serialNumber, out uint maxComponentLength, out uint flags, StringBuilder? fileSystemName, int fileSystemNameSize);

    /// <summary>
    /// Identifies a drive by its volume serial number (set when it was formatted), e.g. "1A2B-3C4D".
    /// Unlike the letter, it stays with the drive: a different USB stick that later shows up as
    /// D: gets a different ID. Falls back to the letter if Windows cannot read the serial.
    /// </summary>
    public static string VolumeId(DriveInfo d) => VolumeId(d.RootDirectory.FullName);

    public static string VolumeId(string root)
    {
        root = Path.GetPathRoot(Path.GetFullPath(root)) ?? root;
        if (GetVolumeInformationW(root, null, 0, out var serial, out _, out _, null, 0))
            return $"{serial >> 16:X4}-{serial & 0xFFFF:X4}";
        return root.TrimEnd('\\').ToUpperInvariant();
    }

    public static string Describe(DriveInfo d)
    {
        string kind = d.DriveType == DriveType.Removable ? "USB / removable" : "Internal";
        string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : d.VolumeLabel + ", ";
        try { return $"{d.Name.TrimEnd('\\')}  {label}{kind}, {Fmt.Size(d.TotalSize)}"; }
        catch (IOException) { return d.Name; }
    }
}
