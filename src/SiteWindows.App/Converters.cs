using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SiteWindows.App;

/// <summary>true→Visible / false→Collapsed，可用 Invert 反转。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>空串/null→Collapsed；Invert 时空串→Visible。</summary>
public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var empty = value is null or "";
        if (Invert) empty = !empty;
        return empty ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 条形图填充宽：values[0]=Fraction（0..1），values[1]=轨道 ActualWidth → 像素宽。
/// 供 C2 .bar 轨道模式（BarRowViewModel/TrendBarViewModel）使用。
/// </summary>
public sealed class FractionWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not double fraction || values[1] is not double width)
            return 0d;
        return Math.Max(0, Math.Min(1, fraction)) * width;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>字符串值与 ConverterParameter 相等时返回 true，供 RadioButton 绑定角色等枚举场景。</summary>
public sealed class EnumBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var expected = parameter?.ToString() ?? "";
        var actual = value?.ToString() ?? "";
        return string.Equals(expected, actual, StringComparison.Ordinal);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is true)
        {
            return parameter?.ToString() ?? "";
        }

        return Binding.DoNothing;
    }
}

/// <summary>int/ICollection.Count > 0 时 Visible，否则 Collapsed。</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var count = value switch
        {
            int i => i,
            System.Collections.ICollection col => col.Count,
            _ => 0,
        };
        var visible = count > 0;
        if (Invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
