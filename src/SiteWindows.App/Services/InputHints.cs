using System.Windows;

namespace SiteWindows.App.Services;

/// <summary>输入框占位提示（C2 搜索框形态）：配合 FilterTextBox/InputBox 模板，文本为空时显示灰字提示。</summary>
public static class InputHints
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder",
            typeof(string),
            typeof(InputHints),
            new FrameworkPropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject obj) => (string)obj.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject obj, string value) => obj.SetValue(PlaceholderProperty, value);
}
