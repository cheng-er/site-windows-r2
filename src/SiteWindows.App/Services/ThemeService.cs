using System.Windows;
using System.Windows.Media;

namespace SiteWindows.App.Services;

/// <summary>
/// Owns the replaceable semantic palette. Base control styles stay loaded while
/// this service swaps only the first palette dictionary, allowing DynamicResource
/// consumers to react without rebuilding pages or changing application behavior.
/// </summary>
public static class ThemeService
{
    public const string Light = "light";
    public const string Dark = "dark";

    private const string LightPalette = "Themes/ThemePalette.Light.xaml";
    private const string DarkPalette = "Themes/ThemePalette.Dark.xaml";
    private const string SidebarDarkPalette = "Themes/SidebarPalette.Dark.xaml";
    private const string SidebarLightPalette = "Themes/SidebarPalette.Light.xaml";

    public static bool IsDark(string? mode) => string.Equals(mode, Dark, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? mode) => IsDark(mode) ? Dark : Light;

    /// <summary>B5：内容区 WebView 订阅此事件，设置页切换主题后立即换令牌，不必重启。</summary>
    public static event Action? Changed;

    public static string CurrentMode { get; private set; } = Light;

    /// <summary>
    /// Resolves a semantic brush from the currently active palette. View models
    /// call this when creating new visual rows so a theme change cannot leave
    /// later-rendered content pinned to the original light palette.
    /// </summary>
    public static Brush ResolveBrush(string resourceKey, Brush fallback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        return Application.Current?.TryFindResource(resourceKey) as Brush ?? fallback;
    }

    public static void Apply(string? mode)
    {
        CurrentMode = Normalize(mode);
        var application = Application.Current;
        if (application is null)
        {
            Changed?.Invoke();
            return;
        }

        if (!application.Dispatcher.CheckAccess())
        {
            application.Dispatcher.Invoke(() => Apply(mode));
            return;
        }

        var palettePath = IsDark(mode) ? DarkPalette : LightPalette;
        var dictionaries = application.Resources.MergedDictionaries;
        var currentIndex = -1;
        for (var index = 0; index < dictionaries.Count; index++)
        {
            if (!IsPalette(dictionaries[index])) continue;
            currentIndex = index;
            break;
        }

        var replacement = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SiteWindows.App;component/{palettePath}", UriKind.Absolute),
        };
        if (currentIndex >= 0)
        {
            // Removing then reinserting is the WPF resource-change notification
            // path for source-backed dictionaries. Keep palette ahead of C2Theme.
            dictionaries.RemoveAt(currentIndex);
            dictionaries.Insert(currentIndex, replacement);
        }
        else
        {
            dictionaries.Insert(0, replacement);
        }

        Changed?.Invoke();
    }

    /// <summary>Dark app theme always keeps the dark sidebar; the setting only bites in light theme.</summary>
    public static void ApplySidebar(string? themeMode, bool sidebarDark)
    {
        var application = Application.Current;
        if (application is null) return;
        if (!application.Dispatcher.CheckAccess())
        {
            application.Dispatcher.Invoke(() => ApplySidebar(themeMode, sidebarDark));
            return;
        }
        var path = IsDark(themeMode) || sidebarDark ? SidebarDarkPalette : SidebarLightPalette;
        var dictionaries = application.Resources.MergedDictionaries;
        var currentIndex = -1;
        for (var index = 0; index < dictionaries.Count; index++)
        {
            if (dictionaries[index].Source?.OriginalString.Contains("SidebarPalette.", StringComparison.OrdinalIgnoreCase) != true) continue;
            currentIndex = index;
            break;
        }
        var replacement = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SiteWindows.App;component/{path}", UriKind.Absolute),
        };
        if (currentIndex >= 0)
        {
            dictionaries.RemoveAt(currentIndex);
            dictionaries.Insert(currentIndex, replacement);
        }
        else
        {
            dictionaries.Insert(1, replacement);
        }
    }

    private static bool IsPalette(ResourceDictionary dictionary) =>
        dictionary.Source?.OriginalString.Contains("ThemePalette.", StringComparison.OrdinalIgnoreCase) == true;

}
