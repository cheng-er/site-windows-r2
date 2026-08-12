using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class DossierViewModelTests
{
    [TestMethod]
    public async Task LoadAsync_RendersHistoricalLinkedNodeIdsWithoutSequenceOrTitleRebinding()
    {
        var query = new FakeQuery(
        [
            new ProgressNode { Id = "node-current", Sequence = "1.1", Title = "current node" },
        ]);
        var item = new SiteItem
        {
            Id = "item-1",
            ItemType = "task",
            Text = "dossier item",
            CreatedAt = "2026-08-12T08:00:00+08:00",
            UpdatedAt = "2026-08-12T08:00:00+08:00",
            LinkedNode = "node-current, node-removed",
        };
        var viewModel = new DossierViewModel();

        await viewModel.LoadAsync(query, new ItemCardViewModel(item));

        var linkedNodeValue = viewModel.InfoRows.Last().Value;
        StringAssert.Contains(linkedNodeValue, "node-current");
        StringAssert.Contains(linkedNodeValue, "node-removed（节点已移除）");
        Assert.IsFalse(linkedNodeValue.Contains("1.1", StringComparison.Ordinal));
    }

    private sealed class FakeQuery(IReadOnlyList<ProgressNode> nodes) : IQueryService
    {
        public Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(nodes);

        public Task<IReadOnlyList<SiteItem>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SiteItem>>(Array.Empty<SiteItem>());

        public Task<IReadOnlyList<SiteItem>> GetByTypeAsync(string itemType, CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task<IReadOnlyList<SiteItem>> GetByStatusAsync(string status, CancellationToken cancellationToken = default) =>
            GetAllAsync(cancellationToken);

        public Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(string itemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TimelineEntry>>(Array.Empty<TimelineEntry>());

        public Task<CalendarDay> GetCalendarDayAsync(DateOnly day, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CalendarDay(
                day,
                new CalendarItemGroup(Array.Empty<SiteItem>()),
                new CalendarItemGroup(Array.Empty<SiteItem>()),
                new CalendarItemGroup(Array.Empty<SiteItem>()),
                new CalendarItemGroup(Array.Empty<SiteItem>())));

        public Task<DailyLog?> GetByDateAsync(DateOnly day, CancellationToken cancellationToken = default) =>
            Task.FromResult<DailyLog?>(null);
    }
}
