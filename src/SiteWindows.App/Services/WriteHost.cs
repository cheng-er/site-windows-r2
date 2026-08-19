using SiteWindows.Core.Contracts;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Models;
using System.Windows.Input;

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

    /// <summary>O2：单条事项写后按受影响切片刷新（脏页），不做整站重查。</summary>
    Task RefreshAfterItemWriteAsync(SiteItem written);

    /// <summary>O2：批量事项写后按受影响切片刷新。</summary>
    Task RefreshAfterItemWritesAsync(IReadOnlyList<SiteItem> written);

    /// <summary>主窗顶栏/工作台同步卡共用的立即同步命令。</summary>
    ICommand SyncNowCommand { get; }

    /// <summary>正常闭环被 CR-009 清单硬拦时，打开卷宗并透出 Core 的拒绝文案。</summary>
    Task OpenDossierWithChecklistGuardAsync(ItemCardViewModel card, int incompleteCount);

    /// <summary>
    /// CR-B10（对标 To Do 的列表底部输入行）：一行文字直接建一条，回车即走，不开弹窗。
    /// <para>
    /// 只支持"一行字就够"的类型：待办（WORK_TASK）与记录（WORK_NOTE）。
    /// 现场问题不走这里 —— Core 的 <c>issue.category 必填</c> 是契约，
    /// 一行文字建不出一条合法问题，那条仍开弹窗选分类。
    /// </para>
    /// <para>
    /// <paramref name="dueToday"/> 只有今日页传 true：那一页只渲染逾期 / 今天到期两组，
    /// 不带截止的新建条目一条都不落在页面上，用户会以为东西没建成。
    /// </para>
    /// </summary>
    Task QuickCreateAsync(string canonicalType, string text, bool dueToday = false);

    /// <summary>写成功右下角轻提示回执（01 U10 通用底线）。</summary>
    void ShowToast(string message);

    /// <summary>Nit 10：主窗断流红条同源文案（空=无断流）；工作台同步卡不再硬编码 W2 占位。</summary>
    string SyncOutageWarning { get; }

    /// <summary>当前 AI 配置是否完整；仅状态，不暴露密钥或客户端实例。</summary>
    bool IsAiConfigured { get; }

    /// <summary>以下 W4 能力均为只读建议，调用本身不得写事项库。</summary>
    Task<AiPrefillSuggestion> PrefillAsync(string text, CancellationToken cancellationToken = default);
    Task<AiSniffSuggestion> SniffAsync(string text, CancellationToken cancellationToken = default);
    Task<AiReviewSuggestion> ReviewAsync(string summary, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AiRecurrenceSuggestion>> SuggestRecurrenceAsync(
        IReadOnlyList<RecentTaskSummary> recentTasks,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ObligationSuggestion>> ScanObligationsAsync(
        IReadOnlyList<DailyTextInput> texts,
        CancellationToken cancellationToken = default);

    /// <summary>打开仅预填、不自动提交的新建弹窗。</summary>
    void OpenNewItem(NewItemPrefill? prefill = null);

    bool AreObligationsIgnoredToday { get; }
    void IgnoreObligationsToday();
}

/// <summary>工作台疑似待办采纳后的新建弹窗预填值；落库仍由用户点击“创建”。</summary>
public sealed record NewItemPrefill(
    string Text,
    string ItemType = "task",
    string DueAt = "",
    string RemindAt = "",
    string SiteArea = "",
    string LinkedNode = "",
    string NextAction = "",
    string CanonicalType = "");
