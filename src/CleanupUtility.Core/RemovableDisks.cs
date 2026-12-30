using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CleanupUtility.Core;

/// <summary>A drive the Tools page may offer to erase (format or write an ISO to), and why not if it can't.</summary>
public sealed class EraseCandidate
{
    public string Root { get; init; } = "";            // "E:\"
    public string Letter => Root.TrimEnd('\\');         // "E:"
    public string Label { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public long VolumeSize { get; init; }
    public long UsedBytes { get; init; }
    public int DiskNumber { get; init; } = -1;
    public long DiskSize { get; init; }
    public int SectorSize { get; init; } = 512;
    public string Bus { get; init; } = "";              // "USB", "SD card", ...
    public string Model { get; init; } = "";            // vendor + product from the device
    public string VolumeId { get; init; } = "";
    /// <summary>Other drive letters on the same physical disk: writing an ISO erases them too.</summary>
    public List<string> SiblingLetters { get; init; } = new();
    /// <summary>Null when it may be erased; otherwise the reason it can't.</summary>
    public string? WhyNot { get; init; }

    public bool Allowed => WhyNot == null;

    public string Describe()
    {
        var name = string.IsNullOrWhiteSpace(Label) ? "" : Label + ", ";
        var model = string.IsNullOrWhiteSpace(Model) ? Bus : $"{Model} ({Bus})";
        return $"{Letter}  {name}{Fmt.Size(DiskSize > 0 ? DiskSize : VolumeSize)} {model}";
    }
}

/// <summary>
/// Finds USB sticks, SD cards and external drives, and decides which may be erased. Internal
/// drives, the drive Windows runs from and the drive Reclaimer itself runs from are never offered.
/// Read-only: asks the device what it is; needs no administrator rights.
/// </summary>
public static class RemovableDisks
{
    private const uint IoctlStorageQueryProperty = 0x2D1400;
    private const uint IoctlStorageGetDeviceNumber = 0x2D1080;
    private const uint IoctlDiskGetDriveGeometryEx = 0x700A0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

    /// <summary>Bus types from STORAGE_BUS_TYPE that are plug-in media.</summary>
    private static string? PlugInBus(int bus) => bus switch
    {
        7 => "USB",
        12 => "SD card",
        13 => "memory card",
        15 => "virtual disk", // a mounted VHD: handy and safe for trying the tools out
        _ => null,
    };

    private static string BusName(int bus) => PlugInBus(bus) ?? bus switch
    {
        17 => "NVMe", 11 => "SATA", 3 => "ATA", 1 => "SCSI", 10 => "SAS", 8 => "RAID", _ => "internal",
    };

    public sealed record DeviceInfo(int DiskNumber, int BusType, string Model, long DiskSize, int SectorSize);

