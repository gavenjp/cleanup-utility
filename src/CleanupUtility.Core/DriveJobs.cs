using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CleanupUtility.Core;

public enum DriveJobKind { Format, WriteIsoImage, WriteIsoFiles }

/// <summary>
/// One erase job for the Tools page. The app writes it to a file and starts an elevated copy of
/// itself to carry it out (formatting and raw disk writes need administrator rights). The elevated
/// side checks the drive again before touching it; it never trusts the job blindly.
/// </summary>
public sealed class DriveJob
{
    public DriveJobKind Kind { get; set; }
    public string Root { get; set; } = "";       // "E:\"
    public int DiskNumber { get; set; }
    public long DiskSize { get; set; }
    public string FileSystem { get; set; } = "exFAT";
    public string Label { get; set; } = "";
    public string? IsoPath { get; set; }
}

public sealed class DriveJobStatus
{
    public double Percent { get; set; }
    public string Message { get; set; } = "";
    public bool Done { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public List<string> Log { get; set; } = new();
}

/// <summary>What an ISO file is, from its first sectors (nothing is mounted).</summary>
public sealed class IsoInfo
{
    public long Size { get; init; }
    public string VolumeName { get; init; } = "";
    /// <summary>Carries its own partition table (most Linux ISOs): written to the stick byte for byte.</summary>
    public bool IsHybrid { get; init; }
    public bool IsIso { get; init; }
    public bool HasUdf { get; init; }

    public DriveJobKind Method => IsHybrid ? DriveJobKind.WriteIsoImage : DriveJobKind.WriteIsoFiles;

    public string Explain() =>
        !IsIso ? "This file doesn't look like an ISO disc image."
        : IsHybrid ? $"{Name}: a bootable image (Linux and most other systems). It is written to the stick exactly as is."
        : $"{Name}: a Windows-style installer. Its files are copied to a FAT32 stick that starts on both new (UEFI) and older PCs; files too big for FAT32 are split.";

    private string Name => string.IsNullOrWhiteSpace(VolumeName) ? "ISO" : VolumeName;

    public static IsoInfo Inspect(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[34 * 2048];
        int n = f.Read(head, 0, head.Length);
        bool mbr = n >= 512 && head[510] == 0x55 && head[511] == 0xAA &&
                   Enumerable.Range(0, 4).Any(i => head[446 + 16 * i + 4] != 0);
        bool iso = n >= 0x8000 + 6 && head[0x8000] == 1 && Encoding.ASCII.GetString(head, 0x8001, 5) == "CD001";
        string name = iso ? Encoding.ASCII.GetString(head, 0x8000 + 40, 32).Trim() : "";
        bool udf = false;
        for (int s = 16; s < 34 && (s + 1) * 2048 <= n; s++)
        {
            var id = Encoding.ASCII.GetString(head, s * 2048 + 1, 5);
            if (id is "NSR02" or "NSR03") udf = true;
        }
        return new IsoInfo { Size = f.Length, VolumeName = name, IsHybrid = mbr && iso, IsIso = iso || udf, HasUdf = udf };
    }
}

public static class DriveJobs
{
    public const long Fat32Limit = 32L * 1024 * 1024 * 1024;
    private const long FatMaxFile = 4L * 1024 * 1024 * 1024 - 1;

    /// <summary>File systems offered for a volume of this size: FAT32 only up to 32 GB (Windows can't make bigger ones).</summary>
    public static IReadOnlyList<string> FileSystemsFor(long size) =>
        size > Fat32Limit ? new[] { "exFAT", "NTFS" } : new[] { "exFAT", "FAT32", "NTFS" };

    /// <summary>A volume name Windows accepts for this file system.</summary>
    public static string CleanLabel(string label, string fs)
    {
        var bad = "*?/\\|.,;:+=[]<>\"'";
        var s = new string(label.Where(c => !bad.Contains(c) && !char.IsControl(c)).ToArray()).Trim();
        int max = fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ? 32 : fs.Equals("exFAT", StringComparison.OrdinalIgnoreCase) ? 15 : 11;
        if (s.Length > max) s = s[..max].Trim();
        return fs.Equals("FAT32", StringComparison.OrdinalIgnoreCase) ? s.ToUpperInvariant() : s;
    }

    /// <summary>Null if this ISO can be written to that disk; otherwise why not (e.g. it lives on the disk being erased).</summary>
    public static string? WhyNotIso(string? iso, int targetDisk)
    {
        if (string.IsNullOrEmpty(iso) || !File.Exists(iso)) return "the ISO file can't be found";
        if (iso.StartsWith(@"\\")) return "the ISO is on a network folder (Reclaimer stays offline); copy it to this PC first";
        if (RemovableDisks.DiskOf(iso) == targetDisk) return "the ISO is on the drive that would be erased; copy it to this PC first";
        return null;
    }

