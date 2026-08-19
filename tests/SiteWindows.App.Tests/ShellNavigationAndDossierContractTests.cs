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

        StringAssert.Contains(source, "AppThread.RunOrPost(HookAll)",
            "DossierLive 必须就地订阅；改回 AppThread.Post 会重新丢掉首次载入的全部通知。");
        Assert.IsFalse(source.Contains("OnInitialized() => AppThread.Post(", StringComparison.Ordinal),
            "OnInitialized 不得再用 Post 订阅。");
        Assert.IsFalse(source.Contains("OnInitialized()\r\n    {\r\n        AppThread.Post(HookAll)", StringComparison.Ordinal),
            "OnInitialized 不得再用 Post 订阅。");
    }

    /// <summary>卷宗「添加步骤」必须在页内键入回车，不得再点开编辑弹窗。</summary>
    [TestMethod]
    public void DossierLive_AddsNextStepInline_WithoutOpeningEditDialog()
    {
        var source = ReadSource("src", "SiteWindows.App", "Ui", "DossierLive.razor");
        var css = ReadSource("src", "SiteWindows.App", "wwwroot", "css", "app.css");

        StringAssert.Contains(source, "td-add-input", "卷宗必须有页内添加步骤输入框。");
        StringAssert.Contains(source, "AddStepCommand", "回车必须走 AddStepCommand，不能走 EditCommand。");
        StringAssert.Contains(source, "OnAddKey", "回车提交必须在卷宗页内处理。");
        Assert.IsFalse(source.Contains("td-addstep\" @onclick", StringComparison.Ordinal),
            "添加步骤不得再点开编辑弹窗。");
        StringAssert.Contains(css, "grid-template-columns:22px minmax(0,1fr)",
            "标题、每一步、添加步骤必须共用同一左缘（22px 图标列）。");
        // CR-B10：色值已收进 --td-line（一屏一套灰阶），这里只钉"有分割线"这个契约，不再钉字面色。
        StringAssert.Contains(css, ".td-step{border-top:1px solid var(--td-line)}",
            "每一步上方必须有分割线。");
        StringAssert.Contains(source, "td-step-more", "每一步右侧必须有步骤选项三个点。");
        Assert.IsFalse(source.Contains("任务选项", StringComparison.Ordinal),
            "顶栏任务选项三个点已取消。");
        Assert.IsFalse(source.Contains("td-tile-hit\" @onclick=\"() => Exec(Vm.EditCommand)\"", StringComparison.Ordinal),
            "提醒我 / 添加文件不得再打开编辑弹窗。");
        Assert.IsFalse(source.Contains("td-note @(Vm.HasNote ? \"filled\" : null)\" @onclick=\"() => Exec(Vm.EditCommand)\"", StringComparison.Ordinal),
            "备注必须在卷宗页内编辑，不得打开编辑弹窗。");
        StringAssert.Contains(source, "td-note-input", "备注必须是页内输入。");
        StringAssert.Contains(source, "AddFilesCommand", "添加文件必须走系统选文件，不得开编辑弹窗。");
        StringAssert.Contains(source, "SetRemindPresetCommand", "提醒我必须是页内档位，不得开编辑弹窗。");
    }

    /// <summary>
    /// CR-B10：写后刷新的脏页集合里必须有待办页。
    ///
    /// <para>
    /// 老洞：<c>MarkItemWriteDirty</c> 只标 counts / workbench / stream（问题另判），从来没标过待办。
    /// TodoViewModel 自己的操作会就地 ApplyFilters，所以一直看不出来；但凡从外部写入
    /// （新建弹窗、列表底部行内新建、卷宗里改截止或优先级），待办列表就停在旧数据上，
    /// 要切页或等一次同步才更新。2026-08-18 用行内新建的功能探针撞出来。
    /// </para>
    /// </summary>
    [TestMethod]
    public void PostWriteRefresh_IncludesTheTodoPage()
    {
        var source = ReadSource("src", "SiteWindows.App", "ViewModels", "MainViewModel.cs");

        var mark = Slice(source, "private void MarkItemWriteDirty(SiteItem written)");
        StringAssert.Contains(mark, "_dirtyPages.Add(\"todo\")",
            "写后刷新必须把待办页也标脏。");

        var flush = Slice(source, "private async Task FlushDirtyPagesAsync()");
        StringAssert.Contains(flush, "_dirtyPages.Remove(\"todo\")",
            "标了脏就得真刷 —— FlushDirtyPagesAsync 必须消费 todo 这一项。");
        StringAssert.Contains(flush, "Todo.LoadAsync",
            "刷待办页就是重跑 Todo.LoadAsync。");
    }

    /// <summary>
    /// CR-B10 出包前自查：今日页的行内新建必须带「截止=今天」。
    ///
    /// <para>
    /// 今日页只渲染「已逾期」和「今天到期」两组。不带截止的新建条目一条都不落在本页 ——
    /// 敲完回车只看见一句 toast，东西像凭空消失了（其实躺在待办页）。To Do 的「我的一天」
    /// 加任务就是加进今天，这里等价。待办页与记录页反过来：不许传，那两页本就无所谓截止。
    /// </para>
    /// </summary>
    [TestMethod]
    public void InlineCreateOnTheWorkbenchLandsOnToday()
    {
        var main = Slice(
            ReadSource("src", "SiteWindows.App", "ViewModels", "MainViewModel.cs"),
            "public async Task QuickCreateAsync(string canonicalType, string text, bool dueToday = false)");
        StringAssert.Contains(main, "draft = draft with { DueAt =",
            "dueToday 必须真的落到草稿的 DueAt 上，否则今日页仍然看不见新建的条目。");

        var workbench = ReadSource("src", "SiteWindows.App", "Ui", "WorkbenchLive.razor");
        StringAssert.Contains(workbench, "dueToday: true",
            "今日页的行内新建必须带 dueToday: true。");

        foreach (var page in new[] { "TodoLive.razor", "RecordLive.razor" })
        {
            var source = ReadSource("src", "SiteWindows.App", "Ui", page);
            Assert.IsFalse(source.Contains("dueToday", StringComparison.Ordinal),
                $"{page} 不该给行内新建塞截止——只有今日页需要，其余页无截止是正常状态。");
        }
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
            Assert.IsTrue(
                css.Contains($".main.{cls}", StringComparison.Ordinal)
                && css.Contains($"url('/images/washes/{file}')", StringComparison.Ordinal),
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
