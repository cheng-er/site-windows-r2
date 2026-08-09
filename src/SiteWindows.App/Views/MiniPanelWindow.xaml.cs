using System.Windows;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class MiniPanelWindow : Window
{
    private bool _dismissed;

    public MiniPanelWindow(
        IReadOnlyList<MiniPanelEntry> entries,
        Func<string, Task> openItem,
        Action openMain)
    {
        InitializeComponent();
        DataContext = new MiniPanelViewModel(entries, openItem, openMain);
        Closing += (_, _) => _dismissed = true;
        Deactivated += (_, _) => DismissOnce();
        // 数据模板在 Loaded 后仍可能继续撑高 SizeToContent 窗口；等首帧内容完成后再按
        // 最终 ActualHeight 贴到工作区右下角，避免面板底部落到任务栏下面。
        ContentRendered += (_, _) => PositionNearTray();
    }

    private void DismissOnce()
    {
        if (_dismissed) return;
        _dismissed = true;
        Dispatcher.BeginInvoke(Close);
    }

    protected override void OnClosed(EventArgs e)
    {
        _dismissed = true;
        base.OnClosed(e);
    }

    private void PositionNearTray()
    {
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 12, workArea.Right - ActualWidth - 14);
        Top = Math.Max(workArea.Top + 12, workArea.Bottom - ActualHeight - 14);
    }
}