    // ---- Elevated side ---------------------------------------------------------------------

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, WriteIndented = true };

    public static string StatusPath(string jobPath) => jobPath + ".status";
    public static string CancelPath(string jobPath) => jobPath + ".cancel";

    public static void Save(string path, object value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public static T? Load<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);

    /// <summary>Runs a job file. Called in the elevated copy of the app; reports through the status file.</summary>
    public static int Run(string jobPath)
    {
        var status = new DriveJobStatus { Message = "Starting" };
        void Report(double pct, string msg) { status.Percent = pct; status.Message = msg; TrySave(); }
        void Log(string line) { status.Log.Add(line); TrySave(); }
        void TrySave() { try { Save(StatusPath(jobPath), status); } catch (IOException) { } }
        bool Cancelled() => File.Exists(CancelPath(jobPath));

        try
        {
            var job = Load<DriveJob>(jobPath) ?? throw new InvalidDataException("empty job");
            var why = RemovableDisks.Recheck(job.Root, job.DiskNumber, job.DiskSize);
            if (why != null) throw new InvalidOperationException($"Nothing was changed: {why}.");
            if (job.Kind != DriveJobKind.Format && WhyNotIso(job.IsoPath, job.DiskNumber) is { } isoWhy)
                throw new InvalidOperationException($"Nothing was changed: {isoWhy}.");
            Report(0, "Checked the drive");

            switch (job.Kind)
            {
                case DriveJobKind.Format: Format(job, Report, Log); break;
                case DriveJobKind.WriteIsoImage: WriteImage(job, Report, Log, Cancelled); break;
                case DriveJobKind.WriteIsoFiles: WriteFiles(job, Report, Log, Cancelled); break;
            }
            status.Ok = true;
            status.Percent = 100;
        }
        catch (Exception ex)
        {
            status.Ok = false;
            status.Error = ex is OperationCanceledException ? "Stopped. The drive is likely unusable until it is formatted again." : ex.Message;
            Log("Error: " + ex.Message);
        }
        status.Done = true;
        TrySave();
        return status.Ok ? 0 : 1;
    }

    private static void Format(DriveJob job, Action<double, string> report, Action<string> log)
    {
        var fs = job.FileSystem.ToUpperInvariant() switch { "FAT32" => "fat32", "NTFS" => "ntfs", _ => "exfat" };
        long size;
        try { size = new DriveInfo(job.Root).TotalSize; }
        catch (IOException) { size = job.DiskSize; } // not formatted yet (RAW): go by the whole disk
        if (fs == "fat32" && size > Fat32Limit) throw new InvalidOperationException("FAT32 can only be used on drives up to 32 GB. Pick exFAT instead.");
        var label = CleanLabel(job.Label, job.FileSystem);
        report(10, $"Formatting {job.Root.TrimEnd('\\')} as {job.FileSystem}");
        Diskpart(log,
            $"select volume {job.Root[0]}",
            $"format fs={fs} label=\"{label}\" quick");
        report(100, "Formatted");
        log($"Formatted {job.Root.TrimEnd('\\')} (disk {job.DiskNumber}) as {job.FileSystem}, name \"{label}\".");
    }