    /// <summary>What the device behind a drive letter is. Null if Windows won't say.</summary>
    public static DeviceInfo? Query(string root)
    {
        var letter = root.TrimEnd('\\');
        using var vol = CreateFileW($@"\\.\{letter}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (vol.IsInvalid) return null;

        var num = new byte[12];
        if (!DeviceIoControl(vol, IoctlStorageGetDeviceNumber, null, 0, num, num.Length, out _, IntPtr.Zero)) return null;
        int disk = BitConverter.ToInt32(num, 4);

        int bus = 0; string model = "";
        var query = new byte[12]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, PropertyStandardQuery
        var desc = new byte[1024];
        if (DeviceIoControl(vol, IoctlStorageQueryProperty, query, query.Length, desc, desc.Length, out int got, IntPtr.Zero) && got >= 32)
        {
            bus = BitConverter.ToInt32(desc, 28);
            string Str(int at)
            {
                int off = BitConverter.ToInt32(desc, at);
                if (off <= 0 || off >= got) return "";
                int end = off;
                while (end < got && desc[end] != 0) end++;
                return System.Text.Encoding.ASCII.GetString(desc, off, end - off).Trim();
            }
            model = $"{Str(12)} {Str(16)}".Trim();
        }

        long size = 0; int sector = 512;
        using (var dev = CreateFileW($@"\\.\PhysicalDrive{disk}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            var geo = new byte[256];
            if (!dev.IsInvalid && DeviceIoControl(dev, IoctlDiskGetDriveGeometryEx, null, 0, geo, geo.Length, out _, IntPtr.Zero))
            {
                sector = BitConverter.ToInt32(geo, 20);
                size = BitConverter.ToInt64(geo, 24);
            }
        }
        return new DeviceInfo(disk, bus, model, size, sector <= 0 ? 512 : sector);
    }

    /// <summary>The physical disk a path lives on, or -1.</summary>
    public static int DiskOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return -1;
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return root == null || root.StartsWith(@"\\") ? -1 : Query(root)?.DiskNumber ?? -1;
    }

    /// <summary>Every plug-in drive with a letter, each marked allowed or not (with the reason).</summary>
    public static List<EraseCandidate> List()
    {
        int systemDisk = DiskOf(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        int appDisk = DiskOf(Environment.ProcessPath);
        int dataDisk = DiskOf(AppPaths.DataDir);

        var seen = new List<(DriveInfo d, DeviceInfo? info)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            seen.Add((d, Query(d.RootDirectory.FullName)));
        }

        var list = new List<EraseCandidate>();
        foreach (var (d, info) in seen)
        {
            string? plug = info == null ? (d.DriveType == DriveType.Removable ? "removable" : null) : PlugInBus(info.BusType);
            bool removable = d.DriveType == DriveType.Removable || plug != null;
            if (!removable) continue; // internal drives are not listed at all

            bool ready;
            try { ready = d.IsReady; } catch (IOException) { ready = false; }
            string label = "", fs = "";
            long size = 0, used = 0;
            if (ready)
            {
                try { label = d.VolumeLabel; fs = d.DriveFormat; size = d.TotalSize; used = size - d.TotalFreeSpace; }
                catch (IOException) { ready = false; }
            }

            string? why = null;
            if (info == null) why = "Windows won't say what this device is";
            else if (info.DiskNumber == systemDisk) why = "Windows runs from this drive";
            else if (info.DiskNumber == appDisk) why = "Reclaimer is running from this drive (copy Reclaimer.exe to another drive to use it here)";
            else if (info.DiskNumber == dataDisk) why = "Reclaimer keeps its settings and undo vault on this drive";

            list.Add(new EraseCandidate
            {
                Root = d.RootDirectory.FullName,
                Label = label, FileSystem = fs, VolumeSize = size, UsedBytes = used,
                DiskNumber = info?.DiskNumber ?? -1, DiskSize = info?.DiskSize ?? 0, SectorSize = info?.SectorSize ?? 512,
                Bus = info == null ? "removable" : BusName(info.BusType), Model = info?.Model ?? "",
                VolumeId = ready ? Drives.VolumeId(d) : "",
                SiblingLetters = seen.Where(s => s.info != null && info != null && s.info.DiskNumber == info.DiskNumber && s.d.Name != d.Name)
                                     .Select(s => s.d.Name.TrimEnd('\\')).ToList(),
                WhyNot = why,
            });
        }
        return list.OrderBy(c => c.Root).ToList();
    }

    /// <summary>Re-checks a drive right before erasing it: same disk, same size, still allowed.</summary>
    public static string? Recheck(string root, int diskNumber, long diskSize)
    {
        var now = List().FirstOrDefault(c => string.Equals(c.Root, root, StringComparison.OrdinalIgnoreCase));
        if (now == null) return $"{root.TrimEnd('\\')} is no longer plugged in, or is not a removable drive";
        if (now.DiskNumber != diskNumber || now.DiskSize != diskSize) return $"{root.TrimEnd('\\')} is now a different drive than the one you picked";
        return now.WhyNot;
    }
}
