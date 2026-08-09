using System.Windows.Media;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// 图表分类色（固定顺序，全App唯一来源）：安全/质量/进度/协调 + 未归类；
/// 严重度 一般/较大/重大；趋势与通用条。取自 C2 卡片的柔和调色板，区别于强调色三处用法。
/// </summary>
public static class ChartPalette
{
    public static readonly Brush Safety = Frozen("#CF7833");
    public static readonly Brush Quality = Frozen("#4B6BBF");
    public static readonly Brush Progress = Frozen("#4A8F5B");
    public static readonly Brush Coordination = Frozen("#9461A8");
    public static readonly Brush Unclassified = Frozen("#B0B4B8");
    public static readonly Brush SeverityMinor = Frozen("#B0B4B8");
    public static readonly Brush SeverityMajor = Frozen("#CF7833");
    public static readonly Brush SeverityCritical = Frozen("#C0392F");
    public static readonly Brush Generic = Frozen("#4B6BBF");
    public static readonly Brush Good = Frozen("#2B8A3E");
    public static readonly Brush Neutral = Frozen("#9AA0A6");
    public static readonly Brush Accent = Frozen("#5E6AD2");

    /// <summary>R1：问题库四列色点同色系深浅（安全/质量/进度/协调）。</summary>
    public static readonly Brush[] CategoryAccentShades =
    [
        Frozen("#5E6AD2"),
        Frozen("#7C86D8"),
        Frozen("#98A0DE"),
        Frozen("#B4BAE6"),
    ];

    private static SolidColorBrush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    /// <summary>问题分类 → 固定色（02：安全|质量|进度|协调；其余入未归类）。</summary>
    public static Brush OfCategory(string category) => category switch
    {
        "安全" => Safety,
        "质量" => Quality,
        "进度" => Progress,
        "协调" => Coordination,
        _ => Unclassified,
    };

    public static Brush OfSeverity(string severity) => severity switch
    {
        "较大" => SeverityMajor,
        "重大" => SeverityCritical,
        _ => SeverityMinor,
    };
}
