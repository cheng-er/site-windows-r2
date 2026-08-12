using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class AuditLogViewModelTests
{
    [TestMethod]
    public async Task GlobalAndItemTimeline_BothUseChangeSetQueryAndRetainFieldDetails()
    {
        var store = new RecordingAuditStore(
        [
            new AuditChangeSet(
                "batch-a",
                "2026-08-12T08:00:00+08:00",
                "2026-08-12T08:01:00+08:00",
                [
                    new AuditLogEntry
                    {
                        Id = 2,
                        At = "2026-08-12T08:00:00+08:00",
                        BatchId = "batch-a",
                        ItemId = "item-1",
                        Table = "items",
                        Field = "status",
                        Operation = "update",
                        OldValue = "old-status",
                        NewValue = "new-status",
                        Result = "success",
                    },
                ]),
        ]);
        var global = new AuditLogViewModel(store, null!);
        await DrainAsync();

        Assert.AreEqual(1, store.ChangeSetCalls);
        Assert.AreEqual(0, store.LegacyQueryCalls);
        Assert.AreEqual(1, global.Entries.Count);
        StringAssert.Contains(global.Entries.Single().ChangeText, "old-status");
        StringAssert.Contains(global.Entries.Single().ChangeText, "new-status");

        var itemTimeline = new AuditLogViewModel(store, null!) { Keyword = "item-1" };
        await DrainAsync();
        itemTimeline.QueryCommand.Execute(null);
        await DrainAsync();

        Assert.IsTrue(store.Filters.Any(filter => string.IsNullOrEmpty(filter.ItemId)), "global overview must use the shared change-set query model.");
        Assert.IsTrue(store.Filters.Any(filter => filter.ItemId == "item-1"), "object timeline must use the same change-set query model with ItemId.");
        Assert.AreEqual(0, store.LegacyQueryCalls);
    }

    private static async Task DrainAsync()
    {
        await Task.Yield();
        await Task.Yield();
    }

    private sealed class RecordingAuditStore(IReadOnlyList<AuditChangeSet> changeSets) : IAuditLogStore
    {
        public int ChangeSetCalls { get; private set; }
        public int LegacyQueryCalls { get; private set; }
        public List<AuditLogFilter> Filters { get; } = [];

        public Task<IReadOnlyList<AuditLogEntry>> QueryAsync(
            AuditLogFilter filter,
            CancellationToken cancellationToken = default)
        {
            LegacyQueryCalls++;
            return Task.FromResult<IReadOnlyList<AuditLogEntry>>(Array.Empty<AuditLogEntry>());
        }

        public Task<IReadOnlyList<AuditChangeSet>> QueryChangeSetsAsync(
            AuditLogFilter filter,
            CancellationToken cancellationToken = default)
        {
            ChangeSetCalls++;
            Filters.Add(filter);
            return Task.FromResult(changeSets);
        }

        public Task<string> ExportJsonlAsync(AuditLogFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult("");
    }
}
