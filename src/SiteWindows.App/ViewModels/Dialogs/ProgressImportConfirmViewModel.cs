using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>CR-097A：原随旧 WPF 确认弹窗的代码隐藏文件声明，该文件已拆除，本类迁至 VM 层，类体未改。</summary>
public sealed class ProgressImportConfirmViewModel
{
    public ProgressImportConfirmViewModel(ProgressImportImpact impact)
    {
        ExistingNodeCount = impact.ExistingNodeCount;
        IncomingNodeCount = impact.IncomingNodeCount;
        RemovedReferencedNodes = impact.RemovedReferencedNodes;
        RemovedLinksText = impact.RemovedReferencedNodes.Count == 0
            ? "未发现仍被事项引用的已移除节点。"
            : string.Join(Environment.NewLine, impact.RemovedReferencedNodes.Select(node =>
                $"{node.NodeId}（{node.Title}）：{string.Join(", ", node.ReferencingItemIds)}"));
    }

    public int ExistingNodeCount { get; }
    public int IncomingNodeCount { get; }
    public IReadOnlyList<ProgressImportLinkImpact> RemovedReferencedNodes { get; }
    public string RemovedLinksText { get; }
}
