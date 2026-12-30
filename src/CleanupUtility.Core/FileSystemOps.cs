using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CleanupUtility.Core;

/// <summary>NTFS's built-in transparent compression, used to shrink what waits in the vault.</summary>
public static class NtfsCompression
{
    private const uint FsctlSetCompression = 0x9C040;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;

    // Already-compressed formats gain nothing; tiny files fit in one cluster anyway.
    private static readonly HashSet<string> Incompressible = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".gz", ".xz", ".bz2", ".zst", ".cab", ".jpg", ".jpeg", ".png", ".gif", ".webp",
        ".heic", ".mp4", ".mkv", ".mov", ".webm", ".avi", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac",
        ".msi", ".msix", ".appx", ".pak", ".ucas", ".iso", ".docx", ".xlsx", ".pptx", ".woff2",
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref ushort input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>Compresses or decompresses one file or folder entry. Returns false where unsupported (FAT/exFAT drives).</summary>
    public static bool Set(string path, bool compress)
    {
        using var h = CreateFileW(@"\\?\" + Path.GetFullPath(path), GenericRead | GenericWrite, ShareAll,
            IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return false;
        ushort format = compress ? (ushort)1 : (ushort)0; // COMPRESSION_FORMAT_DEFAULT / NONE
        return DeviceIoControl(h, FsctlSetCompression, ref format, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    /// <summary>Compresses (or decompresses) a file, or every file under a folder. Best-effort.</summary>
    public static void SetTree(string path, bool isFolder, bool compress, CancellationToken ct = default)
    {
        if (!isFolder) { SetFile(path, compress); return; }
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFiles(path, "*", opts))
        {
            if (ct.IsCancellationRequested) return;
            SetFile(f, compress);
        }
    }

    private static void SetFile(string file, bool compress)
    {
        try
        {
            var info = new FileInfo(file);
            bool isCompressed = (info.Attributes & FileAttributes.Compressed) != 0;
            if (compress == isCompressed) return;
            if (compress && (info.Length < 8192 || Incompressible.Contains(info.Extension))) return;
            Set(file, compress);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Deleting that never follows junctions or symlinks out of the folder being deleted.</summary>
public static class SafeDelete
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string name, out uint high);

    public static void Tree(string dir)
    {
        var di = new DirectoryInfo(dir);
        if (!di.Exists) return;
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) { di.Delete(false); return; }

        foreach (var e in di.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            try
            {
                if ((e.Attributes & FileAttributes.Directory) != 0)
                {
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(e.FullName, false); // removes the link only
                    else Tree(e.FullName);
                }
                else
                {
                    if ((e.Attributes & FileAttributes.ReadOnly) != 0) e.Attributes &= ~FileAttributes.ReadOnly;
                    e.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ActivityLog.Write($"Could not delete {e.FullName}: {ex.Message}");
            }
        }

        try { di.Delete(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Bytes actually used on disk (after NTFS compression) by a file or folder tree.</summary>
    public static long OnDiskSize(string path)
    {
        if (File.Exists(path)) return OnDiskFile(path);
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFiles(path, "*", opts)) total += OnDiskFile(f);
        return total;
    }

    public static long OnDiskFile(string file)
    {
        uint low = GetCompressedFileSizeW(@"\\?\" + Path.GetFullPath(file), out uint high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
        {
            try { return new FileInfo(file).Length; } catch { return 0; }
        }
        return ((long)high << 32) | low;
    }
}
