using System.IO;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.App.Tests;

/// <summary>
/// CR-099（契约 v2，用户 2026-08-17 定版）：事项只有 <b>问题 / 待办 / 记录</b> 三类，
/// 「任务」是退役词。数据面已经由 <c>ContractDriftTests</c> 钉死，但界面文案没人守，
/// 于是 CR-B10 出包前一查，今日页的行内新建还写着「添加任务」、待办页页眉还叫「任务清单」、
/// 卷宗删除钮还叫「删除任务」（它服务三类，对问题和记录来说更是错上加错）。
///
/// <para>
/// 这条用登记制而不是"扫描时跳过注释"：注释里剩的那几处要么是历史说明（PromoteDialogViewModel
/// 记的就是这次改名本身），要么根本不是这个词义（AppThread 的「长任务」= Task、
/// MiniPanelWindow 的「任务栏」= taskbar）。逐条登记的代价是新增一处要来这里加一行，
/// 而那一行正是要逼人先回答一句：<b>这段字是给用户看的吗</b>。是，就换成「待办」或「事项」。
/// </para>
/// </summary>
[TestClass]
public sealed class RetiredVocabularyTests
{
    private const string Retired = "任务";

    /// <summary>相对 src\SiteWindows.App 的路径 → 允许出现该词的行数，以及为什么允许。</summary>
    private static readonly (string Path, int Lines, string Why)[] Registered =
    [
        ("Ui/AppThread.cs",                              1, "「对话框或长任务」——指 Task，不是事项类型"),
        ("Ui/IssuesLive.razor",                          2, "注释：CR-098 排版对标的历史说明"),
        ("ViewModels/Dialogs/CompletionPanelViewModel.cs", 1, "注释：CR-009 缺失口径的历史说明"),
        ("ViewModels/Dialogs/NewItemDialogViewModel.cs", 1, "文档注释：历史口径说明"),
        ("ViewModels/Dialogs/PromoteDialogViewModel.cs", 2, "注释记的正是「升格为任务」→「转为待办」这次改名"),
        ("ViewModels/ItemsHubViewModel.cs",              1, "注释：CR-098 左栏切换的历史说明"),
        ("ViewModels/RelayCommand.cs",                   1, "「任务在 try/catch 内等待」——指 Task"),
        ("ViewModels/TodoViewModel.cs",                  1, "注释：CR-098 左栏「任务 N」的历史说明"),
        ("Views/MiniPanelWindow.xaml.cs",                1, "「任务栏」= Windows taskbar"),
    ];

    [TestMethod]
    public void NoUnregisteredUseOfTheRetiredWordSurvivesInTheApp()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var allowed = Registered.ToDictionary(
            entry => entry.Path.Replace('/', Path.DirectorySeparatorChar),
            entry => entry.Lines,
            StringComparer.OrdinalIgnoreCase);

        var complaints = new List<string>();
        foreach (var path in SourceFiles(appDirectory))
        {
            var relative = Path.GetRelativePath(appDirectory, path);
            var hits = File.ReadLines(path)
                .Select((line, index) => (line, number: index + 1))
                .Where(entry => entry.line.Contains(Retired, StringComparison.Ordinal))
                .ToList();

            allowed.TryGetValue(relative, out var budget);
            if (hits.Count <= budget) continue;

            foreach (var (line, number) in hits.Skip(budget))
                complaints.Add($"{relative}:{number}  {line.Trim()}");
        }

        Assert.AreEqual(
            0,
            complaints.Count,
            $"「{Retired}」是 CR-099 退役词。给用户看的字改成「待办」（单一类型）或「事项」（泛指三类）；"
            + $"确属注释/别的词义就来 {nameof(RetiredVocabularyTests)}.{nameof(Registered)} 登记并写明理由。\n"
            + string.Join("\n", complaints));
    }

    /// <summary>登记表本身也会过期：某处注释被删掉后，这条会提醒把登记行一起收掉。</summary>
    [TestMethod]
    public void RegistrationTableHasNoStaleRows()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var stale = new List<string>();
        foreach (var (path, lines, _) in Registered)
        {
            var full = Path.Combine(appDirectory, path.Replace('/', Path.DirectorySeparatorChar));
            var actual = File.Exists(full)
                ? File.ReadLines(full).Count(line => line.Contains(Retired, StringComparison.Ordinal))
                : -1;
            if (actual != lines) stale.Add($"{path} 登记 {lines} 行，实际 {actual} 行");
        }

        Assert.AreEqual(0, stale.Count, "登记表与源码对不上：\n" + string.Join("\n", stale));
    }

    private static IEnumerable<string> SourceFiles(string appDirectory) =>
        new[] { "*.cs", "*.razor", "*.xaml" }
            .SelectMany(pattern => Directory.EnumerateFiles(appDirectory, pattern, SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string RepositoryRoot()
    {
        foreach (var attribute in typeof(RetiredVocabularyTests).Assembly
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

        throw new InvalidOperationException("找不到仓库根（应含 src\\SiteWindows.App\\App.xaml）。");
    }
}
