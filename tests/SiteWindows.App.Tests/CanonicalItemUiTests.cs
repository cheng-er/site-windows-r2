using System.IO;
using System.Windows.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class CanonicalItemUiTests
{
    [DataTestMethod]
    [DataRow("DAILY_REMINDER", "日常提醒", true, true, false)]
    [DataRow("SITE_FACT", "现场事实", false, false, true)]
    [DataRow("SITE_ISSUE", "现场问题", true, true, false)]
    [DataRow("WORK_TASK", "工作任务", true, true, false)]
    [DataRow("WORK_NOTE", "工作记录", false, false, true)]
    public void CanonicalTypes_RenderDistinctLabelsAndCapabilities(
        string canonicalType,
        string label,
        bool canSchedule,
        bool canClose,
        bool canPromote)
    {
        var card = new ItemCardViewModel(Item(canonicalType, canonicalStatus: "OPEN", itemType: "note"));

        Assert.AreEqual(label, card.TypeLabel);
        Assert.AreEqual(canSchedule, card.CanSchedule);
        Assert.AreEqual(canClose, card.CanClose);
        Assert.AreEqual(canPromote, card.CanPromote);
        Assert.AreEqual(canSchedule, card.IsTodo);
    }

    [TestMethod]
    public void CanonicalFields_AreAuthoritative_AndLegacyRowsRemainReadable()
    {
        var authoritative = new ItemCardViewModel(Item(
            "SITE_FACT",
            canonicalStatus: "OPEN",
            itemType: "issue",
            status: "已闭环"));
        Assert.IsTrue(authoritative.IsSiteFact);
        Assert.IsFalse(authoritative.IsSiteIssue);
        Assert.IsFalse(authoritative.IsClosed);
        Assert.AreEqual("未处理", authoritative.StatusText);

        var legacy = new ItemCardViewModel(new SiteItem
        {
            Id = "legacy-issue",
            ItemType = "issue",
            Status = "跟进中",
            Text = "旧问题",
            CreatedAt = "2026-08-13T08:00:00+08:00",
        });
        Assert.AreEqual("SITE_ISSUE", ItemTypeSemantics.EffectiveCanonicalType(legacy.Model));
        Assert.AreEqual("FOLLOW_UP", ItemTypeSemantics.EffectiveCanonicalStatus(legacy.Model));
        Assert.IsTrue(legacy.IsSiteIssue);
        Assert.AreEqual("跟进中", legacy.StatusText);
    }

    [DataTestMethod]
    [DataRow("DAILY_REMINDER", "task", true)]
    [DataRow("SITE_FACT", "note", false)]
    [DataRow("SITE_ISSUE", "issue", true)]
    [DataRow("WORK_TASK", "task", true)]
    [DataRow("WORK_NOTE", "note", false)]
    public async Task NewItemDialog_WritesCanonicalTypeAndSafeLegacyProjection(
        string canonicalType,
        string legacyType,
        bool isTodo)
    {
        var host = new RecordingHost();
        using var viewModel = new NewItemDialogViewModel(host, _ => { });
        viewModel.SelectedType = canonicalType;
        viewModel.Text = "五类型新建";
        viewModel.SiteArea = "A区";
        viewModel.LinkedNode = "node-1";
        viewModel.TagsText = "巡检,白班";
        viewModel.DueAtText = isTodo ? "2026-08-14 18:00" : "not-a-schedule";
        viewModel.RemindAtText = isTodo ? "2026-08-14 08:00" : "not-a-schedule";
        if (canonicalType == "SITE_ISSUE") viewModel.SelectedCategory = "质量";

        Assert.IsTrue(await viewModel.SubmitAsync());
        var draft = host.WriterRecorder.Created.Single();
        Assert.AreEqual(canonicalType, draft.CanonicalType);
        Assert.AreEqual(legacyType, draft.ItemType);
        Assert.AreEqual(isTodo ? "OPEN" : "", draft.CanonicalStatus);
        Assert.AreEqual(isTodo ? "未处理" : "", draft.Status);
        Assert.AreEqual(isTodo, !string.IsNullOrWhiteSpace(draft.Priority));
        Assert.AreEqual(isTodo, !string.IsNullOrWhiteSpace(draft.DueAt));
        Assert.AreEqual(isTodo, !string.IsNullOrWhiteSpace(draft.RemindAt));
        Assert.AreEqual("A区", draft.SiteArea);
        Assert.AreEqual("node-1", draft.LinkedNode);
    }

    [TestMethod]
    public async Task NewItemDialog_RejectsSiteIssueWithoutCategory_AndAcceptsLegacyPreset()
    {
        var host = new RecordingHost();
        using var invalid = new NewItemDialogViewModel(host, _ => { });
        invalid.SelectedType = "SITE_ISSUE";
        invalid.Text = "没有分类的问题";
        invalid.SelectedCategory = "";

        Assert.IsFalse(await invalid.SubmitAsync());
        StringAssert.Contains(invalid.ErrorText, "分类");
        Assert.AreEqual(0, host.WriterRecorder.Created.Count);

        using var legacy = new NewItemDialogViewModel(
            host,
            _ => { },
            new NewItemPrefill("旧命令行预设", ItemType: "note"));
        Assert.AreEqual("WORK_NOTE", legacy.SelectedType);
    }

    [TestMethod]
    public async Task TimeStream_TodoAndIssues_UseCanonicalFiltersWithoutMergingFiveTypes()
    {
        var items = new[]
        {
            Item("DAILY_REMINDER", itemType: "note", id: "daily"),
            Item("SITE_FACT", itemType: "note", id: "fact"),
            Item("SITE_ISSUE", itemType: "note", id: "issue", category: "安全"),
            Item("WORK_TASK", itemType: "note", id: "task"),
            Item("WORK_NOTE", itemType: "note", id: "note"),
        };
        var host = new RecordingHost(items);

        var stream = new TimeStreamViewModel(host, _ => { }, initialDayProvider: static () => null);
        await stream.LoadAsync();
        // CR-098 追加：类型选项按**实际数据**生成，不再是写死的 5 项词表（原来选了也筛不出东西）。
        CollectionAssert.AreEqual(
            new[] { "全部", "日常提醒", "现场事实", "现场问题", "工作任务", "工作记录" },
            stream.TypeOptions.ToList(),
            "五种类型本夹具都有数据，故全部出现，且按词表顺序。");

        // 用户 08-17 目验「筛选项有重复」：FillOptions 原来只追加不清空，
        // 第二次 LoadAsync 就把选项再追加一遍。这条锁死"重复加载不产生重复项"。
        await stream.LoadAsync();
        CollectionAssert.AllItemsAreUnique(stream.TypeOptions.ToList(), "类型选项不得重复。");
        CollectionAssert.AllItemsAreUnique(stream.CategoryOptions.ToList(), "类别选项不得重复。");
        CollectionAssert.AllItemsAreUnique(stream.TagOptions.ToList(), "标签选项不得重复。");
        stream.TypeFilter = "现场事实";
        Assert.AreEqual("fact", stream.Sections.Single().Items.Single().Id);

        var todo = new TodoViewModel(host, _ => { });
        await todo.LoadAsync();
        var todoIds = todo.Groups.SelectMany(group => group.Rows).Select(row => row.Card.Id).OrderBy(id => id).ToArray();
        // CR-098（设计\97 §二.3）：待办 = 任务（含日常提醒），现场问题只在事项页「问题」侧。
        CollectionAssert.AreEquivalent(new[] { "daily", "task" }, todoIds);
        CollectionAssert.DoesNotContain(todo.TypeOptions.ToList(), "现场问题");
        todo.TypeFilter = "日常提醒";
        Assert.AreEqual("daily", todo.Groups.Single().Rows.Single().Card.Id);

        var issues = new IssuesViewModel(host, _ => { });
        await issues.LoadAsync(includeAiReview: false);
        var issueIds = issues.Columns.SelectMany(column => column.Cards).Select(card => card.Card.Id).ToArray();
        CollectionAssert.AreEquivalent(new[] { "issue" }, issueIds);
    }

    [TestMethod]
    public async Task TodoStatusSelector_UsesDedicatedLifecycleWriter_AndOffersOnlyUsedStates()
    {
        var task = Item("WORK_TASK", id: "task", itemType: "task");
        var host = new RecordingHost([task]);
        var todo = new TodoViewModel(host, _ => { });
        await todo.LoadAsync();
        var row = todo.Groups.Single().Rows.Single();

        // CR-098（设计\97 §二.4）：选项收成 未处理 / 跟进中（进行中、等待中生产从未用过）。
        // 词表映射保留全部值，同步收到 IN_PROGRESS 仍能显示——那是 TodoLive 的"补一项"分支负责。
        CollectionAssert.AreEqual(
            new[] { "未处理", "跟进中" },
            TodoRowViewModel.StatusChoices.ToArray());
        CollectionAssert.DoesNotContain(TodoRowViewModel.StatusChoices.ToList(), "已闭环");
        CollectionAssert.DoesNotContain(TodoRowViewModel.StatusChoices.ToList(), "已取消");

        await todo.HandleStatusChangeAsync(row, "跟进中", "未处理");

        CollectionAssert.AreEqual(new[] { ("task", "FOLLOW_UP") }, host.WriterRecorder.LifecycleChanges);
        Assert.AreEqual(0, host.WriterRecorder.PatchCalls);
        Assert.AreEqual("跟进中", row.SelectedStatus);
    }

    [TestMethod]
    public void MainCounterEligibility_UsesTodoAndIssueCanonicalSemantics()
    {
        var daily = Item("DAILY_REMINDER", itemType: "note");
        var issue = Item("SITE_ISSUE", itemType: "note");
        var task = Item("WORK_TASK", itemType: "note");
        var fact = Item("SITE_FACT", itemType: "issue");
        var note = Item("WORK_NOTE", itemType: "task");

        Assert.IsTrue(ItemTypeSemantics.IsTodo(daily));
        Assert.IsTrue(ItemTypeSemantics.IsTodo(issue));
        Assert.IsTrue(ItemTypeSemantics.IsTodo(task));
        Assert.IsFalse(ItemTypeSemantics.IsTodo(fact));
        Assert.IsFalse(ItemTypeSemantics.IsTodo(note));
        Assert.IsTrue(ItemTypeSemantics.IsSiteIssue(issue));
        Assert.IsFalse(ItemTypeSemantics.IsSiteIssue(fact));
    }

    [TestMethod]
    public async Task CloseAndPromoteDialogs_EnforceFiveTypeOperationCapabilities()
    {
        var host = new RecordingHost();
        var daily = new ItemCardViewModel(Item("DAILY_REMINDER", id: "daily"));
        var fact = new ItemCardViewModel(Item("SITE_FACT", id: "fact"));
        var note = new ItemCardViewModel(Item("WORK_NOTE", id: "note"));
        var issue = new ItemCardViewModel(Item("SITE_ISSUE", id: "issue"));

        var closeDaily = new CloseItemDialogViewModel(host, daily, _ => { }) { ResultText = "已完成" };
        Assert.IsTrue(await closeDaily.SubmitAsync());
        CollectionAssert.Contains(host.WriterRecorder.ClosedItemIds, "daily");

        var rejectClose = new CloseItemDialogViewModel(host, fact, _ => { }) { ResultText = "不应闭环" };
        Assert.IsFalse(await rejectClose.SubmitAsync());
        StringAssert.Contains(rejectClose.ErrorText, "日常提醒");

        var promoteFact = new PromoteDialogViewModel(host, fact, _ => { });
        var promoteNote = new PromoteDialogViewModel(host, note, _ => { });
        Assert.IsTrue(await promoteFact.SubmitAsync());
        Assert.IsTrue(await promoteNote.SubmitAsync());
        CollectionAssert.AreEquivalent(new[] { "fact", "note" }, host.WriterRecorder.PromotedItemIds);

        var rejectPromote = new PromoteDialogViewModel(host, issue, _ => { });
        Assert.IsFalse(await rejectPromote.SubmitAsync());
        StringAssert.Contains(rejectPromote.ErrorText, "现场事实");
    }

    [TestMethod]
    public void AttachmentPathPresentation_DelegatesToCoreResolver()
    {
        var mirror = Path.Combine(Path.GetTempPath(), "site-record-mirror");
        var fallback = Path.Combine(Path.GetTempPath(), "site-record-data");
        var path = AttachmentPathPresentation.Resolve(
            "2026-08-13/原图/record-1/photo.jpg",
            new SyncOptions { SiteRecordDirectory = mirror, DataDirectory = fallback });

        StringAssert.StartsWith(path, Path.GetFullPath(mirror));
        StringAssert.Contains(path, Path.Combine("2026-08-13", "原图", "record-1", "photo.jpg"));
    }

    private static SiteItem Item(
        string canonicalType,
        string canonicalStatus = "OPEN",
        string itemType = "",
        string status = "未处理",
        string id = "item",
        string category = "") => new()
    {
        Id = id,
        CanonicalType = canonicalType,
        CanonicalStatus = canonicalStatus,
        ItemType = itemType,
        Status = status,
        Category = category,
        Text = canonicalType,
        CreatedAt = "2026-08-13T08:00:00+08:00",
    };

    private sealed class RecordingHost : IWriteHost
    {
        private readonly FakeQuery _query;

        public RecordingHost(IReadOnlyList<SiteItem>? items = null)
        {
            _query = new FakeQuery(items ?? Array.Empty<SiteItem>());
            WriterRecorder = new RecordingWriter();
        }

        public RecordingWriter WriterRecorder { get; }
        public IQueryService Query => _query;
        public IItemWriter Writer => WriterRecorder;
        public ICommand SyncNowCommand { get; } = new RelayCommand(_ => { });
        public string SyncOutageWarning => "";
        public bool IsAiConfigured => false;
        public bool AreObligationsIgnoredToday => false;
        public Task RefreshAllAsync() => Task.CompletedTask;
        public Task RefreshAfterItemWriteAsync(SiteItem written) => Task.CompletedTask;
        public Task RefreshAfterItemWritesAsync(IReadOnlyList<SiteItem> written) => Task.CompletedTask;
        public Task OpenDossierWithChecklistGuardAsync(ItemCardViewModel card, int incompleteCount) => Task.CompletedTask;
        public void ShowToast(string message) { }
        public Task<AiPrefillSuggestion> PrefillAsync(string text, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiPrefillSuggestion("", "", "", "", "", "", "rule"));
        public Task<AiSniffSuggestion> SniffAsync(string text, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiSniffSuggestion("", "", null, "", false, "rule"));
        public Task<AiReviewSuggestion> ReviewAsync(string summary, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiReviewSuggestion("", "rule"));
        public Task<IReadOnlyList<AiRecurrenceSuggestion>> SuggestRecurrenceAsync(
            IReadOnlyList<RecentTaskSummary> recentTasks,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiRecurrenceSuggestion>>(Array.Empty<AiRecurrenceSuggestion>());
        public Task<IReadOnlyList<ObligationSuggestion>> ScanObligationsAsync(
            IReadOnlyList<DailyTextInput> texts,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ObligationSuggestion>>(Array.Empty<ObligationSuggestion>());
        public void OpenNewItem(NewItemPrefill? prefill = null) { }
        public void IgnoreObligationsToday() { }
    }

    private sealed class FakeQuery(IReadOnlyList<SiteItem> items) : IQueryService
    {
        public Task<IReadOnlyList<SiteItem>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(items);
        public Task<IReadOnlyList<SiteItem>> GetByTypeAsync(string itemType, CancellationToken cancellationToken = default) => Task.FromResult(items);
        public Task<IReadOnlyList<SiteItem>> GetByStatusAsync(string status, CancellationToken cancellationToken = default) => Task.FromResult(items);
        public Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(string itemId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TimelineEntry>>(Array.Empty<TimelineEntry>());
        public Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ProgressNode>>(Array.Empty<ProgressNode>());
        public Task<CalendarDay> GetCalendarDayAsync(DateOnly day, CancellationToken cancellationToken = default) => Task.FromResult(new CalendarDay(day, new CalendarItemGroup(Array.Empty<SiteItem>()), new CalendarItemGroup(Array.Empty<SiteItem>()), new CalendarItemGroup(Array.Empty<SiteItem>()), new CalendarItemGroup(Array.Empty<SiteItem>())));
        public Task<DailyLog?> GetByDateAsync(DateOnly day, CancellationToken cancellationToken = default) => Task.FromResult<DailyLog?>(null);
    }

    private sealed class RecordingWriter : IItemWriter
    {
        public List<ItemDraft> Created { get; } = [];
        public List<string> ClosedItemIds { get; } = [];
        public List<string> PromotedItemIds { get; } = [];
        public List<(string ItemId, string CanonicalStatus)> LifecycleChanges { get; } = [];
        public int PatchCalls { get; private set; }
        public Task<SiteItem> CreateAsync(ItemDraft draft, CancellationToken cancellationToken = default)
        {
            Created.Add(draft);
            return Task.FromResult(new SiteItem
            {
                Id = $"created-{Created.Count}",
                CanonicalType = draft.CanonicalType,
                ItemType = draft.ItemType,
                CanonicalStatus = draft.CanonicalStatus,
                Status = draft.Status,
                Text = draft.Text,
            });
        }
        public Task<SiteItem> PatchAsync(string itemId, ItemPatch patch, CancellationToken cancellationToken = default)
        {
            PatchCalls++;
            throw new NotSupportedException();
        }
        public Task<SiteItem> SetStepDoneAsync(string itemId, int stepIndex, bool done, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteItem> SetLifecycleStatusAsync(string itemId, string canonicalStatus, CancellationToken cancellationToken = default)
        {
            LifecycleChanges.Add((itemId, canonicalStatus));
            return Task.FromResult(new SiteItem
            {
                Id = itemId,
                CanonicalType = "WORK_TASK",
                ItemType = "task",
                CanonicalStatus = canonicalStatus,
                Status = ItemTypeSemantics.LegacyStatusProjection(canonicalStatus),
            });
        }
        public Task<SiteItem> CloseAsync(string itemId, string result, CloseMode mode, CancellationToken cancellationToken = default)
        {
            ClosedItemIds.Add(itemId);
            return Task.FromResult(new SiteItem { Id = itemId, Result = result });
        }
        public Task<SiteItem> DeleteAsync(string itemId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TimelineEntry> AppendTimelineAsync(string itemId, TimelineAppendRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PromotionResult> PromoteAsync(string noteId, PromotionDraft draft, CancellationToken cancellationToken = default)
        {
            PromotedItemIds.Add(noteId);
            return Task.FromResult(new PromotionResult(
                new SiteItem { Id = noteId, Archived = 1, PromotedTo = $"task-{noteId}" },
                new SiteItem { Id = $"task-{noteId}", CanonicalType = "WORK_TASK", PromotedFrom = noteId }));
        }
    }
}
