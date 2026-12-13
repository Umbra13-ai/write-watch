namespace WriteWatch.Core;

/// <summary>The window colors the user picked. System follows Windows' app mode (Settings, Personalization, Colors).</summary>
public enum ThemeChoice { System, Light, Dark }

public static class ThemeRules
{
    public const ThemeChoice Default = ThemeChoice.System;

    /// <summary>Reads a stored theme name, ignoring case. Unknown or empty text gives null.</summary>
    public static ThemeChoice? Parse(string? text) =>
        Enum.TryParse(text?.Trim(), ignoreCase: true, out ThemeChoice t) && Enum.IsDefined(t) && !int.TryParse(text, out _) ? t : null;

    /// <summary>
    /// Whether to draw dark. <paramref name="windowsAppsUseLight"/> is Windows' "AppsUseLightTheme" value, or null
    /// when Windows doesn't say (older Windows): then System means light, as Windows itself does.
    /// </summary>
    public static bool UseDark(ThemeChoice choice, bool? windowsAppsUseLight) => choice switch
    {
        ThemeChoice.Dark => true,
        ThemeChoice.Light => false,
        _ => windowsAppsUseLight == false,
    };
}
