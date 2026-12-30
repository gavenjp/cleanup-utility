using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CleanupUtility.Core;

/// <summary>
/// Opens a file for reading without changing its "last accessed" time, so reading a file
/// (for example, to hash it for duplicates) does not make it look recently used.
/// </summary>
public static class QuietRead
{
    private const uint GenericRead = 0x80000000;
    private const uint FileWriteAttributes = 0x00000100;
    private const uint ShareAll = 0x7; // read | write | delete
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint Low, High; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(SafeFileHandle h, IntPtr created, ref FILETIME accessed, IntPtr written);

    public static FileStream Open(string path, int bufferSize, FileOptions options)
    {
        // FILE_WRITE_ATTRIBUTES lets us tell NTFS "don't update access time on this handle"
        // (SetFileTime with 0xFFFFFFFF). Without that right, fall back to a plain read.
        var h = CreateFileW(@"\\?\" + Path.GetFullPath(path), GenericRead | FileWriteAttributes, ShareAll,
            IntPtr.Zero, OpenExisting, (uint)options, IntPtr.Zero);
        if (!h.IsInvalid)
        {
            var keep = new FILETIME { Low = 0xFFFFFFFF, High = 0xFFFFFFFF };
            SetFileTime(h, IntPtr.Zero, ref keep, IntPtr.Zero);
            return new FileStream(h, FileAccess.Read, bufferSize);
        }
        h.Dispose();
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, options);
    }
}
