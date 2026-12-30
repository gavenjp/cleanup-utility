using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CleanupUtility.Core;
using Microsoft.Win32;

namespace CleanupUtility.App;

/// <summary>
/// Light and dark themes. Swaps the color dictionary and asks Windows to draw each window's
/// title bar to match, so there is no white strip across the top in dark mode.
/// </summary>
public static class ThemeManager
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCaptionColor = 35; // Windows 11; ignored on Windows 10
    private const int DwmTextColor = 36;
    private const int DwmCornerPreference = 33; // Windows 11
    private const int DwmCornerRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static AppTheme _choice = AppTheme.System;
    private static bool _listening;

    public static bool IsDark { get; private set; } = true;
    public static event Action? Changed;

    public static void Apply(AppTheme choice)
    {
        _choice = choice;
        if (!_listening)
        {
            // Follow Windows live when the choice is "match Windows".
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && _choice == AppTheme.System)
                    Application.Current?.Dispatcher.BeginInvoke(() => Apply(AppTheme.System));
            };
            _listening = true;
        }

        IsDark = choice == AppTheme.Dark || (choice == AppTheme.System && WindowsUsesDarkApps());
        var dicts = Application.Current.Resources.MergedDictionaries;
        var theme = new ResourceDictionary { Source = new Uri(IsDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative) };
        if (dicts.Count > 0) dicts[0] = theme; else dicts.Add(theme);

        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
        Changed?.Invoke();
    }

    public static void ApplyTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
        int round = DwmCornerRound;
        DwmSetWindowAttribute(hwnd, DwmCornerPreference, ref round, sizeof(int)); // ignored on Windows 10

        if (Application.Current.TryFindResource("BgColor") is Color bg)
        {
            int caption = bg.R | (bg.G << 8) | (bg.B << 16); // COLORREF is 0x00BBGGRR
            DwmSetWindowAttribute(hwnd, DwmCaptionColor, ref caption, sizeof(int));
        }
        if (Application.Current.TryFindResource("Text") is SolidColorBrush text)
        {
            var c = text.Color;
            int color = c.R | (c.G << 8) | (c.B << 16);
            DwmSetWindowAttribute(hwnd, DwmTextColor, ref color, sizeof(int));
        }
    }

    private static bool WindowsUsesDarkApps()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }
}
