using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Tests;

/// <summary>
/// CR-098（设计\97）：事项页 = 待办 + 问题库合成一页。
/// 这里只钉"模式取值规范化"——非法值必须落回任务侧，否则 <c>ItemsLive</c> 会渲染不出任何一侧。
/// 两侧的计数与过滤由 <see cref="CanonicalItemUiTests"/>（待办不含现场问题）与真机探针覆盖；
/// <see cref="MainViewModel"/> 要开库、测试里造不出来，故 SelectPage 的旧键映射不在此处覆盖。
/// </summary>
[TestClass]
public sealed class ItemsHubTests
{
    [TestMethod]
    public void RequestedMode_DefaultsToTasks_AndNormalizesUnknown()
    {
        // 本测试只触碰 RequestedMode，不碰两个子 VM，故不需要 IWriteHost。
        var hub = new ItemsHubViewModel(null!, null!);

        Assert.AreEqual(ItemsHubViewModel.ModeTasks, hub.RequestedMode, "默认停在任务侧。");

        hub.RequestedMode = ItemsHubViewModel.ModeIssues;
        Assert.AreEqual(ItemsHubViewModel.ModeIssues, hub.RequestedMode);

        hub.RequestedMode = "whatever";
        Assert.AreEqual(
            ItemsHubViewModel.ModeTasks,
            hub.RequestedMode,
            "非法值必须落回任务侧，不能留下渲染不出任何一侧的模式。");
    }
}
