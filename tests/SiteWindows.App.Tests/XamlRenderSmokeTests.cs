using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Services;
using SiteWindows.App.Views;
using SiteWindows.App.Views.Dialogs;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class XamlRenderSmokeTests
{
    [TestMethod]
    public void AllPagesAndDialogs_RenderWithoutBindingErrors_InLightAndDarkPalettes()
    {
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                RenderAllSurfaces(bindingErrors, "light");
                ThemeService.Apply(ThemeService.Dark);
                RenderAllSurfaces(bindingErrors, "dark");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void MainWindow_RendersWithoutBindingErrors_UnderBothThemesAndSidebarPalettes()
    {
        // 主窗冒烟绝不能碰生产库：先把 AppEnvironment 指到不存在的临时路径，
        // InitializeAsync 走「库未找到」分支，全程零 SQLite 句柄。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr065-smoke-mainwindow-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.LegacyDatabasePath,
                    AppEnvironment.DatabasePath,
                    "主窗冒烟禁止解析到旧生产库路径。");
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "主窗冒烟禁止解析到新默认库路径。");
                foreach (var (theme, sidebarDark, expectedNav) in SidebarCombos())
                {
                    ThemeService.Apply(theme);
                    ThemeService.ApplySidebar(theme, sidebarDark);
                    application.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var nav = (SolidColorBrush)application.TryFindResource("NavBrush");
                    Assert.IsNotNull(nav, $"组合 {theme}/sidebar-{sidebarDark} 未解析 NavBrush。");
                    Assert.AreEqual(expectedNav, nav.Color,
                        $"组合 {theme}/sidebar-{(sidebarDark ? "dark" : "light")} 的 NavBrush 未按侧栏色板解析。");
                    RenderMainWindow();
                    bindingErrors.AssertNone($"{theme}/sidebar-{(sidebarDark ? "dark" : "light")}");
                }
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorWorkbenchPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B1：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // 测试项目假 IWriteHost 为另一测试类的 private nested type，不可复用；
        // DataContext 留空，Wire() 在无 BlazorWorkbenchViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b1-blazor-workbench-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B1 工作台冒烟禁止解析到生产库路径。");
                var page = new BlazorWorkbenchPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorWorkbenchPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorRecordPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B2：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // DataContext 留空，Wire() 在无 BlazorRecordViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b2-blazor-record-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B2 记录页冒烟禁止解析到生产库路径。");
                var page = new BlazorRecordPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorRecordPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorTodoPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B3：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // DataContext 留空，Wire() 在无 BlazorTodoViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b3-blazor-todo-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B3 待办页冒烟禁止解析到生产库路径。");
                var page = new BlazorTodoPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorTodoPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorIssuesPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B3：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // DataContext 留空，Wire() 在无 BlazorIssuesViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b3-blazor-issues-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B3 问题库冒烟禁止解析到生产库路径。");
                var page = new BlazorIssuesPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorIssuesPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorProgressPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B4：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // DataContext 留空，Wire() 在无 BlazorProgressViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b4-blazor-progress-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B4 进度页冒烟禁止解析到生产库路径。");
                var page = new BlazorProgressPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorProgressPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void BlazorSettingsPage_ConstructsAndAppliesTemplate_WithoutBindingErrors()
    {
        // B4：只断言控件构造与模板应用。无桌面环境不保证 WebView2 能载入网页内容。
        // DataContext 留空，Wire() 在无 BlazorSettingsViewModel 时直接返回。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b4-blazor-settings-missing.db"));
        WpfTestHost.Run(() =>
        {
            var application = CreateOrConfigureApplication();
            using var bindingErrors = new BindingErrorScope();
            try
            {
                Assert.AreNotEqual(
                    DatabasePathPolicy.DefaultDatabasePath,
                    AppEnvironment.DatabasePath,
                    "B4 设置页冒烟禁止解析到生产库路径。");
                var page = new BlazorSettingsPage();
                page.ApplyTemplate();
                page.Measure(new Size(1280, 720));
                page.Arrange(new Rect(0, 0, 1280, 720));
                bindingErrors.AssertNone("BlazorSettingsPage/construct-template");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    private static IEnumerable<(string Theme, bool SidebarDark, Color ExpectedNav)> SidebarCombos()
    {
        yield return (ThemeService.Light, true, Color.FromRgb(0x1E, 0x21, 0x26));
        yield return (ThemeService.Light, false, Color.FromRgb(0xF5, 0xF5, 0xF4));
        yield return (ThemeService.Dark, true, Color.FromRgb(0x1E, 0x21, 0x26));
        yield return (ThemeService.Dark, false, Color.FromRgb(0x1E, 0x21, 0x26));
    }

    private static void RenderAllSurfaces(BindingErrorScope bindingErrors, string theme)
    {
        foreach (var (name, factory) in PageFactories())
        {
            RenderPage(factory());
            bindingErrors.AssertNone($"{theme}/{name}");
        }

        foreach (var (name, factory) in WindowFactories())
        {
            RenderWindow(factory());
            bindingErrors.AssertNone($"{theme}/{name}");
        }
    }

    private static Application CreateOrConfigureApplication()
    {
        var application = Application.Current;
        if (application is null) throw new InvalidOperationException("The shared WPF test host must create Application.Current.");
        ClearThemeResources(application);
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/ThemePalette.Light.xaml"),
        });
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/SidebarPalette.Dark.xaml"),
        });
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/C2Theme.xaml"),
        });
        return application;
    }

    private static void ClearThemeResources(Application application)
    {
        for (var index = application.Resources.MergedDictionaries.Count - 1; index >= 0; index--)
        {
            if (application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("ThemePalette.", StringComparison.OrdinalIgnoreCase) == true ||
                application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("SidebarPalette.", StringComparison.OrdinalIgnoreCase) == true ||
                application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("C2Theme.xaml", StringComparison.OrdinalIgnoreCase) == true)
                application.Resources.MergedDictionaries.RemoveAt(index);
        }
    }

    /*
     * A WPF AppDomain permits one Application instance.  Light and dark render
     * coverage deliberately run through the same instance so palette switching
     * also exercises live DynamicResource replacement.
     */

    private static IEnumerable<(string Name, Func<FrameworkElement> Factory)> PageFactories()
    {
        yield return (nameof(DossierDrawer), () => new DossierDrawer());
        yield return (nameof(IssuesPage), () => new IssuesPage());
        yield return (nameof(PlaceholderPage), () => new PlaceholderPage());
        yield return (nameof(ProgressPage), () => new ProgressPage());
        yield return (nameof(SettingsPage), () => new SettingsPage
        {
            DataContext = new SettingsSmokeViewModel(),
        });
        yield return (nameof(TimeStreamPage), () => new TimeStreamPage());
        yield return (nameof(TodoPage), () => new TodoPage());
        yield return (nameof(WorkbenchPage), () => new WorkbenchPage());
        yield return (nameof(CompletionPanelView), () => new CompletionPanelView());
        yield return (nameof(NextStepsEditor), () => new NextStepsEditor());
    }

    private static IEnumerable<(string Name, Func<Window> Factory)> WindowFactories()
    {
        yield return (nameof(MiniPanelWindow), () => new MiniPanelWindow(
            [new MiniPanelEntry("item-1", "任务", "渲染冒烟", "12:00", true)],
            _ => Task.CompletedTask,
            () => { }));
        yield return (nameof(PlaceholderWindow), () => new PlaceholderWindow("占位弹窗", "渲染冒烟"));
        yield return (nameof(AuditLogDialog), () => new AuditLogDialog());
        yield return (nameof(CloseItemDialog), () => new CloseItemDialog());
        yield return (nameof(CompleteItemDialog), () => new CompleteItemDialog());
        yield return (nameof(NewItemDialog), () => new NewItemDialog());
        yield return (nameof(PostponeDialog), () => new PostponeDialog());
        yield return (nameof(ProgressImportConfirmDialog), () => new ProgressImportConfirmDialog(
            new ProgressImportImpact(34, 157, Array.Empty<ProgressImportLinkImpact>())));
        yield return (nameof(ProgressImportResultDialog), () => new ProgressImportResultDialog
        {
            DataContext = new ProgressImportResult { Cleared = 34, Loaded = 157 },
        });
        yield return (nameof(ProgressNodeEditDialog), () => new ProgressNodeEditDialog());
        yield return (nameof(PromoteDialog), () => new PromoteDialog());
        yield return (nameof(RecurrenceDialog), () => new RecurrenceDialog());
        yield return (nameof(WebDavConfigDialog), () => new WebDavConfigDialog());
    }

    private static void RenderPage(FrameworkElement content)
    {
        var window = new Window
        {
            Width = 1280,
            Height = 900,
            Content = new Border
            {
                Background = (Brush)Application.Current.Resources["CanvasBrush"],
                Child = content,
            },
        };
        try
        {
            window.Show();
            PumpLayout(window);
            if (FindVisualChild<ScrollViewer>(content) is { } scroller)
            {
                scroller.ScrollToEnd();
                PumpLayout(window);
                scroller.ScrollToHome();
                PumpLayout(window);
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void RenderWindow(Window window)
    {
        try
        {
            if (window is DialogWindow)
            {
                window.WindowState = WindowState.Normal;
                window.Width = 960;
                window.Height = 720;
            }
            window.Show();
            PumpLayout(window);
        }
        finally
        {
            window.Close();
        }
    }

    private static void RenderMainWindow()
    {
        // 主窗的 OnClosing 会经 App.Current（强转真实 App 类）走托盘隐藏/退出；
        // 测试宿主只有裸 Application，Close() 会 InvalidCast 击穿进程，故用 Hide() 收尾。
        var window = new MainWindow();
        try
        {
            window.Show();
            PumpLayout(window);
            if (FindVisualChild<ScrollViewer>(window) is { } scroller)
            {
                scroller.ScrollToEnd();
                PumpLayout(window);
                scroller.ScrollToHome();
                PumpLayout(window);
            }
        }
        finally
        {
            window.Hide();
        }
    }

    private static void PumpLayout(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private sealed class BindingErrorScope : IDisposable
    {
        private readonly TraceSource _source = PresentationTraceSources.DataBindingSource;
        private readonly SourceLevels _previousLevel;
        private readonly BindingErrorListener _listener = new();

        public BindingErrorScope()
        {
            _previousLevel = _source.Switch.Level;
            _source.Switch.Level = SourceLevels.Error;
            _source.Listeners.Add(_listener);
        }

        public void AssertNone(string surface)
        {
            _source.Flush();
            if (_listener.Errors.Count > 0)
                Assert.Fail($"{surface} emitted WPF binding errors:{Environment.NewLine}{string.Join(Environment.NewLine, _listener.Errors)}");
            _listener.Errors.Clear();
        }

        public void Dispose()
        {
            _source.Listeners.Remove(_listener);
            _source.Switch.Level = _previousLevel;
        }
    }

    private sealed class BindingErrorListener : TraceListener
    {
        public List<string> Errors { get; } = [];

        public override void Write(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message);
        }

        public override void WriteLine(string? message) => Write(message);
    }

    private sealed class SettingsSmokeViewModel
    {
        public string SyncConfigurationText => "隔离配置";
        public string SyncStateText => "同步正常";
        public string LastSyncText => "2026-08-10 12:00:00";
        public string SyncAgeText => "刚刚";
        public string SyncCountText => "上行 1 · 下行 2";
        public string SyncFailureText => "无";
        public string SyncHistoryText => "最近同步成功";
        public bool CanSync => true;
        public object? SyncNowCommand => null;
        public object? OpenWebDavConfigCommand => null;
        public string AiBaseUrl { get; set; } = "";
        public string AiModel { get; set; } = "";
        public string AiKeyPlaceholder => "未配置";
        public string AiStateText => "AI 未配置";
        public bool IsAiIdle => true;
        public RecurrenceSmokeViewModel Recurrence { get; } = new();
        public bool MultiEndpointEnabled { get; set; } = true;
        public bool PeerSectionActive => true;
        public string DeviceId { get; private set; } = "pc-office";
        public string PeerRemark { get; set; } = "办公室主机";
        public string PeerRole { get; set; } = "primary";
        public object? ExchangePeerCommand => null;
        public string PeerStatusText => "已合并 1 个对端";
        public ObservableCollection<PeerStatusRowViewModel> PeerSummaries { get; } =
        [
            new("pc-home", "2026-08-10 12:00:00", 3, 1, "合并完成"),
        ];
        public bool IsAutoStartEnabled { get; set; }
        public string AutoStartStateText => "未启用";
        public bool ExitOnClose { get; set; }
        public bool IsDarkTheme { get; set; }
        public string BackupStateText => "最近 2026-08-10 12:00:00";
        public object? BackupNowCommand => null;
        public object? OpenAuditLogCommand => null;
        public string SystemMessage => "";
        public string SchemaVersionText => "1.8";
        public string DatabasePathText => @"D:\site-console\data\console.db";
        public string LastBackupText => "2026-08-10 12:00:00 · 共 3 份";
        public string LastSettlementText => "2026-08-10";
        public string TimeSemanticsText => "计划日期按站点 +08 自然日显示；提醒时刻为 +08 时间点。";
        public string ReminderDiagnosticsText => "无";
        public string DiagnosticLogPath => @"C:\Users\site\AppData\Local\SiteWindows\logs\diagnostic.log";
    }

    private sealed class RecurrenceSmokeViewModel
    {
        public bool HasSuggestion => false;
        public string SuggestionSourceLabel => "";
        public string SuggestionText => "";
        public object? NewCommand => null;
        public object? IgnoreSuggestionCommand => null;
        public object? AcceptSuggestionCommand => null;
        public ObservableCollection<RecurrenceSmokeRow> Rows { get; } =
        [
            new(),
        ];
    }

    private sealed class RecurrenceSmokeRow
    {
        public string Name => "每周巡检";
        public string RhythmText => "每周";
        public string LeadText => "提前 1 天";
        public string NextDueText => "2026-08-11";
        public bool IsEnabled => true;
        public string EnabledText => "启用";
        public object? ToggleCommand => null;
        public object? EditCommand => null;
        public object? DeleteCommand => null;
    }
}
