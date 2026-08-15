using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.App.Views.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>工程进度页的 Blazor 接缝；宿主未起时安全回落到原生交互。</summary>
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
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ShowNodeEditor(writer, node);

        var viewModel = new ProgressNodeEditDialogViewModel(
            writer,
            result => dialogHost.Complete(result),
            node);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ConfirmDelete(ProgressNode node) => _fallback.ConfirmDelete(node);

    public bool ConfirmYearlyPlanReplace(ProgressImportImpact impact)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ConfirmYearlyPlanReplace(impact);

        var viewModel = new ProgressImportConfirmViewModel(impact);
        return dialogHost.ShowModal(viewModel);
    }

    public string? PickYearlyPlanJson() => _fallback.PickYearlyPlanJson();

    public void ShowImportResult(ProgressImportResult result)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null)
        {
            _fallback.ShowImportResult(result);
            return;
        }

        _ = dialogHost.ShowModal(result);
    }
}
