using System.IO;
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
    public void RowViewModel_DoesNotExposeLockActions()
    {
        Assert.IsFalse(typeof(ProgressNodeRowViewModel).GetProperties()
            .Any(property => property.Name.Contains("Lock", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void B2_ImportPreviewContracts_UseFrozenDirectMembers()
    {
        var linkImpact = new ProgressImportLinkImpact(
            "node-removed",
            "1.2",
            "Removed node",
            new[] { "item-1", "item-2" });
        var impact = new ProgressImportImpact(3, 2, new[] { linkImpact });
        Func<IProgressImportService, string, CancellationToken, Task<ProgressImportImpact>> preview =
            static (importer, path, cancellationToken) => importer.PreviewYearlyPlanImpactAsync(path, cancellationToken);
        Func<IProgressPageInteraction, ProgressImportImpact, bool> confirm =
            static (interaction, candidateImpact) => interaction.ConfirmYearlyPlanReplace(candidateImpact);

        Assert.AreEqual(3, impact.ExistingNodeCount);
        Assert.AreEqual(2, impact.IncomingNodeCount);
        var actualLinkImpact = impact.RemovedReferencedNodes.Single();
        Assert.AreEqual("node-removed", actualLinkImpact.NodeId);
        Assert.AreEqual("1.2", actualLinkImpact.Sequence);
        Assert.AreEqual("Removed node", actualLinkImpact.Title);
        CollectionAssert.AreEqual(new[] { "item-1", "item-2" }, actualLinkImpact.ReferencingItemIds.ToArray());
        Assert.IsNotNull(preview);
        Assert.IsNotNull(confirm);
    }

    [TestMethod]
    public void RowViewModel_IsLinkedFrom_UsesOnlyOrdinalNodeIds()
    {
        var row = new ProgressNodeRowViewModel(new ProgressNode
        {
            Id = "node-1",
            Sequence = "1.1",
            Title = "same-title",
        }, new DateOnly(2026, 8, 12));

        Assert.IsTrue(row.IsLinkedFrom(" node-1 ; node-1 "));
        Assert.IsFalse(row.IsLinkedFrom("1.1"));
        Assert.IsFalse(row.IsLinkedFrom("same-title"));
        Assert.IsFalse(row.IsLinkedFrom("NODE-1"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenImpactIsDeclined_PicksThenPreviewsButDoesNotImport()
    {
        var context = CreateContext(new ProgressNode
        {
            Id = "node-1",
            Sequence = "1",
            Title = "现有节点",
            IsLeaf = 1,
        });
        context.Interaction.YearlyPlanPath = @"C:\副本\数据\工程进度.json";
        context.Interaction.ReplaceConfirmed = false;
        context.Importer.PreviewImpact = new ProgressImportImpact(
            1,
            2,
            new[] { new ProgressImportLinkImpact("node-1", "1", "existing", new[] { "item-1" }) });

        await context.ViewModel.LoadAsync();
        await context.ViewModel.ImportYearlyPlanAsync();

        CollectionAssert.AreEqual(new[] { "pick", "preview", "confirm" }, context.Events);
        Assert.AreEqual(context.Interaction.YearlyPlanPath, context.Importer.PreviewedPath);
        Assert.AreSame(context.Importer.PreviewImpact, context.Interaction.ConfirmedImpact);
        Assert.AreEqual("", context.Importer.ImportedPath);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_UsesExplicitlyPickedFileAndShowsCounts()
    {
        var context = CreateContext(new ProgressNode { Id = "node-1", Sequence = "1", Title = "现有节点", IsLeaf = 1 });
        context.Interaction.YearlyPlanPath = @"C:\副本\数据\工程进度.json";
        context.Interaction.ReplaceConfirmed = true;
        context.Importer.PreviewImpact = new ProgressImportImpact(1, 2, Array.Empty<ProgressImportLinkImpact>());
        context.Importer.Result = new ProgressImportResult
        {
            Cleared = 1,
            Loaded = 2,
        };

        await context.ViewModel.LoadAsync();
        await context.ViewModel.ImportYearlyPlanAsync();

        CollectionAssert.AreEqual(new[] { "pick", "preview", "confirm", "import" }, context.Events);
        Assert.AreEqual(1, context.Interaction.PickCount);
        Assert.AreEqual(context.Interaction.YearlyPlanPath, context.Importer.PreviewedPath);
        Assert.AreSame(context.Importer.PreviewImpact, context.Interaction.ConfirmedImpact);
        Assert.AreEqual(context.Interaction.YearlyPlanPath, context.Importer.ImportedPath);
        Assert.AreSame(context.Importer.Result, context.Interaction.ShownImportResult);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenPickIsCanceled_DoesNotPreviewConfirmOrImport()
    {
        var context = CreateContext(new ProgressNode { Id = "node-1", Sequence = "1", Title = "existing", IsLeaf = 1 });
        context.Interaction.YearlyPlanPath = null;

        await context.ViewModel.LoadAsync();
        await context.ViewModel.ImportYearlyPlanAsync();

        CollectionAssert.AreEqual(new[] { "pick" }, context.Events);
        Assert.AreEqual("", context.Importer.PreviewedPath);
        Assert.IsNull(context.Interaction.ConfirmedImpact);
        Assert.AreEqual("", context.Importer.ImportedPath);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenPreviewFails_ReturnsSafelyWithoutConfirmationOrImport()
    {
        var context = CreateContext(new ProgressNode { Id = "node-1", Sequence = "1", Title = "existing", IsLeaf = 1 });
        context.Interaction.YearlyPlanPath = @"C:\preview\broken-plan.json";
        context.Importer.PreviewException = new InvalidDataException("bad plan");

        await context.ViewModel.LoadAsync();
        await context.ViewModel.ImportYearlyPlanAsync();

        CollectionAssert.AreEqual(new[] { "pick", "preview" }, context.Events);
        Assert.IsNull(context.Interaction.ConfirmedImpact);
        Assert.AreEqual("", context.Importer.ImportedPath);
        StringAssert.Contains(context.ViewModel.ErrorText, "bad plan");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenMultiEndpointSecondary_BlocksCommandAndDirectCall()
    {
        var context = CreateContext(
            multiEndpointEnabled: true,
            peerRole: "secondary",
            new ProgressNode { Id = "node-1", Sequence = "1", Title = "现有节点", IsLeaf = 1 });
        context.Interaction.YearlyPlanPath = @"C:\副本\数据\工程进度.json";
        context.Interaction.ReplaceConfirmed = true;

        await context.ViewModel.LoadAsync();

        Assert.IsFalse(context.ViewModel.ImportYearlyPlanCommand.CanExecute(null));
        Assert.AreEqual("年度导入只在主机执行", context.ViewModel.ImportYearlyPlanHint);
        await context.ViewModel.ImportYearlyPlanAsync();
        Assert.AreEqual("年度导入只在主机执行", context.ViewModel.ErrorText);
        Assert.AreEqual(-1, context.Interaction.ConfirmedNodeCount);
        Assert.AreEqual(0, context.Interaction.PickCount);
        Assert.AreEqual("", context.Importer.ImportedPath);
    }

    [TestMethod]
    public void ImportYearlyPlanCommand_WhenMultiEndpointDisabled_DoesNotBlockSecondaryRole()
    {
        var context = CreateContext(multiEndpointEnabled: false, peerRole: "secondary");

        Assert.IsTrue(context.ViewModel.ImportYearlyPlanCommand.CanExecute(null));
        Assert.AreEqual("", context.ViewModel.ImportYearlyPlanHint);
    }

    [TestMethod]
    public void RefreshImportPermission_WhenRoleBecomesPrimary_EnablesImport()
    {
        var context = CreateContext(multiEndpointEnabled: true, peerRole: "secondary");
        Assert.IsFalse(context.ViewModel.ImportYearlyPlanCommand.CanExecute(null));

        context.PeerConfiguration.PeerRole = "primary";
        context.ViewModel.RefreshImportPermission();

        Assert.IsTrue(context.ViewModel.ImportYearlyPlanCommand.CanExecute(null));
        Assert.AreEqual("", context.ViewModel.ImportYearlyPlanHint);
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
        => CreateContext(false, "", nodes);

    private static TestContext CreateContext(
        bool multiEndpointEnabled,
        string peerRole,
        params ProgressNode[] nodes)
    {
        var query = new FakeQuery(nodes);
        var writer = new FakeWriter(query);
        var events = new List<string>();
        var importer = new FakeImporter(events);
        var interaction = new FakeInteraction(events);
        var peerConfiguration = new FakePeerConfiguration
        {
            MultiEndpointEnabled = multiEndpointEnabled,
            PeerRole = peerRole,
        };
        var viewModel = new ProgressViewModel(
            query,
            writer,
            importer,
            interaction,
            _ => { },
            () => peerConfiguration.MultiEndpointEnabled,
            () => peerConfiguration.PeerRole);
        return new TestContext(viewModel, writer, importer, interaction, peerConfiguration, events);
    }

    private sealed record TestContext(
        ProgressViewModel ViewModel,
        FakeWriter Writer,
        FakeImporter Importer,
        FakeInteraction Interaction,
        FakePeerConfiguration PeerConfiguration,
        List<string> Events);

    private sealed class FakePeerConfiguration
    {
        public bool MultiEndpointEnabled { get; set; }
        public string PeerRole { get; set; } = "";
    }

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
            => Task.FromException<ProgressNode>(new NotSupportedException());
    }

    private sealed class FakeImporter(List<string> events) : IProgressImportService
    {
        public string ImportedPath { get; private set; } = "";
        public string PreviewedPath { get; private set; } = "";
        public ProgressImportResult Result { get; set; } = new();
        public ProgressImportImpact PreviewImpact { get; set; } = new(0, 0, Array.Empty<ProgressImportLinkImpact>());
        public ProgressImportImpact? ConfirmedImpact { get; private set; }
        public Exception? PreviewException { get; set; }

        public Task<ProgressImportResult> ImportYearlyPlanAsync(string jsonPath, CancellationToken ct = default)
        {
            events.Add("import");
            ImportedPath = jsonPath;
            return Task.FromResult(Result);
        }

        public Task<ProgressImportResult> ImportYearlyPlanAsync(
            string jsonPath,
            ProgressImportImpact confirmedImpact,
            CancellationToken ct = default)
        {
            events.Add("import");
            ImportedPath = jsonPath;
            ConfirmedImpact = confirmedImpact;
            return Task.FromResult(Result);
        }

        public Task<ProgressImportImpact> PreviewYearlyPlanImpactAsync(string jsonPath, CancellationToken ct = default)
        {
            events.Add("preview");
            PreviewedPath = jsonPath;
            return PreviewException is null
                ? Task.FromResult(PreviewImpact)
                : Task.FromException<ProgressImportImpact>(PreviewException);
        }
    }

    private sealed class FakeInteraction(List<string> events) : IProgressPageInteraction
    {
        public string? YearlyPlanPath { get; set; }
        public bool DeleteConfirmed { get; set; }
        public bool ReplaceConfirmed { get; set; }
        public int ConfirmedNodeCount { get; private set; } = -1;
        public ProgressImportImpact? ConfirmedImpact { get; private set; }
        public int PickCount { get; private set; }
        public ProgressImportResult? ShownImportResult { get; private set; }

        public bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node) => false;
        public bool ConfirmDelete(ProgressNode node) => DeleteConfirmed;
        public bool ConfirmYearlyPlanReplace(int existingNodeCount)
        {
            events.Add("confirm-old");
            ConfirmedNodeCount = existingNodeCount;
            return ReplaceConfirmed;
        }
        public bool ConfirmYearlyPlanReplace(ProgressImportImpact impact)
        {
            events.Add("confirm");
            ConfirmedImpact = impact;
            return ReplaceConfirmed;
        }
        public string? PickYearlyPlanJson()
        {
            events.Add("pick");
            PickCount++;
            return YearlyPlanPath;
        }
        public void ShowImportResult(ProgressImportResult result) => ShownImportResult = result;
    }
}
