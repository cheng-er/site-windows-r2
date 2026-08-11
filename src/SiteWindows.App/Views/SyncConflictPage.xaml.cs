using System.Windows.Controls;

namespace SiteWindows.App.Views;

/// <summary>CR-033：同步冲突收件箱页。恢复败方/自定义为破坏性动作，需二次确认（简单确认对话框）。</summary>
public partial class SyncConflictPage : UserControl
{
    public SyncConflictPage()
    {
        InitializeComponent();
    }
}
