using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>工程进度页的 Blazor 接缝；宿主未初始化即明确抛错（CR-097 起旧 WPF 弹窗已拆除），ConfirmDelete/PickYearlyPlanJson 仍走 WPF。</summary>
public sealed class BlazorProgressPageInteraction : IProgressPageInteraction
{
    private readonly IProgressPageInteraction _fallback;

    public BlazorProgressPageInteraction(IProgressPageInteraction fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        _fallback = fallback;
    }

    public bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new ProgressNodeEditDialogViewModel(
            writer,
            result => dialogHost.Complete(result),
            node);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ConfirmDelete(ProgressNode node) => _fallback.ConfirmDelete(node);

    public bool ConfirmYearlyPlanReplace(ProgressImportImpact impact)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new ProgressImportConfirmViewModel(impact);
        return dialogHost.ShowModal(viewModel);
    }

    public string? PickYearlyPlanJson() => _fallback.PickYearlyPlanJson();

    public void ShowImportResult(ProgressImportResult result)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        _ = dialogHost.ShowModal(result);
    }
}
