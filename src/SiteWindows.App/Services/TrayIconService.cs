using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Views;
using Forms = System.Windows.Forms;

namespace SiteWindows.App.Services;

/// <summary>W3-F 托盘入口：延迟区分单击/双击，单击迷你面板，双击主窗。</summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly DispatcherTimer _singleClickTimer;
    private readonly Func<Task<IReadOnlyList<MiniPanelEntry>>> _loadEntries;
    private readonly Func<string, Task> _openItem;
    private readonly Action _openMain;
    private readonly Func<Task<SyncAttemptOutcome>> _syncNow;
    private readonly Func<Task> _exit;
    private readonly Forms.ToolStripMenuItem _syncMenuItem;
    private Icon _normalIcon;
    private Icon _attentionIcon;
    private MiniPanelWindow? _miniPanel;
    private bool _disposed;

    public TrayIconService(
        Func<Task<IReadOnlyList<MiniPanelEntry>>> loadEntries,
        Func<string, Task> openItem,
        Action openMain,
        Func<Task<SyncAttemptOutcome>> syncNow,
        Func<Task> exit)
    {
        _loadEntries = loadEntries;
        _openItem = openItem;
        _openMain = openMain;
        _syncNow = syncNow;
        _exit = exit;
        _normalIcon = CreateIcon(attention: false);
        _attentionIcon = CreateIcon(attention: true);
        _syncMenuItem = new Forms.ToolStripMenuItem("立即同步");
        _syncMenuItem.Click += async (_, _) => await SyncFromTrayAsync();

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _normalIcon,
            Text = "工程管理 · 后台运行",
            Visible = true,
            ContextMenuStrip = BuildContextMenu(),
        };
        _notifyIcon.MouseClick += OnMouseClick;
        _notifyIcon.MouseDoubleClick += OnMouseDoubleClick;

        _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _singleClickTimer.Tick += async (_, _) =>
        {
            _singleClickTimer.Stop();
            try
            {
                await ToggleMiniPanelAsync();
            }
            catch (Exception ex)
            {
                ShowBalloon("迷你面板未能打开", ex.Message, Forms.ToolTipIcon.Error);
            }
        };
    }

    public void SetAttention(bool attention)
    {
        if (_disposed) return;
        _notifyIcon.Icon = attention ? _attentionIcon : _normalIcon;
        _notifyIcon.Text = attention ? "工程管理 · 有待提醒或逾期" : "工程管理 · 后台运行";
    }

    public void SetSyncing(bool isSyncing)
    {
        if (_disposed) return;
        _syncMenuItem.Text = isSyncing ? "同步中…" : "立即同步";
        _syncMenuItem.Enabled = !isSyncing;
    }

    public void CloseMiniPanel()
    {
        _miniPanel?.Close();
        _miniPanel = null;
    }

    private Forms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        var open = new Forms.ToolStripMenuItem("打开面板");
        open.Click += (_, _) => _openMain();
        var exit = new Forms.ToolStripMenuItem("退出");
        exit.Click += async (_, _) =>
        {
            try { await _exit(); }
            catch (Exception ex) { ShowBalloon("退出前清理失败", ex.Message, Forms.ToolTipIcon.Error); }
        };
        menu.Items.Add(open);
        menu.Items.Add(_syncMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exit);
        return menu;
    }

    private void OnMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left) return;
        _singleClickTimer.Stop();
        _singleClickTimer.Start();
    }

    private void OnMouseDoubleClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left) return;
        _singleClickTimer.Stop();
        CloseMiniPanel();
        _openMain();
    }

    private async Task ToggleMiniPanelAsync()
    {
        if (_miniPanel is { IsVisible: true })
        {
            CloseMiniPanel();
            return;
        }

        var entries = await _loadEntries();
        _miniPanel = new MiniPanelWindow(
            entries,
            async id =>
            {
                CloseMiniPanel();
                try
                {
                    await _openItem(id);
                }
                catch (Exception ex)
                {
                    ShowBalloon("事项未能打开", ex.Message, Forms.ToolTipIcon.Error);
                }
            },
            () =>
            {
                CloseMiniPanel();
                _openMain();
            });
        _miniPanel.Closed += (_, _) => _miniPanel = null;
        _miniPanel.Show();
        _miniPanel.Activate();
    }

    private async Task SyncFromTrayAsync()
    {
        if (_disposed || !_syncMenuItem.Enabled) return;
        SetSyncing(true);
        try
        {
            var outcome = await _syncNow();
            var (message, icon) = outcome switch
            {
                SyncAttemptOutcome.Success => ("同步完成。", Forms.ToolTipIcon.Info),
                SyncAttemptOutcome.Partial => ("同步完成，但含失败项；请打开设置与同步页查看。", Forms.ToolTipIcon.Warning),
                SyncAttemptOutcome.Failed => ("同步失败；请打开设置与同步页查看。", Forms.ToolTipIcon.Error),
                _ => ("同步未配置或已取消。", Forms.ToolTipIcon.Warning),
            };
            ShowBalloon("工程管理", message, icon);
        }
        catch (Exception ex)
        {
            ShowBalloon("同步失败", ex.Message, Forms.ToolTipIcon.Error);
        }
        finally
        {
            SetSyncing(false);
        }
    }

    private void ShowBalloon(string title, string message, Forms.ToolTipIcon icon)
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(4000, title, message, icon);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _singleClickTimer.Stop();
        CloseMiniPanel();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _normalIcon.Dispose();
        _attentionIcon.Dispose();
    }

    private static Icon CreateIcon(bool attention)
    {
        using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);
        // 与应用图标同款：C2 品牌标（ink 圆角方块 + 白「工」几何笔画，小尺寸不糊）
        using var body = new SolidBrush(Color.FromArgb(25, 26, 27));
        using var stroke = new SolidBrush(Color.White);
        using var pen = new Pen(stroke, 3.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        FillRoundRect(graphics, body, 1, 1, 30, 30, 8);
        graphics.DrawLine(pen, 8.5f, 9.5f, 23.5f, 9.5f);   // 上横
        graphics.DrawLine(pen, 16f, 9.5f, 16f, 22.5f);     // 中竖
        graphics.DrawLine(pen, 8.5f, 22.5f, 23.5f, 22.5f); // 下横
        if (attention)
        {
            using var red = new SolidBrush(Color.FromArgb(192, 57, 47));
            using var outline = new Pen(Color.White, 1.6f);
            graphics.FillEllipse(red, 21, 1, 10, 10);
            graphics.DrawEllipse(outline, 21, 1, 10, 10);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static void FillRoundRect(Graphics g, Brush brush, float x, float y, float w, float h, float r)
    {
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
