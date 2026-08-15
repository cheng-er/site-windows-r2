using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>CR-B7：仅将闭环弹窗切到 Blazor，其余交互继续使用 WPF fallback。</summary>
public sealed class BlazorAppInteraction : IAppInteraction
{
    private readonly IAppInteraction _fallback;

    public BlazorAppInteraction(IAppInteraction fallback)
    {
        _fallback = fallback;
    }

    public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ShowNewItem(host, presetType, prefill);

        var viewModel = new NewItemDialogViewModel(
            host, result => dialogHost.Complete(result), prefill);
        if (presetType is not null) viewModel.SelectedType = presetType;
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new CloseItemDialogViewModel(host, card, result => dialogHost.Complete(result), mode);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new CompletionPanelViewModel(
            host, card, result => dialogHost.Complete(result), suggestion);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new CompletionPanelViewModel(
            host, card, result => dialogHost.Complete(result), null, "编辑事项");
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ShowPromoteItem(host, card);

        var viewModel = new PromoteDialogViewModel(
            host, card, result => dialogHost.Complete(result));
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new PostponeDialogViewModel(
            host, card, result => dialogHost.Complete(result));
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowAuditLog(IAuditLogStore store, IWriteHost host)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ShowAuditLog(store, host);

        var viewModel = new AuditLogViewModel(store, host);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host)
    {
        var dialogHost = BlazorDialogHost.Current;
        if (dialogHost is null) return _fallback.ShowWebDavConfig(service, host);

        var viewModel = new WebDavConfigViewModel(service, host);
        return dialogHost.ShowModal(viewModel);
    }

    public bool Confirm(string message, string caption = "确认") => _fallback.Confirm(message, caption);

    public void Alert(string title, string message) => _fallback.Alert(title, message);
}
