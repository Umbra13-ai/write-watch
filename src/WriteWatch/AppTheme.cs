using System.Runtime.InteropServices;
using Microsoft.Win32;
using WriteWatch.Core;

namespace WriteWatch;

/// <summary>
/// Light or dark windows. Standard controls take their colors from Windows Forms' color mode; the few colors
/// Write Watch draws itself (chart, banners, result text) come from <see cref="Palette"/>, chosen so text stays
/// readable on both backgrounds.
/// </summary>
internal static class AppTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark { get; private set; }
    public static Palette Colors { get; private set; } = Palette.Light;

    /// <summary>Windows' app mode: true for light, false for dark, null when Windows doesn't say.</summary>
    public static bool? WindowsAppsUseLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int v ? v != 0 : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Applies the choice. Returns true when light/dark actually changed, so open windows should be rebuilt.</summary>
    public static bool Apply(ThemeChoice choice, bool force = false)
    {
        bool dark = ThemeRules.UseDark(choice, WindowsAppsUseLight());
        if (!force && dark == IsDark) return false;
        IsDark = dark;
        Colors = dark ? Palette.Dark : Palette.Light;
#pragma warning disable WFO5001 // Windows Forms' color mode is marked for evaluation; it is the supported way to get dark controls.
        Application.SetColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic);
#pragma warning restore WFO5001
        return true;
    }

    /// <summary>Makes a window's title bar match (Windows 10 2004 and later; ignored elsewhere).</summary>
    public static void StyleTitleBar(Form form)
    {
        int on = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(form.Handle, DwmUseImmersiveDarkMode, ref on, sizeof(int));
    }

    private const int DwmUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>The colors Write Watch draws itself. Each text color keeps at least 4.5:1 contrast on its background.</summary>
internal sealed record Palette(
    Color ChartBack, Color ChartText, Color Grid, Color Bar, Color BarHover, Color Limit,
    Color ExactBack, Color ExactText, Color ApproxBack, Color ApproxText,
    Color Good, Color Warn, Color Bad)
{
    public static readonly Palette Light = new(
        ChartBack: Color.White, ChartText: Color.FromArgb(70, 76, 84), Grid: Color.FromArgb(225, 228, 232),
        Bar: Color.FromArgb(37, 99, 168), BarHover: Color.FromArgb(14, 64, 120), Limit: Color.FromArgb(200, 40, 40),
        ExactBack: Color.FromArgb(230, 244, 234), ExactText: Color.FromArgb(20, 60, 30),
        ApproxBack: Color.FromArgb(255, 244, 214), ApproxText: Color.FromArgb(80, 55, 0),
        Good: Color.FromArgb(0, 110, 40), Warn: Color.FromArgb(150, 80, 0), Bad: Color.FromArgb(180, 30, 30));

    public static readonly Palette Dark = new(
        ChartBack: Color.FromArgb(32, 32, 32), ChartText: Color.FromArgb(200, 204, 210), Grid: Color.FromArgb(62, 64, 68),
        Bar: Color.FromArgb(96, 160, 235), BarHover: Color.FromArgb(150, 198, 250), Limit: Color.FromArgb(255, 110, 110),
        ExactBack: Color.FromArgb(24, 58, 36), ExactText: Color.FromArgb(205, 240, 214),
        ApproxBack: Color.FromArgb(70, 54, 12), ApproxText: Color.FromArgb(255, 232, 180),
        Good: Color.FromArgb(110, 220, 140), Warn: Color.FromArgb(250, 190, 90), Bad: Color.FromArgb(255, 130, 130));
}
