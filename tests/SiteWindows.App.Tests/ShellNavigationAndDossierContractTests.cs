using System.IO;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Tests;

/// <summary>
/// CR-B9（接 CR-B8 验收 §三 / §四，见 <c>docs\验收记录\CR-B8-设计方验收.md</c>）。
/// 两条 P1 都是"通知没到"型缺陷，编译永远不报，靠这里钉住。
/// </summary>
[TestClass]
public sealed class ShellNavigationAndDossierContractTests
{
    /// <summary>
    /// P1-1：问题 / 待办共用同一个 <see cref="ItemsHubViewModel"/> 实例，切页时 <c>CurrentPage</c> 引用不变。
    /// 外壳的页头 wash 由 <c>AppShell.PageClass</c> 现算，只要这一跳不发通知，wash 就卡在上一页。
    /// 这里用两个键指向同一实例的等价形状（对同一个 key 连切两次）证明"切页 = 必发一次 CurrentPage"。
    /// </summary>
    [TestMethod]
    public void SelectPage_AlwaysRaisesCurrentPage_EvenWhenThePageInstanceIsUnchanged()
    {
        // 与主窗冒烟同一条纪律：绝不解析到真库，构造期零 SQLite 句柄。
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "cr-b9-shell-nav-missing.db"));

        WpfTestHost.Run(() =>
        {
            var application = System.Windows.Application.Current
                ?? throw new InvalidOperationException("共享 WPF 宿主必须已创建 Application.Current。");
            var added = EnsureIcons(application);
            try
            {
                var app = new MainViewModel();
                var raised = 0;
                app.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainViewModel.CurrentPage)) raised++;
                };

                // 初始化前 _pages 只有两张占位页；"设置"就够证明同实例这一跳。
                app.SelectPage("settings");
                var first = app.CurrentPage;
                Assert.IsNotNull(first, "第一次切页必须选中一张页面。");
                Assert.AreEqual(1, raised, "第一次切页必须通知一次。");

                app.SelectPage("settings");
                Assert.AreSame(first, app.CurrentPage, "同一个键仍是同一张页面实例——本用例要的就是这个前提。");
                Assert.AreEqual(2, raised,
                    "页面实例没变也必须再通知一次：外壳靠这次通知重算 page-issues / page-tasks 的页头 wash。");
            }
            finally
            {
                foreach (var key in added) application.Resources.Remove(key);
            }
        });
    }

    /// <summary>
    /// P1-1 的另一半：别再退回"靠 PageTitle 变了顺带通知"。
    /// CR-B8 删掉顶栏后 PageTitle 已无界面消费，删它是随时可能发生的清理动作。
    /// </summary>
    [TestMethod]
    public void ShowPage_RaisesCurrentPageExplicitly_AndDoesNotLeanOnPageTitle()
    {
        var source = ReadSource("src", "SiteWindows.App", "ViewModels", "MainViewModel.cs");
        var showPage = Slice(source, "private void ShowPage(string key)");

        StringAssert.Contains(showPage, "ReferenceEquals(CurrentPage, page)",
            "ShowPage 必须自己判断"
            + "页面实例是否没变。");
        StringAssert.Contains(showPage, "Raise(nameof(CurrentPage))",
            "同实例这一跳必须显式补一次 CurrentPage 通知。");
    }

    /// <summary>
    /// P1-2：卷宗抽屉是"边创建边被灌数据"的组件 —— <c>OpenDossier</c> 先 <c>IsDrawerOpen = true</c>
    /// （在应用线程上同步渲染出本组件），紧接着就 <c>LoadAsync</c>。订阅若投递到队列里，
    /// 那一串 PropertyChanged / CollectionChanged 全部发生在订阅之前，卷宗永远停在「正在载入卷宗…」。
    /// </summary>
    [TestMethod]
    public void DossierLive_SubscribesInline_NotThroughThePostQueue()
    {
        var source = ReadSource("src", "SiteWindows.App", "Ui", "DossierLive.razor");

        StringAssert.Contains(source, "protected override void OnInitialized() => AppThread.RunOrPost(HookAll);",
            "DossierLive 必须就地订阅；改回 AppThread.Post 会重新丢掉首次载入的全部通知。");
        Assert.IsFalse(source.Contains("OnInitialized() => AppThread.Post(", StringComparison.Ordinal),
            "OnInitialized 不得再用 Post 订阅。");
    }

    /// <summary>六张 wash 一页一张，且 <c>PageClass</c> 六个分支齐全——少一支就会落到兜底的今日晨景。</summary>
    [TestMethod]
    public void EveryPageKeepsItsOwnWash()
    {
        var shell = ReadSource("src", "SiteWindows.App", "Ui", "AppShell.razor");
        foreach (var cls in new[] { "page-workbench", "page-records", "page-issues", "page-tasks", "page-progress", "page-settings" })
            StringAssert.Contains(shell, cls, $"AppShell.PageClass 缺 {cls} 分支。");

        var css = ReadSource("src", "SiteWindows.App", "wwwroot", "css", "app.css");
        var washes = new[]
        {
            ("page-workbench", "scene-dawn.jpg"),
            ("page-issues", "wash-issues.jpg"),
            ("page-tasks", "wash-tasks.jpg"),
            ("page-records", "wash-records.jpg"),
            ("page-progress", "wash-progress.jpg"),
            ("page-settings", "wash-settings.jpg"),
        };
        foreach (var (cls, file) in washes)
        {
            StringAssert.Contains(css, $".main.{cls}{{background-image:url('/images/washes/{file}')",
                $"{cls} 必须铺自己的那张 wash。");
            var path = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "wwwroot", "images", "washes", file);
            Assert.IsTrue(File.Exists(path), $"壁纸缺文件：{file}");
        }
    }

    /// <summary>
    /// §四-5：金标（<c>设计\105</c>）的页头是深墨。六张 wash 都是浅色水彩，
    /// 白字在记录的亚麻底上几乎读不出来；只有深色主题压了黑遮罩之后才该翻成浅字。
    /// </summary>
    [TestMethod]
    public void HeroInkIsDarkOnTheWash_AndOnlyFlipsInDarkTheme()
    {
        var css = ReadSource("src", "SiteWindows.App", "wwwroot", "css", "app.css");

        Assert.IsFalse(css.Contains(".main .hero{position:relative;z-index:1;flex:none;min-height:140px;padding:28px 40px 30px;color:#fff", StringComparison.Ordinal),
            "页头不得再一律白字。");
        StringAssert.Contains(css, "color:#1B1B1B", "浅色页头用金标的 #1B1B1B。");
        StringAssert.Contains(css, ".main.dark .hero{color:", "深色主题必须单独给页头一套浅字。");
    }

    /// <summary>
    /// §四-7：远程电路自己知道点了哪一栏，必须把导航意图作为参数传进页面。
    /// 走 <c>Hub.RequestedMode</c> 时，赋值是 <c>AppThread.Post</c> 过去的，而组件按新 key 立刻重建，
    /// 重建常常早于赋值到达 —— 点「问题」会渲染出待办。
    /// </summary>
    [TestMethod]
    public void RemoteShellPassesItsOwnNavigationIntentIntoTheItemsPage()
    {
        var web = ReadSource("src", "SiteWindows.App", "Ui", "WebShell.razor");
        StringAssert.Contains(web, "<ItemsLive @key=\"_pageKey\" Mode=\"_pageKey\" />",
            "远程壳必须把 _pageKey 直接传给 ItemsLive。");

        var items = ReadSource("src", "SiteWindows.App", "Ui", "ItemsLive.razor");
        StringAssert.Contains(items, "[Parameter] public string? Mode { get; set; }");
        StringAssert.Contains(items, "_mode = Mode ?? Hub?.RequestedMode ?? ItemsHubViewModel.ModeTasks;",
            "有参数用参数，没有（桌面）才回落到 Hub 预选。");
    }

    // ── 支撑 ──

    /// <summary>
    /// <see cref="MainViewModel"/> 的构造要用 <c>FindResource</c> 取六个导航图标。
    /// 本用例不测图标，塞几何占位即可；返回自己塞进去的键，测完原样撤掉。
    /// </summary>
    private static IReadOnlyList<string> EnsureIcons(System.Windows.Application application)
    {
        var added = new List<string>();
        foreach (var key in new[] { "IconHome", "IconIssue", "IconTodo", "IconNote", "IconProgress", "IconSettings" })
        {
            if (application.TryFindResource(key) is System.Windows.Media.Geometry) continue;
            application.Resources[key] = System.Windows.Media.Geometry.Parse("M0,0 L1,1");
            added.Add(key);
        }
        return added;
    }

    private static string Slice(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, $"找不到 {signature}");
        var brace = source.IndexOf('{', start);
        Assert.IsTrue(brace > start, $"{signature} 没有方法体");
        var depth = 0;
        for (var i = brace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[start..(i + 1)];
        }
        Assert.Fail($"{signature} 的方法体没有闭合");
        return "";
    }

    private static string ReadSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepositoryRoot() }.Concat(parts).ToArray()));

    private static string RepositoryRoot()
    {
        foreach (var attribute in typeof(ShellNavigationAndDossierContractTests).Assembly
                     .GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, "RepositoryRoot", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(attribute.Value)
                && File.Exists(Path.Combine(attribute.Value, "src", "SiteWindows.App", "App.xaml")))
            {
                return attribute.Value;
            }
        }

        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "src", "SiteWindows.App", "App.xaml")))
                    return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate the SiteWindows repository root.");
    }
}
