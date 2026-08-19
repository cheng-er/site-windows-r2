using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.App.Tests;

/// <summary>
/// CR-B10 ①（用户裁定②甲）：闭环必须过弹窗，不许有任何"点一下就静默 DONE"的路径。
///
/// <para>
/// 对标 Microsoft To Do 那一轮把「点圈 = 直接完成」搬了过来。形上像，神上正好相反：
/// To Do 的圈可逆（再点一下取消完成），而本产品的「已闭环」是终态 —— 全仓没有反向写路径，
/// 点错了没有后悔药；「闭环措施」又是要进日报与档案的一栏正文，静默掉等于把处理过程丢了。
/// </para>
///
/// <para>
/// 这是行为约定，编译不会报，所以在这里按源码钉住。七个入口（今日圈 / 待办圈 / 问题圈 /
/// 记录圈 / 卷宗底栏完成闭环 / 托盘完成 / 勾完最后一条下一步）当时是一次性全被改掉的。
/// </para>
/// </summary>
[TestClass]
public sealed class ClosureAlwaysGoesThroughDialogTests
{
    private static readonly string[] ClosurePathFiles =
    [
        "ViewModels/WorkbenchViewModel.cs",
        "ViewModels/TodoViewModel.cs",
        "ViewModels/IssuesViewModel.cs",
        "ViewModels/TimeStreamViewModel.cs",
        "ViewModels/DossierViewModel.cs",
        "ViewModels/MainViewModel.cs",
        "Services/WriteHost.cs",
    ];

    [TestMethod]
    public void NoSilentClosureHatchExistsAnywhereInTheApp()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var offenders = Directory
            .EnumerateFiles(appDirectory, "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(appDirectory, "*.razor", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("CloseQuietly", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(appDirectory, path))
            .ToList();

        Assert.AreEqual(
            0,
            offenders.Count,
            "不得再出现「静默闭环」通道（CloseQuietly*）：" + string.Join("、", offenders));
    }

    /// <summary>
    /// 每一条闭环入口都要能追到 <c>ShowCloseItem</c>。这条只保证"叫得到弹窗"，
    /// 拦未完成下一步、终止模式那些语义由各自的用例守。
    /// </summary>
    [TestMethod]
    public void EveryClosureEntryPointCallsTheClosureDialog()
    {
        foreach (var relative in ClosurePathFiles)
        {
            var path = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", relative.Replace('/', Path.DirectorySeparatorChar));
            var source = File.ReadAllText(path);
            if (relative.EndsWith("WriteHost.cs", StringComparison.Ordinal))
            {
                Assert.IsFalse(source.Contains("CloseQuietlyAsync", StringComparison.Ordinal),
                    "IWriteHost 上不得再挂静默闭环方法——留着它就是留着一把上了膛的枪。");
                continue;
            }

            StringAssert.Contains(source, "ShowCloseItem",
                $"{relative} 是闭环入口所在文件，必须经闭环弹窗。");
        }
    }

    /// <summary>
    /// 圈 / 完成按钮不得直接调 Core 的 <c>CloseAsync</c> —— 那是绕过弹窗的另一条等价捷径。
    ///
    /// <para>
    /// **唯一例外**：CR-100 的批量闭环（<c>TodoViewModel.BatchCloseAsync</c>）。它是设计方 2026-08-17
    /// 明确裁定的批量动作，自带「确认闭环选中的 N 条？」二次确认，且逐条走 Core 的闭环校验；
    /// 把它也拖进弹窗等于让人一条条点开，正是当初要解决的问题。所以这里只把它的方法体摘掉再检。
    /// </para>
    /// </summary>
    [TestMethod]
    public void SingleItemClosureNeverCallsCoreCloseDirectly()
    {
        var call = new Regex(@"Writer\.CloseAsync|_writer\.CloseAsync", RegexOptions.CultureInvariant);
        foreach (var relative in ClosurePathFiles)
        {
            if (relative.EndsWith("WriteHost.cs", StringComparison.Ordinal)) continue;
            var path = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", relative.Replace('/', Path.DirectorySeparatorChar));
            var source = File.ReadAllText(path);

            if (relative.EndsWith("TodoViewModel.cs", StringComparison.Ordinal))
            {
                var batch = Slice(source, "public async Task BatchCloseAsync()");
                StringAssert.Contains(batch, "AppInteraction.Current.Confirm",
                    "批量闭环必须保留二次确认，否则这条豁免不成立。");
                source = source.Replace(batch, "");
            }

            Assert.IsFalse(call.IsMatch(source),
                $"{relative} 不得直连 Core 的 CloseAsync；单条闭环一律经闭环弹窗。");
        }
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

    private static string RepositoryRoot()
    {
        foreach (var attribute in typeof(ClosureAlwaysGoesThroughDialogTests).Assembly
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
