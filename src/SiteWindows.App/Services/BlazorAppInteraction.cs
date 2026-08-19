using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>CR-B7：弹窗一律经 Blazor 承载；宿主未初始化即明确抛错（CR-097 起旧 WPF 弹窗已拆除），Confirm/Alert 仍走 WPF。</summary>
public sealed class BlazorAppInteraction : IAppInteraction
{
    private readonly IAppInteraction _fallback;

    public BlazorAppInteraction(IAppInteraction fallback)
    {
        _fallback = fallback;
    }

    public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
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
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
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
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new AuditLogViewModel(store, host);
        return dialogHost.ShowModal(viewModel);
    }

    public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host)
    {
        var dialogHost = BlazorDialogHost.Current
            ?? throw new InvalidOperationException("Blazor 对话框宿主尚未初始化。");
        var viewModel = new WebDavConfigViewModel(service, host);
        return dialogHost.ShowModal(viewModel);
    }

    public bool Confirm(string message, string caption = "确认") => _fallback.Confirm(message, caption);

    public void Alert(string title, string message) => _fallback.Alert(title, message);

    public IReadOnlyList<string> PickFiles() => _fallback.PickFiles();
}