    /// <summary>Hybrid ISOs: wipe the disk's partition table, then write the image byte for byte and read it back.</summary>
    private static void WriteImage(DriveJob job, Action<double, string> report, Action<string> log, Func<bool> cancelled)
    {
        var iso = job.IsoPath ?? throw new InvalidDataException("no ISO in job");
        long isoSize = new FileInfo(iso).Length;
        if (isoSize > job.DiskSize) throw new InvalidOperationException($"The ISO ({Fmt.Size(isoSize)}) is bigger than the drive ({Fmt.Size(job.DiskSize)}).");

        int sector = RemovableDisks.Query(job.Root)?.SectorSize ?? 512; // before "clean": the letter goes away
        report(1, "Clearing the drive");
        Diskpart(log, $"select disk {job.DiskNumber}", "clean"); // removes partitions, so no mounted volume is in the way
        Thread.Sleep(1500);

        using var disk = OpenDisk(job.DiskNumber);
        var err = ImageWriter.Write(iso,
            (off, data) => RandomAccess.Write(disk, data, off),
            (off, buf) => RandomAccess.Read(disk, buf, off),
            sector, (done, total, phase) => report(2 + 97.0 * done / Math.Max(1, total), phase), cancelled, verify: true);
        if (err != null) throw new IOException(err);
        DeviceIoControl(disk, 0x70140 /* IOCTL_DISK_UPDATE_PROPERTIES */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        log($"Wrote {Path.GetFileName(iso)} ({Fmt.Size(isoSize)}) to disk {job.DiskNumber} and checked it.");
    }

    /// <summary>Windows-style ISOs: FAT32 partition (first 32 GB), copy the files, split install.wim if it's over 4 GB.</summary>
    private static void WriteFiles(DriveJob job, Action<double, string> report, Action<string> log, Func<bool> cancelled)
    {
        var iso = job.IsoPath ?? throw new InvalidDataException("no ISO in job");
        report(1, "Opening the ISO");
        var (src, mountedByUs) = MountIso(iso);
        try
        {
            var files = Directory.EnumerateFiles(src, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => new FileInfo(f)).ToList();
            long total = files.Sum(f => f.Length);
            long partMb = job.DiskSize > Fat32Limit ? 32000 : 0;
            if (total > (partMb > 0 ? partMb * 1024L * 1024 : job.DiskSize)) throw new InvalidOperationException("The ISO's files don't fit on this drive.");
            var tooBig = files.Where(f => f.Length > FatMaxFile && !f.Name.Equals("install.wim", StringComparison.OrdinalIgnoreCase)).ToList();
            if (tooBig.Count > 0) throw new InvalidOperationException($"{tooBig[0].Name} is over 4 GB and can't go on a FAT32 stick.");

            report(3, "Setting the drive up as FAT32");
            var label = CleanLabel(string.IsNullOrWhiteSpace(job.Label) ? "WINUSB" : job.Label, "FAT32");
            Diskpart(log, $"select disk {job.DiskNumber}", "clean", "convert mbr",
                partMb > 0 ? $"create partition primary size={partMb}" : "create partition primary",
                "active", $"format fs=fat32 label=\"{label}\" quick", "assign");
            var dest = WaitForVolume(job.DiskNumber) ?? throw new IOException("The drive didn't come back after formatting. Unplug it, plug it back in and try again.");
            log($"Formatted disk {job.DiskNumber} as FAT32 ({dest.TrimEnd('\\')}).");

            long done = 0;
            var buf = new byte[4 << 20];
            foreach (var f in files)
            {
                if (cancelled()) throw new OperationCanceledException();
                var rel = Path.GetRelativePath(src, f.FullName);
                var target = Path.Combine(dest, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (f.Length > FatMaxFile) // install.wim: split into install.swm, install2.swm, ...
                {
                    report(5 + 90.0 * done / Math.Max(1, total), $"Splitting {f.Name} into parts under 4 GB (a few minutes)");
                    var swm = Path.Combine(Path.GetDirectoryName(target)!, "install.swm");
                    var (code, output) = RunTool("dism.exe", $"/Split-Image /ImageFile:\"{f.FullName}\" /SWMFile:\"{swm}\" /FileSize:3800");
                    if (code != 0) throw new IOException("Windows couldn't split install.wim: " + LastLines(output));
                    done += f.Length;
                    continue;
                }
                report(5 + 90.0 * done / Math.Max(1, total), $"Copying {rel}");
                using (var input = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
                {
                    int r;
                    while ((r = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        output.Write(buf, 0, r);
                        done += r;
                        if (cancelled()) throw new OperationCanceledException();
                    }
                }
                File.SetAttributes(target, FileAttributes.Normal);
            }

            // Lets older (BIOS) PCs start from it too. New (UEFI) PCs don't need this.
            var bootsect = Path.Combine(src, "boot", "bootsect.exe");
            if (File.Exists(bootsect))
            {
                var (code, output) = RunTool(bootsect, $"/nt60 {dest.TrimEnd('\\')} /force /mbr");
                log(code == 0 ? "Added the boot code for older PCs." : "Couldn't add boot code for older PCs (new PCs still start from it): " + LastLines(output));
            }
            report(100, "Done");
            log($"Copied {files.Count:N0} files ({Fmt.Size(total)}) from {Path.GetFileName(iso)} to {dest.TrimEnd('\\')}.");
        }
        finally
        {
            if (mountedByUs) RunPowerShell($"Dismount-DiskImage -ImagePath '{Ps(iso)}' | Out-Null");
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static string Ps(string s) => s.Replace("'", "''");

    private static (string root, bool mountedByUs) MountIso(string iso)
    {
        var (code, output) = RunPowerShell(
            "$ErrorActionPreference='Stop'; " +
            $"$i = Get-DiskImage -ImagePath '{Ps(iso)}'; $m = $false; " +
            $"if (-not $i.Attached) {{ $i = Mount-DiskImage -ImagePath '{Ps(iso)}' -PassThru; $m = $true }}; " +
            "Start-Sleep -Milliseconds 800; " +
            "$l = ($i | Get-Volume).DriveLetter; Write-Output \"$l|$m\"");
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains('|')) ?? "";
        var parts = line.Split('|');
        if (code != 0 || parts.Length != 2 || parts[0].Length != 1) throw new IOException("Windows couldn't open the ISO: " + LastLines(output));
        return ($"{parts[0]}:\\", parts[1].Equals("True", StringComparison.OrdinalIgnoreCase));
    }

    private static string? WaitForVolume(int disk)
    {
        for (int i = 0; i < 40; i++)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                bool ready;
                try { ready = d.IsReady; } catch (IOException) { ready = false; }
                if (ready && RemovableDisks.Query(d.RootDirectory.FullName)?.DiskNumber == disk) return d.RootDirectory.FullName;
            }
            Thread.Sleep(500);
        }
        return null;
    }

    private static void Diskpart(Action<string> log, params string[] lines)
    {
        var script = Path.Combine(Path.GetTempPath(), $"reclaimer-diskpart-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(script, lines);
        try
        {
            var (code, output) = RunTool("diskpart.exe", $"/s \"{script}\"");
            if (code != 0) throw new IOException("Windows (diskpart) refused: " + LastLines(output));
        }
        finally { File.Delete(script); }
    }

    private static (int code, string output) RunPowerShell(string command) =>
        RunTool(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + command.Replace("\"", "\\\"") + "\"");

    private static (int code, string output) RunTool(string exe, string args)
    {
        var path = Path.IsPathRooted(exe) ? exe : Path.Combine(Environment.SystemDirectory, exe);
        var psi = new ProcessStartInfo(path, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new IOException($"Couldn't start {exe}");
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + err.Result);
    }

    private static string LastLines(string output) =>
        string.Join(" ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    private static SafeFileHandle OpenDisk(int disk)
    {
        // GENERIC_READ | GENERIC_WRITE, share read/write, OPEN_EXISTING, write-through
        var h = CreateFileW($@"\\.\PhysicalDrive{disk}", 0xC0000000, 3, IntPtr.Zero, 3, 0x80000000, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException($"Couldn't open disk {disk} for writing (error {Marshal.GetLastWin32Error()}).");
        return h;
    }
}

/// <summary>Writes an image to a disk in sector-sized pieces and reads it back to check. Tested against a plain file.</summary>
public static class ImageWriter
{
    public delegate void WriteAt(long offset, ReadOnlySpan<byte> data);
    public delegate int ReadAt(long offset, Span<byte> buffer);

    /// <summary>Returns null on success, or what went wrong.</summary>
    public static string? Write(string imagePath, WriteAt write, ReadAt read, int sectorSize,
        Action<long, long, string>? progress, Func<bool> cancelled, bool verify)
    {
        const int chunk = 4 << 20; // a multiple of every sector size in use
        var buf = new byte[chunk];
        using var src = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        long total = src.Length, padded = (total + sectorSize - 1) / sectorSize * sectorSize;
        long work = verify ? padded * 2 : padded;
        using var written = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // The first piece holds the partition table. It goes on last, so Windows doesn't spot new
        // partitions halfway through and lock them while the rest is still being written.
        byte[]? first = null;
        long off = 0;
        while (off < padded)
        {
            if (cancelled()) throw new OperationCanceledException();
            int want = (int)Math.Min(chunk, padded - off);
            int got = 0, r;
            while (got < want && (r = src.Read(buf, got, want - got)) > 0) got += r;
            if (got < want) Array.Clear(buf, got, want - got); // pad the last piece to a whole sector
            written.AppendData(buf, 0, want);
            if (off == 0) first = buf.AsSpan(0, want).ToArray();
            else write(off, buf.AsSpan(0, want));
            off += want;
            progress?.Invoke(off, work, "Writing");
        }
        if (first != null) write(0, first);
        if (!verify) return null;

        var expected = written.GetHashAndReset();
        using var back = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        off = 0;
        while (off < padded)
        {
            if (cancelled()) throw new OperationCanceledException();
            int want = (int)Math.Min(chunk, padded - off);
            int got = 0;
            while (got < want)
            {
                int r = read(off + got, buf.AsSpan(got, want - got));
                if (r <= 0) return "The drive returned less data than was written. It may be faulty or fake (smaller than it claims).";
                got += r;
            }
            back.AppendData(buf, 0, want);
            off += want;
            progress?.Invoke(padded + off, work, "Checking");
        }
        return back.GetHashAndReset().AsSpan().SequenceEqual(expected) ? null
            : "What was read back from the drive doesn't match the ISO. The drive may be faulty or fake.";
    }
}
