using System.Windows;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Views.Dialogs;

public partial class ProgressImportConfirmDialog
{
    public ProgressImportConfirmDialog(int existingNodeCount)
    {
        InitializeComponent();
        DataContext = new ProgressImportConfirmViewModel(existingNodeCount);
    }

    public ProgressImportConfirmDialog(ProgressImportImpact impact)
    {
        ArgumentNullException.ThrowIfNull(impact);
        InitializeComponent();
        DataContext = new ProgressImportConfirmViewModel(impact);
    }

    public static bool Show(int existingNodeCount)
    {
        var window = new ProgressImportConfirmDialog(existingNodeCount);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    public static bool Show(ProgressImportImpact impact)
    {
        var window = new ProgressImportConfirmDialog(impact);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Dismiss(false);

    private void OnConfirm(object sender, RoutedEventArgs e) => Dismiss(true);
}

public sealed class ProgressImportConfirmViewModel
{
    public ProgressImportConfirmViewModel(int existingNodeCount)
        : this(new ProgressImportImpact(existingNodeCount, 0, []))
    {
    }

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
