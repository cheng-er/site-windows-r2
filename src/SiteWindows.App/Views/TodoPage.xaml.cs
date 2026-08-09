using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class TodoPage : UserControl
{
    public TodoPage()
    {
        InitializeComponent();
    }

    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        // 点击行内控件（完成圈/下拉/勾选/打开链接）不触发整行开卷宗
        if (e.OriginalSource is DependencyObject source && HasAncestor<ButtonBase>(source)) return;

        switch (sender)
        {
            case FrameworkElement { DataContext: TodoRowViewModel row }:
                row.OpenCommand?.Execute(row);
                break;
            case FrameworkElement { DataContext: CompletedRowViewModel done }:
                done.OpenCommand?.Execute(done);
                break;
        }
    }

    private static bool HasAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }
}
