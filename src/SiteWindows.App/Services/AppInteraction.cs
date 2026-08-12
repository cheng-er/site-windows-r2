using System.Windows;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Views;
using SiteWindows.App.Views.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// R6：桌面交互唯一接缝。页面 VM 不再直接引用 Views 静态对话框或 MessageBox ——
/// 新建/闭环/补全/升格/推迟/审计/WebDAV/确认/告警全部经此注入；
/// 默认实例 AppInteraction.Current 可在测试中替换（合同扫描保证 VM 内零 MessageBox、零 Views 引用）。
/// </summary>
public interface IAppInteraction
{
    bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null);
    bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal);
    bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null);
    bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card);
    bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card);
    bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card);
    bool ShowAuditLog(IAuditLogStore store, IWriteHost host);
    bool ShowWebDavConfig(SyncConfigService service, IWriteHost host);
    bool Confirm(string message, string caption = "确认");
    void Alert(string title, string message);
}

public sealed class AppInteraction : IAppInteraction
{
    public static IAppInteraction Current { get; set; } = new AppInteraction();

    public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null) =>
        NewItemDialog.Show(host, presetType, prefill);

    public bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal) =>
        CloseItemDialog.Show(host, card, mode);

    public bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null) =>
        CompleteItemDialog.Show(host, card, suggestion);

    public bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card) =>
        CompleteItemDialog.ShowEdit(host, card);

    public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card) =>
        PromoteDialog.Show(host, card);

    public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card) =>
        PostponeDialog.Show(host, card);

    public bool ShowAuditLog(IAuditLogStore store, IWriteHost host) =>
        AuditLogDialog.Show(store, host);

    public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host) =>
        WebDavConfigDialog.Show(service, host);

    public bool Confirm(string message, string caption = "确认") =>
        MessageBox.Show(message, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public void Alert(string title, string message) =>
        PlaceholderWindow.Show(title, message);
}
