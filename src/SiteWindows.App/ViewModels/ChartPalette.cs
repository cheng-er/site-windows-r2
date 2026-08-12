using System.Windows.Media;
using SiteWindows.App.Services;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// 图表分类色（固定顺序，全App唯一来源）：安全/质量/进度/协调 + 未归类；
/// 严重度 一般/较大/重大；趋势与通用条。取自 C2 卡片的柔和调色板，区别于强调色三处用法。
/// </summary>
public static class ChartPalette
{
    public static Brush Safety => ThemeService.ResolveBrush("WarnBrush", Brushes.Orange);
    public static Brush Quality => ThemeService.ResolveBrush("InfoBrush", Brushes.Blue);
    public static Brush Progress => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    public static Brush Coordination => ThemeService.ResolveBrush("CoordinationBrush", Brushes.Teal);
    public static Brush Unclassified => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    public static Brush SeverityMinor => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    public static Brush SeverityMajor => ThemeService.ResolveBrush("WarnBrush", Brushes.Orange);
    public static Brush SeverityCritical => ThemeService.ResolveBrush("CritBrush", Brushes.Red);
    public static Brush Generic => ThemeService.ResolveBrush("InfoBrush", Brushes.Blue);
    public static Brush Good => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    public static Brush Neutral => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    public static Brush Accent => ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);

    /// <summary>R1：问题库四列色点同色系深浅（安全/质量/进度/协调）。</summary>
    public static Brush[] CategoryAccentShades =>
    [
        ThemeService.ResolveBrush("AccentBrush", Brushes.Blue),
        ThemeService.ResolveBrush("AccentShade2Brush", Brushes.CornflowerBlue),
        ThemeService.ResolveBrush("AccentShade3Brush", Brushes.LightBlue),
        ThemeService.ResolveBrush("AccentShade4Brush", Brushes.Plum),
    ];

    /// <summary>严重度 → 固定色。</summary>
    public static Brush OfSeverity(string severity) => severity switch
    {
        "较大" => SeverityMajor,
        "重大" => SeverityCritical,
        _ => SeverityMinor,
    };
}
