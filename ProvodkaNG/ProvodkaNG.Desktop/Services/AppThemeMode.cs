using Avalonia.Styling;

namespace ProvodkaNG.Desktop.Services;

/// <summary>
/// Application color theme selection modes exposed under "Вид → Тема".
/// </summary>
public enum AppThemeMode
{
    NightShift = 0,
    DayShift = 1,
    System = 2
}

/// <summary>
/// Dock &amp; Avalonia visual theme styles exposed under "Вид → Тема".
/// </summary>
public enum DockVisualTheme
{
    Fluent = 0,
    Simple = 1,
    Browser = 2
}

/// <summary>
/// Pure helper for theme mode &amp; Dock visual style serialization, legacy IsDarkTheme compatibility,
/// Avalonia ThemeVariant mapping, and effective dark/light resolution.
/// </summary>
public static class AppThemeResolver
{
    public const string NightShiftKey = "NightShift";
    public const string DayShiftKey = "DayShift";
    public const string SystemKey = "System";

    public const string FluentDockThemeKey = "Fluent";
    public const string SimpleDockThemeKey = "Simple";
    public const string BrowserDockThemeKey = "Browser";

    public static AppThemeMode ParseStored(string? storedThemeMode, bool legacyIsDarkTheme)
    {
        if (!string.IsNullOrWhiteSpace(storedThemeMode))
        {
            string normalized = storedThemeMode.Trim();
            if (normalized.Equals(NightShiftKey, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Dark", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Night", StringComparison.OrdinalIgnoreCase))
            {
                return AppThemeMode.NightShift;
            }

            if (normalized.Equals(DayShiftKey, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Light", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Day", StringComparison.OrdinalIgnoreCase))
            {
                return AppThemeMode.DayShift;
            }

            if (normalized.Equals(SystemKey, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                return AppThemeMode.System;
            }
        }

        // Backward compatibility with workspace_state.json files that only stored IsDarkTheme.
        return legacyIsDarkTheme ? AppThemeMode.NightShift : AppThemeMode.DayShift;
    }

    public static DockVisualTheme ParseDockTheme(string? storedDockTheme)
    {
        if (!string.IsNullOrWhiteSpace(storedDockTheme))
        {
            string normalized = storedDockTheme.Trim();
            if (normalized.Equals(SimpleDockThemeKey, StringComparison.OrdinalIgnoreCase))
            {
                return DockVisualTheme.Simple;
            }

            if (normalized.Equals(BrowserDockThemeKey, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("BrowserTab", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Brouser", StringComparison.OrdinalIgnoreCase))
            {
                return DockVisualTheme.Browser;
            }
        }

        return DockVisualTheme.Fluent;
    }

    public static string ToStoredString(AppThemeMode mode) => mode switch
    {
        AppThemeMode.DayShift => DayShiftKey,
        AppThemeMode.System => SystemKey,
        _ => NightShiftKey
    };

    public static string ToStoredString(DockVisualTheme theme) => theme switch
    {
        DockVisualTheme.Simple => SimpleDockThemeKey,
        DockVisualTheme.Browser => BrowserDockThemeKey,
        _ => FluentDockThemeKey
    };

    public static bool ResolveEffectiveIsDark(AppThemeMode mode, bool systemIsDark) => mode switch
    {
        AppThemeMode.NightShift => true,
        AppThemeMode.DayShift => false,
        AppThemeMode.System => systemIsDark,
        _ => true
    };

    public static ThemeVariant ToThemeVariant(AppThemeMode mode) => mode switch
    {
        AppThemeMode.NightShift => ThemeVariant.Dark,
        AppThemeMode.DayShift => ThemeVariant.Light,
        AppThemeMode.System => ThemeVariant.Default,
        _ => ThemeVariant.Dark
    };

    public static string GetDisplayName(AppThemeMode mode) => mode switch
    {
        AppThemeMode.DayShift => "Дневная вахта",
        AppThemeMode.System => "Как в системе",
        _ => "Ночная вахта"
    };

    public static string GetDisplayName(DockVisualTheme theme) => theme switch
    {
        DockVisualTheme.Simple => "Simple",
        DockVisualTheme.Browser => "Browser",
        _ => "Fluent"
    };

    public static string GetCompactButtonText(AppThemeMode mode, bool effectiveIsDark) => mode switch
    {
        AppThemeMode.DayShift => "Дневная вахта",
        AppThemeMode.System => effectiveIsDark ? "Система (Ночь)" : "Система (День)",
        _ => "Ночная вахта"
    };
}
