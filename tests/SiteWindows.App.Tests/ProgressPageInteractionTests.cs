using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class ProgressPageInteractionTests
{
    [TestMethod]
    public void BlazorProgressPageInteraction_RoutesThreeMigratedMembersToBlazor()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = null;
                var fallback = new RecordingInteraction();
                var interaction = new BlazorProgressPageInteraction(fallback);
                BlazorDialogHost.Current = host;

                var activeTypes = new List<string>();
                host.Changed += () =>
                {
                    if (host.ActiveDialog is { } active)
                    {
                        activeTypes.Add(active.GetType().Name);
                        host.Complete(false);
                    }
                };

                Assert.IsFalse(interaction.ShowNodeEditor(null!, null));
                Assert.IsFalse(interaction.ConfirmYearlyPlanReplace(
                    new ProgressImportImpact(4, 7, Array.Empty<ProgressImportLinkImpact>())));
                interaction.ShowImportResult(new ProgressImportResult { Cleared = 4, Loaded = 7 });

                CollectionAssert.AreEqual(
                    new[]
                    {
                        "ProgressNodeEditDialogViewModel",
                        "ProgressImportConfirmViewModel",
                        "ProgressImportResult",
                    },
                    activeTypes);
                Assert.AreEqual(0, fallback.NodeEditorCalls);
                Assert.AreEqual(0, fallback.ReplaceCalls);
                Assert.AreEqual(0, fallback.ResultCalls);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorProgressPageInteraction_UnmigratedMembersAlwaysUseFallback()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            var previous = BlazorDialogHost.Current;
            try
            {
                BlazorDialogHost.Current = host;
                var fallback = new RecordingInteraction
                {
                    DeleteResult = true,
                    PickedPath = "probe.json",
                };
                var interaction = new BlazorProgressPageInteraction(fallback);

                Assert.IsTrue(interaction.ConfirmDelete(null!));
                Assert.AreEqual("probe.json", interaction.PickYearlyPlanJson());

                Assert.AreEqual(1, fallback.DeleteCalls);
                Assert.AreEqual(1, fallback.PickCalls);
            }
            finally
            {
                BlazorDialogHost.Current = previous;
            }
        });
    }

    [TestMethod]
    public void BlazorProgressPageInteraction_WhenHostMissing_ThrowsForMigratedMembers()
    {
        var fallback = new RecordingInteraction
        {
            DeleteResult = true,
            ReplaceResult = true,
            PickedPath = "fallback.json",
        };
        var interaction = new BlazorProgressPageInteraction(fallback);
        var previous = BlazorDialogHost.Current;
        try
        {
            BlazorDialogHost.Current = null;

            Assert.ThrowsException<InvalidOperationException>(() => interaction.ShowNodeEditor(null!, null));
            Assert.ThrowsException<InvalidOperationException>(() => interaction.ConfirmYearlyPlanReplace(
                new ProgressImportImpact(1, 1, Array.Empty<ProgressImportLinkImpact>())));
            Assert.ThrowsException<InvalidOperationException>(() =>
                interaction.ShowImportResult(new ProgressImportResult { Cleared = 1, Loaded = 1 }));

            // CR-097：三个已迁移成员宿主缺失一律抛错；ConfirmDelete / PickYearlyPlanJson 仍走 fallback，另有用例覆盖。
            Assert.AreEqual(0, fallback.NodeEditorCalls);
            Assert.AreEqual(0, fallback.ReplaceCalls);
            Assert.AreEqual(0, fallback.ResultCalls);
        }
        finally
        {
            BlazorDialogHost.Current = previous;
        }
    }

    private sealed class RecordingInteraction : IProgressPageInteraction
    {
        public bool DeleteResult { get; init; }
        public bool ReplaceResult { get; init; }
        public string? PickedPath { get; init; }
        public int NodeEditorCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public int ReplaceCalls { get; private set; }
        public int PickCalls { get; private set; }
        public int ResultCalls { get; private set; }

        public bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node)
        {
            NodeEditorCalls++;
            return true;
        }

        public bool ConfirmDelete(ProgressNode node)
        {
            DeleteCalls++;
            return DeleteResult;
        }

        public bool ConfirmYearlyPlanReplace(ProgressImportImpact impact)
        {
            ReplaceCalls++;
            return ReplaceResult;
        }

        public string? PickYearlyPlanJson()
        {
            PickCalls++;
            return PickedPath;
        }

        public void ShowImportResult(ProgressImportResult result) => ResultCalls++;
    }
}
