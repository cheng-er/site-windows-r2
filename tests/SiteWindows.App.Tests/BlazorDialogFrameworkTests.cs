using System.IO;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class BlazorDialogFrameworkTests
{
    [TestMethod]
    public void BlazorDialogHost_PushFrame_CompletesSynchronously()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var changed = 0;
            host.Changed += () =>
            {
                changed++;
                if (host.ActiveDialog is not null) host.Complete(true);
            };

            var result = host.ShowModal(new object());

            Assert.IsTrue(result);
            Assert.IsNull(host.ActiveDialog);
            Assert.AreEqual(2, changed);
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_CloseItem_RoutesToBlazorHost()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is not null) host.Complete(false);
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var card = new ItemCardViewModel(new SiteItem
                {
                    Id = "test-close-item",
                    Text = "探针闭环事项",
                    ItemType = "task",
                    CanonicalType = "WORK_TASK",
                    Status = "未处理",
                    CanonicalStatus = "OPEN",
                });

                var result = interaction.ShowCloseItem(null!, card);

                Assert.IsFalse(result);
                Assert.IsFalse(fallback.CloseCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_PostponeItem_RoutesToBlazorHost()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? activeType = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is not null)
                    {
                        activeType = host.ActiveDialog.GetType().Name;
                        host.Complete(false);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var result = interaction.ShowPostponeItem(null!, NewCard("test-postpone-item"));

                Assert.IsFalse(result);
                Assert.AreEqual(nameof(PostponeDialogViewModel), activeType);
                Assert.IsFalse(fallback.PostponeCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_CompleteItem_RoutesToBlazorHost()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? activeType = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is not null)
                    {
                        activeType = host.ActiveDialog.GetType().Name;
                        host.Complete(false);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var result = interaction.ShowCompleteItem(null!, NewCard("test-complete-item"));

                Assert.IsFalse(result);
                Assert.AreEqual(nameof(CompletionPanelViewModel), activeType);
                Assert.IsFalse(fallback.CompleteCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_CompleteItemEdit_RoutesToBlazorHost()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? activeType = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is not null)
                    {
                        activeType = host.ActiveDialog.GetType().Name;
                        host.Complete(false);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var result = interaction.ShowCompleteItemEdit(null!, NewCard("test-complete-edit-item"));

                Assert.IsFalse(result);
                Assert.AreEqual(nameof(CompletionPanelViewModel), activeType);
                Assert.IsFalse(fallback.CompleteEditCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_NewItem_RoutesAndPreservesPresetAndPrefill()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? selectedType = null;
                string? text = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is NewItemDialogViewModel vm)
                    {
                        selectedType = vm.SelectedType;
                        text = vm.Text;
                        host.Complete(false);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var prefill = new NewItemPrefill(
                    "预填内容",
                    ItemTypeSemantics.WorkNote,
                    SiteArea: "A-01",
                    CanonicalType: ItemTypeSemantics.WorkNote);

                var result = interaction.ShowNewItem(
                    null!, ItemTypeSemantics.WorkTask, prefill);

                Assert.IsFalse(result);
                Assert.AreEqual(ItemTypeSemantics.WorkTask, selectedType);
                Assert.AreEqual("预填内容", text);
                Assert.IsFalse(fallback.NewItemCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_PromoteItem_RoutesToBlazorHost()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? activeType = null;
                string? sourceText = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is PromoteDialogViewModel vm)
                    {
                        activeType = vm.GetType().Name;
                        sourceText = vm.SourceText;
                        host.Complete(false);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var result = interaction.ShowPromoteItem(
                    null!, NewCard("test-promote-item", "可升格源记录"));

                Assert.IsFalse(result);
                Assert.AreEqual(nameof(PromoteDialogViewModel), activeType);
                Assert.AreEqual("可升格源记录", sourceText);
                Assert.IsFalse(fallback.PromoteCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_AuditLog_RoutesToBlazorHostAndCompletesTrue()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                string? activeType = null;
                host.Changed += () =>
                {
                    if (host.ActiveDialog is AuditLogViewModel)
                    {
                        activeType = nameof(AuditLogViewModel);
                        host.Complete(true);
                    }
                };

                var fallback = new RecordingInteraction();
                var interaction = new BlazorAppInteraction(fallback);
                var result = interaction.ShowAuditLog(new EmptyAuditLogStore(), null!);

                Assert.IsTrue(result);
                Assert.AreEqual(nameof(AuditLogViewModel), activeType);
                Assert.IsFalse(fallback.AuditCalled);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorAppInteraction_WebDav_RoutesToBlazorHost()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"b75-route-{Guid.NewGuid():N}.json");
        try
        {
            WpfTestHost.Run(() =>
            {
                var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
                var previous = BlazorDialogHost.Current;
                try
                {
                    BlazorDialogHost.Current = host;
                    string? activeType = null;
                    host.Changed += () =>
                    {
                        if (host.ActiveDialog is WebDavConfigViewModel vm)
                        {
                            activeType = vm.GetType().Name;
                            Assert.AreEqual("", vm.NewPassword);
                            host.Complete(false);
                        }
                    };

                    var fallback = new RecordingInteraction();
                    var interaction = new BlazorAppInteraction(fallback);
                    var result = interaction.ShowWebDavConfig(
                        new SyncConfigService(configPath), null!);

                    Assert.IsFalse(result);
                    Assert.AreEqual(nameof(WebDavConfigViewModel), activeType);
                    Assert.IsFalse(fallback.WebDavCalled);
                }
                finally
                {
                    BlazorDialogHost.Current = previous;
                }
            });
        }
        finally
        {
            if (File.Exists(configPath)) File.Delete(configPath);
        }
    }

    [TestMethod]
    public void BlazorAppInteraction_NewAndPromote_WhenHostMissing_Throws()
    {
        var fallback = new RecordingInteraction();
        var interaction = new BlazorAppInteraction(fallback);
        var previous = BlazorDialogHost.Current;
        try
        {
            BlazorDialogHost.Current = null;

            Assert.ThrowsException<InvalidOperationException>(() => interaction.ShowNewItem(
                null!, ItemTypeSemantics.WorkTask, new NewItemPrefill("fallback")));
            Assert.ThrowsException<InvalidOperationException>(() => interaction.ShowPromoteItem(
                null!, NewCard("fallback-promote-item")));

            // CR-097：旧 WPF 弹窗已拆除，宿主缺失一律抛错，不再回落。
            Assert.IsFalse(fallback.NewItemCalled);
            Assert.IsFalse(fallback.PromoteCalled);
        }
        finally
        {
            BlazorDialogHost.Current = previous;
        }
    }

    [TestMethod]
    public void BlazorAppInteraction_AuditAndWebDav_WhenHostMissing_Throws()
    {
        var fallback = new RecordingInteraction();
        var interaction = new BlazorAppInteraction(fallback);
        var previous = BlazorDialogHost.Current;
        try
        {
            BlazorDialogHost.Current = null;

            Assert.ThrowsException<InvalidOperationException>(() =>
                interaction.ShowAuditLog(new EmptyAuditLogStore(), null!));
            Assert.ThrowsException<InvalidOperationException>(() => interaction.ShowWebDavConfig(
                new SyncConfigService(Path.Combine(Path.GetTempPath(), "b75-fallback-config.json")), null!));

            Assert.IsFalse(fallback.AuditCalled);
            Assert.IsFalse(fallback.WebDavCalled);
        }
        finally
        {
            BlazorDialogHost.Current = previous;
        }
    }

    private sealed class EmptyAuditLogStore : IAuditLogStore
    {
        public Task<IReadOnlyList<AuditLogEntry>> QueryAsync(
            AuditLogFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditLogEntry>>(Array.Empty<AuditLogEntry>());

        public Task<IReadOnlyList<AuditChangeSet>> QueryChangeSetsAsync(
            AuditLogFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditChangeSet>>(Array.Empty<AuditChangeSet>());

        public Task<string> ExportJsonlAsync(
            AuditLogFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult("");
    }

    private static ItemCardViewModel NewCard(string id, string text = "探针事项") => new(new SiteItem
    {
        Id = id,
        Text = text,
        ItemType = "task",
        CanonicalType = "WORK_TASK",
        Status = "未处理",
        CanonicalStatus = "OPEN",
    });

    private sealed class RecordingInteraction : IAppInteraction
    {
        public bool NewItemCalled { get; private set; }
        public bool CloseCalled { get; private set; }
        public bool CompleteCalled { get; private set; }
        public bool CompleteEditCalled { get; private set; }
        public bool AuditCalled { get; private set; }
        public bool PromoteCalled { get; private set; }
        public bool PostponeCalled { get; private set; }
        public bool WebDavCalled { get; private set; }

        public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null)
        {
            NewItemCalled = true;
            return false;
        }

        public bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal)
        {
            CloseCalled = true;
            return true;
        }

        public bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null)
        {
            CompleteCalled = true;
            return true;
        }

        public bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card)
        {
            CompleteEditCalled = true;
            return true;
        }

        public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card)
        {
            PromoteCalled = true;
            return false;
        }

        public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card)
        {
            PostponeCalled = true;
            return true;
        }

        public bool ShowAuditLog(IAuditLogStore store, IWriteHost host)
        {
            AuditCalled = true;
            return false;
        }

        public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host)
        {
            WebDavCalled = true;
            return false;
        }

        public bool Confirm(string message, string caption = "确认") => false;

        public void Alert(string title, string message) { }

        public IReadOnlyList<string> PickFiles() => [];
    }
}
