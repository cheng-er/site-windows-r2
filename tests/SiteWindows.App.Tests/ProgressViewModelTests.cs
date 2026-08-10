using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class ProgressViewModelTests
{
    [TestMethod]
    public async Task LoadAsync_ExposesLockedNodePolicy()
    {
        var context = CreateContext(new ProgressNode
        {
            Id = "node-1",
            Sequence = "1",
            Title = "锁定节点",
            Level1 = "主体工程",
            IsLeaf = 1,
            Locked = 1,
        });

        await context.ViewModel.LoadAsync();

        var row = context.ViewModel.Groups.Single().Nodes.Single();
        Assert.IsTrue(row.IsLocked);
        Assert.AreEqual("本地锁 · 不随年度导入更新", row.LockBadgeText);
        Assert.AreEqual("解锁", row.LockActionText);
    }

    [TestMethod]
    public async Task ToggleSelectedLockAsync_UsesWriterAndReloadsSelection()
    {
        var context = CreateContext(new ProgressNode
        {
            Id = "node-1",
            Sequence = "1",
            Title = "锁定节点",
            Level1 = "主体工程",
            IsLeaf = 1,
            Locked = 1,
        });
        await context.ViewModel.LoadAsync();
        context.ViewModel.SelectNodeCommand.Execute(context.ViewModel.Groups.Single().Nodes.Single());

        await context.ViewModel.ToggleSelectedLockAsync();

        Assert.AreEqual(false, context.Writer.LastLockedValue);
        Assert.IsNotNull(context.ViewModel.SelectedNode);
        Assert.IsFalse(context.ViewModel.SelectedNode.IsLocked);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_UsesExplicitlyPickedFileAndShowsCounts()
    {
        var context = CreateContext();
        context.Interaction.YearlyPlanPath = @"C:\副本\数据\工程进度.json";
        context.Importer.Result = new ProgressImportResult
        {
            Inserted = 2,
            Updated = 3,
            SkippedLocked = 4,
            MissingLocked = 1,
        };

        await context.ViewModel.ImportYearlyPlanAsync();

        Assert.AreEqual(context.Interaction.YearlyPlanPath, context.Importer.ImportedPath);
        Assert.AreSame(context.Importer.Result, context.Interaction.ShownImportResult);
    }

    [TestMethod]
    public async Task DeleteSelectedNodeAsync_RequiresConfirmationAndUsesWriter()
    {
        var context = CreateContext(new ProgressNode
        {
            Id = "node-1",
            Sequence = "1",
            Title = "待删除节点",
            Level1 = "主体工程",
            IsLeaf = 1,
        });
        context.Interaction.DeleteConfirmed = true;
        await context.ViewModel.LoadAsync();
        context.ViewModel.SelectNodeCommand.Execute(context.ViewModel.Groups.Single().Nodes.Single());

        await context.ViewModel.DeleteSelectedNodeAsync();

        Assert.AreEqual("node-1", context.Writer.DeletedId);
        Assert.IsFalse(context.ViewModel.HasRows);
    }

    [TestMethod]
    public async Task EditDialog_SubmitAsync_UsesProgressNodeWriter()
    {
        var context = CreateContext(new ProgressNode
        {
            Id = "node-1",
            Title = "待编辑节点",
            Status = "进行中",
            LatestProgress = "20%",
        });
        bool? dismissed = null;
        var dialog = new ProgressNodeEditDialogViewModel(
            context.Writer,
            result => dismissed = result,
            context.Writer.Query.Nodes.Single())
        {
            LatestProgress = "45%",
            DelayReason = "材料到场延迟",
        };

        await dialog.SubmitAsync();

        Assert.AreEqual("node-1", context.Writer.UpdatedId);
        Assert.AreEqual("45%", context.Writer.LastPatch?.LatestProgress);
        Assert.AreEqual("材料到场延迟", context.Writer.LastPatch?.DelayReason);
        Assert.AreEqual(true, dismissed);
    }

    [TestMethod]
    public async Task AddDialog_SubmitAsync_UsesProgressNodeWriter()
    {
        var context = CreateContext();
        bool? dismissed = null;
        var dialog = new ProgressNodeEditDialogViewModel(
            context.Writer,
            result => dismissed = result)
        {
            Title = "新增节点",
            Sequence = "2.1",
            Level1 = "主体工程",
            Status = "未开始",
            PlannedStart = "2026-08-10",
            TargetFinish = "2026-08-20",
        };

        await dialog.SubmitAsync();

        Assert.AreEqual("新增节点", context.Writer.LastDraft?.Title);
        Assert.AreEqual("2.1", context.Writer.LastDraft?.Sequence);
        Assert.AreEqual(true, dismissed);
    }

    private static TestContext CreateContext(params ProgressNode[] nodes)
    {
        var query = new FakeQuery(nodes);
        var writer = new FakeWriter(query);
        var importer = new FakeImporter();
        var interaction = new FakeInteraction();
        var viewModel = new ProgressViewModel(query, writer, importer, interaction, _ => { });
        return new TestContext(viewModel, writer, importer, interaction);
    }

    private sealed record TestContext(
        ProgressViewModel ViewModel,
        FakeWriter Writer,
        FakeImporter Importer,
        FakeInteraction Interaction);

    private sealed class FakeQuery(IEnumerable<ProgressNode> nodes) : IQueryService
    {
        public List<ProgressNode> Nodes { get; } = nodes.ToList();

        public Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProgressNode>>(Nodes.ToArray());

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

    private sealed class FakeWriter(FakeQuery query) : IProgressNodeWriter
    {
        public FakeQuery Query { get; } = query;
        public bool? LastLockedValue { get; private set; }
        public string DeletedId { get; private set; } = "";
        public string UpdatedId { get; private set; } = "";
        public ProgressNodePatch? LastPatch { get; private set; }
        public ProgressNodeDraft? LastDraft { get; private set; }

        public Task<ProgressNode> UpdateNodeAsync(string id, ProgressNodePatch patch, CancellationToken ct = default)
        {
            UpdatedId = id;
            LastPatch = patch;
            return Task.FromResult(Query.Nodes.Single(node => node.Id == id));
        }

        public Task<ProgressNode> AddLocalNodeAsync(ProgressNodeDraft draft, CancellationToken ct = default)
        {
            LastDraft = draft;
            return Task.FromResult(new ProgressNode { Id = "new-node", Title = draft.Title });
        }

        public Task DeleteNodeAsync(string id, CancellationToken ct = default)
        {
            DeletedId = id;
            Query.Nodes.RemoveAll(node => node.Id == id);
            return Task.CompletedTask;
        }

        public Task<ProgressNode> SetLockedAsync(string id, bool locked, CancellationToken ct = default)
        {
            LastLockedValue = locked;
            var index = Query.Nodes.FindIndex(node => node.Id == id);
            var updated = Query.Nodes[index] with
            {
                Locked = locked ? 1 : 0,
                LockedAt = locked ? "2026-08-09T10:00:00+08:00" : "",
                LockedBy = locked ? "pc" : "",
            };
            Query.Nodes[index] = updated;
            return Task.FromResult(updated);
        }
    }

    private sealed class FakeImporter : IProgressImportService
    {
        public string ImportedPath { get; private set; } = "";
        public ProgressImportResult Result { get; set; } = new();

        public Task<ProgressImportResult> ImportYearlyPlanAsync(string jsonPath, CancellationToken ct = default)
        {
            ImportedPath = jsonPath;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeInteraction : IProgressPageInteraction
    {
        public string? YearlyPlanPath { get; set; }
        public bool DeleteConfirmed { get; set; }
        public ProgressImportResult? ShownImportResult { get; private set; }

        public bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node) => false;
        public bool ConfirmDelete(ProgressNode node) => DeleteConfirmed;
        public string? PickYearlyPlanJson() => YearlyPlanPath;
        public void ShowImportResult(ProgressImportResult result) => ShownImportResult = result;
    }
}
