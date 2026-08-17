namespace SiteWindows.App.ViewModels;

/// <summary>
/// CR-098（设计\97）：「事项」页 = 待办 + 问题库合成一页，左侧切 任务 / 问题。
/// 本类只是两个既有页面 VM 的容器 + 一个"进入时预选哪边"的提示；不重写任何列表逻辑。
/// 切换本身是导航（裁定 2：per-circuit），由 <c>ItemsLive</c> 各自持有，不放在这里。
/// </summary>
public sealed class ItemsHubViewModel : ViewModelBase
{
    public const string ModeTasks = "tasks";
    public const string ModeIssues = "issues";

    public ItemsHubViewModel(TodoViewModel todo, IssuesViewModel issues)
    {
        Todo = todo;
        Issues = issues;
    }

    public TodoViewModel Todo { get; }
    public IssuesViewModel Issues { get; }

    private string _requestedMode = ModeTasks;
    /// <summary>
    /// 桌面从卡片"到所在页"进来时按类型预选。只是初值提示：组件在 <c>OnInitialized</c> 读一次，
    /// 之后各电路自己切，不再受此影响。
    /// </summary>
    public string RequestedMode
    {
        get => _requestedMode;
        set => Set(ref _requestedMode, value == ModeIssues ? ModeIssues : ModeTasks);
    }
}
