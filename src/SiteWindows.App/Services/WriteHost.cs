using SiteWindows.Core.Contracts;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Services;

/// <summary>
/// F3 写路径宿主：页面 VM 与弹窗共享的唯一写入口门面。
/// 实现方为 MainViewModel；写操作只经 Core 的 IItemWriter，严禁绕过接口直连 SQLite。
/// </summary>
public interface IWriteHost
{
    /// <summary>只读查询（刷新卷宗 / 行内就地更新用）。</summary>
    IQueryService Query { get; }

    /// <summary>B1 唯一写入入口。</summary>
    IItemWriter Writer { get; }

    /// <summary>写后整站刷新：计数角标 + 各页数据 + 打开的卷宗。</summary>
    Task RefreshAllAsync();

    /// <summary>写后刷新除待办页外的页面（待办行内写已就地更新，无需整页重载）。</summary>
    Task RefreshOthersAsync();

    /// <summary>正常闭环被 CR-009 清单硬拦时，打开卷宗并透出 Core 的拒绝文案。</summary>
    Task OpenDossierWithChecklistGuardAsync(ItemCardViewModel card, int incompleteCount);

    /// <summary>写成功右下角轻提示回执（01 U10 通用底线）。</summary>
    void ShowToast(string message);
}
