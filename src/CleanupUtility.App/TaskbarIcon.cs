using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CleanupUtility.App;

/// <summary>
/// The taskbar asks a window for its icon and waits only briefly for the answer. While the app is busy
/// starting up (first layout, the first scan starting) it can miss that question, and the taskbar then
/// uses the window class icon instead. WPF leaves that empty, so the button showed the plain Windows icon.
/// Giving the class the app icon makes the fallback the right icon too; Windows reads it without the app.
/// </summary>
internal static class TaskbarIcon
{
    private const int GCLP_HICON = -14, GCLP_HICONSM = -34;
    private const int SM_CXICON = 11, SM_CXSMICON = 49;

    // Kept for the life of the process: the window class holds their handles.
    private static System.Drawing.Icon? _big, _small;

    public static void Apply(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int bigSize = 32, smallSize = 16;
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi > 0)
                {
                    bigSize = GetSystemMetricsForDpi(SM_CXICON, dpi);
                    smallSize = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
                }
            }
            catch (EntryPointNotFoundException) { }

            _big ??= Load(bigSize);
            _small ??= Load(smallSize);
            if (_big != null) SetClassIcon(hwnd, GCLP_HICON, _big.Handle);
            if (_small != null) SetClassIcon(hwnd, GCLP_HICONSM, _small.Handle);
        }
        catch (Exception ex)
        {
            // Only the fallback icon is lost; the window keeps the icon WPF gave it.
            Core.ActivityLog.Write("Could not set the taskbar fallback icon: " + ex.Message);
        }
    }

    private static System.Drawing.Icon? Load(int size)
    {
        var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        if (res == null) return null;
        using var stream = res.Stream;
        // Picks the frame closest to the size asked for (the icon has 16 to 256 px frames).
        return new System.Drawing.Icon(stream, new System.Drawing.Size(size, size));
    }

    private static void SetClassIcon(IntPtr hwnd, int index, IntPtr icon)
    {
        if (IntPtr.Size == 8) SetClassLongPtr64(hwnd, index, icon);
        else SetClassLong32(hwnd, index, icon.ToInt32());
    }

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern uint SetClassLong32(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
