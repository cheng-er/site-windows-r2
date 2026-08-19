using System.Windows;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Views;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// R6：桌面交互唯一接缝。CR-097 后本类只提供 Confirm（MessageBox）与 Alert（PlaceholderWindow）——
/// 弹窗一律由 Blazor 承载（BlazorAppInteraction），旧 WPF 弹窗已拆除。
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

    /// <summary>系统文件选择框（对标 To Do Add file），取消则空列表。</summary>
    IReadOnlyList<string> PickFiles();
}

public sealed class AppInteraction : IAppInteraction
{
    public static IAppInteraction Current { get; set; } = new AppInteraction();

    public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowAuditLog(IAuditLogStore store, IWriteHost host) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host) =>
        throw new InvalidOperationException("旧 WPF 弹窗已于 CR-097 拆除；弹窗一律经 BlazorAppInteraction。");

    public bool Confirm(string message, string caption = "确认") =>
        MessageBox.Show(message, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public void Alert(string title, string message) =>
        PlaceholderWindow.Show(title, message);

    public IReadOnlyList<string> PickFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加文件",
            Multiselect = true,
            CheckFileExists = true,
        };
        return dialog.ShowDialog(Application.Current?.MainWindow) == true
            ? dialog.FileNames
            : [];
    }
}
