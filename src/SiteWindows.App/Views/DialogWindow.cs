using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SiteWindows.App.Views;

/// <summary>
/// F3 弹窗基类：无边框透明窗 + 全屏遮罩 + 居中卡片。
/// 通用底线（01 U10）：ESC / 点遮罩关弹窗。XAML 内容自动包进遮罩层，调用方一律 ShowDialog。
/// </summary>
public class DialogWindow : Window
{
    private bool _wrapped;

    public DialogWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowState = WindowState.Maximized; // 遮罩铺满主窗
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        UseLayoutRounding = true;
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (_wrapped || newContent is not FrameworkElement element) return;
        _wrapped = true;

        Content = null; // 先断开 XAML 内容与 Window 的父子关系，才能挂进遮罩层
        var host = new Grid();
        var mask = new Border();
        mask.SetResourceReference(Border.BackgroundProperty, "DrawerScrimBrush");
        mask.MouseLeftButtonDown += (_, _) => Dismiss();
        host.Children.Add(mask);
        element.HorizontalAlignment = HorizontalAlignment.Center;
        element.VerticalAlignment = VerticalAlignment.Center;
        host.Children.Add(element);
        Content = host;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>关闭弹窗；modal 下以 DialogResult 返回。</summary>
    public void Dismiss(bool result = false)
    {
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }
}
