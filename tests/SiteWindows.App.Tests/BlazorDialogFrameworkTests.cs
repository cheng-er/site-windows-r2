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

    private static ItemCardViewModel NewCard(string id) => new(new SiteItem
    {
        Id = id,
        Text = "探针事项",
        ItemType = "task",
        CanonicalType = "WORK_TASK",
        Status = "未处理",
        CanonicalStatus = "OPEN",
    });

    private sealed class RecordingInteraction : IAppInteraction
    {
        public bool CloseCalled { get; private set; }
        public bool CompleteCalled { get; private set; }
        public bool CompleteEditCalled { get; private set; }
        public bool PostponeCalled { get; private set; }

        public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null) => false;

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

        public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card) => false;

        public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card)
        {
            PostponeCalled = true;
            return true;
        }

        public bool ShowAuditLog(IAuditLogStore store, IWriteHost host) => false;

        public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host) => false;

        public bool Confirm(string message, string caption = "确认") => false;

        public void Alert(string title, string message) { }
    }
}
