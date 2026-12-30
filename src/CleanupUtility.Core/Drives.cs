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

    public static string Describe(DriveInfo d)
    {
        string kind = d.DriveType == DriveType.Removable ? "USB / removable" : "Internal";
        string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : d.VolumeLabel + ", ";
        try { return $"{d.Name.TrimEnd('\\')}  {label}{kind}, {Fmt.Size(d.TotalSize)}"; }
        catch (IOException) { return d.Name; }
    }
}
