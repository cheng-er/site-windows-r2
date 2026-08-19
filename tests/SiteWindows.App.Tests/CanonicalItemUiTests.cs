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
    // CR-099（设计\98，契约 v2）：三类定版 问题 / 待办 / 记录。
    // 两个兼容别名（旧 APK / 老备份残留）在读入口归一：DAILY_REMINDER→待办、SITE_FACT→记录。
    [DataTestMethod]
    [DataRow("SITE_ISSUE", "问题", true, true, false)]
    [DataRow("WORK_TASK", "待办", true, true, false)]
    [DataRow("WORK_NOTE", "记录", false, false, true)]
    [DataRow("DAILY_REMINDER", "待办", true, true, false)]
    [DataRow("SITE_FACT", "记录", false, false, true)]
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
            "WORK_NOTE",
            canonicalStatus: "OPEN",
            itemType: "issue",
            status: "已闭环"));
        Assert.IsTrue(authoritative.IsWorkNote);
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

    // CR-099：新建弹窗只认三类；给旧类型名时 SelectedType 归一后仍落在三类内，写库永不产出旧值。
    [DataTestMethod]
    [DataRow("SITE_ISSUE", "SITE_ISSUE", "issue", true)]
    [DataRow("WORK_TASK", "WORK_TASK", "task", true)]
    [DataRow("WORK_NOTE", "WORK_NOTE", "note", false)]
    [DataRow("DAILY_REMINDER", "WORK_TASK", "task", true)]
    [DataRow("SITE_FACT", "WORK_NOTE", "note", false)]
    public async Task NewItemDialog_WritesCanonicalTypeAndSafeLegacyProjection(
        string requestedType,
        string canonicalType,
        string legacyType,
        bool isTodo)
    {
        var host = new RecordingHost();
        using var viewModel = new NewItemDialogViewModel(host, _ => { });
        viewModel.SelectedType = requestedType;
        viewModel.Text = "三类型新建";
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
    public async Task TimeStream_TodoAndIssues_UseCanonicalFiltersAcrossThreeTypes()
    {
        // CR-099：三类定版。夹具里故意放两条**旧类型名**，验证读入口归一（DAILY_REMINDER→待办、SITE_FACT→记录），
        // 三个页面既不丢它们、也不会把它们当成第四/第五种类型显示。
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
        // CR-098 追加：类型选项按**实际数据**生成；CR-099 后词表只有三项，旧类型名归一后不会冒出第四项。
        CollectionAssert.AreEqual(
            new[] { "全部", "问题", "待办", "记录" },
            stream.TypeOptions.ToList(),
            "三类本夹具都有数据，故全部出现，且按词表顺序；旧类型名不得成为独立选项。");

        // 用户 08-17 目验「筛选项有重复」：FillOptions 原来只追加不清空，
        // 第二次 LoadAsync 就把选项再追加一遍。这条锁死"重复加载不产生重复项"。
        await stream.LoadAsync();
        CollectionAssert.AllItemsAreUnique(stream.TypeOptions.ToList(), "类型选项不得重复。");
        CollectionAssert.AllItemsAreUnique(stream.CategoryOptions.ToList(), "类别选项不得重复。");
        CollectionAssert.AllItemsAreUnique(stream.TagOptions.ToList(), "标签选项不得重复。");
        stream.TypeFilter = "记录";
        CollectionAssert.AreEquivalent(
            new[] { "fact", "note" },
            stream.Sections.SelectMany(section => section.Items).Select(item => item.Id).ToArray(),
            "旧 SITE_FACT 归一为记录，与 WORK_NOTE 同筛。");

        var todo = new TodoViewModel(host, _ => { });
        await todo.LoadAsync();
        var todoIds = todo.Groups.SelectMany(group => group.Rows).Select(row => row.Card.Id).OrderBy(id => id).ToArray();
        // CR-098/099：待办侧 = WORK_TASK（旧 DAILY_REMINDER 归一进来），问题只在「问题」侧。
        CollectionAssert.AreEquivalent(new[] { "daily", "task" }, todoIds);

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

        // CR-099（设计\98 §一）：状态定版三值后，未处理 / 跟进中**就是全部非终态**——
        // 不再是"六选二"的裁剪，已闭环仍只能走专用闭环路径。
        CollectionAssert.AreEqual(
            new[] { "未处理", "跟进中" },
            TodoRowViewModel.StatusChoices.ToArray());
        CollectionAssert.DoesNotContain(TodoRowViewModel.StatusChoices.ToList(), "已闭环");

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
    public async Task CloseAndPromoteDialogs_EnforceThreeTypeOperationCapabilities()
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
        StringAssert.Contains(rejectClose.ErrorText, "仅问题和待办可以闭环");

        var promoteFact = new PromoteDialogViewModel(host, fact, _ => { });
        var promoteNote = new PromoteDialogViewModel(host, note, _ => { });
        Assert.IsTrue(await promoteFact.SubmitAsync());
        Assert.IsTrue(await promoteNote.SubmitAsync());
        CollectionAssert.AreEquivalent(new[] { "fact", "note" }, host.WriterRecorder.PromotedItemIds);

        var rejectPromote = new PromoteDialogViewModel(host, issue, _ => { });
        Assert.IsFalse(await rejectPromote.SubmitAsync());
        StringAssert.Contains(rejectPromote.ErrorText, "仅记录可转为待办");
    }

    /// <summary>
    /// CR-099（设计\98，契约 v2）：App 侧词表与契约互锁——三类三状态，一个不多一个不少；
    /// 退役写法只在读入口归一，永不成为选项。Core 侧的同名互锁在 <c>ContractDriftTests</c>。
    /// </summary>
    [TestMethod]
    public void AppVocabulary_IsFrozenToThreeTypesAndThreeStatuses()
    {
        CollectionAssert.AreEqual(
            new[] { "SITE_ISSUE", "WORK_TASK", "WORK_NOTE" },
            ItemTypeSemantics.TypeChoices.Select(choice => choice.CanonicalType).ToArray());
        CollectionAssert.AreEqual(
            new[] { "问题", "待办", "记录" },
            ItemTypeSemantics.TypeChoices.Select(choice => choice.Label).ToArray());
        CollectionAssert.AreEqual(
            new[] { "安全", "质量", "进度", "协调" },
            ItemTypeSemantics.IssueCategories.ToArray());
        CollectionAssert.AreEqual(
            new[] { "OPEN", "FOLLOW_UP" },
            ItemTypeSemantics.NonTerminalLifecycleChoices.Select(choice => choice.CanonicalStatus).ToArray());

        foreach (var (retired, normalized) in new[]
                 {
                     ("DAILY_REMINDER", "WORK_TASK"),
                     ("SITE_FACT", "WORK_NOTE"),
                 })
        {
            Assert.AreEqual(normalized, ItemTypeSemantics.NormalizeType(retired));
        }

        foreach (var (retired, normalized) in new[]
                 {
                     ("IN_PROGRESS", "FOLLOW_UP"),
                     ("WAITING", "FOLLOW_UP"),
                     ("CANCELLED", "DONE"),
                 })
        {
            Assert.AreEqual(normalized, ItemTypeSemantics.NormalizeStatus(retired));
        }

        Assert.AreEqual("已闭环", ItemTypeSemantics.StatusLabel("CANCELLED"), "终止过的老行仍显示为已闭环。");
        Assert.IsTrue(ItemTypeSemantics.IsTerminal("DONE"));
        Assert.IsFalse(ItemTypeSemantics.IsTerminal("FOLLOW_UP"));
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
        public List<(string Type, string Text)> QuickCreates { get; } = [];
        public Task QuickCreateAsync(string canonicalType, string text, bool dueToday = false)
        {
            QuickCreates.Add((canonicalType, text));
            return Task.CompletedTask;
        }
        public Task CloseQuietlyAsync(ItemCardViewModel card) => Task.CompletedTask;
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
        public List<(string ItemId, bool Ignored)> CompletionIgnoreCalls { get; } = [];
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
        public Task<SiteItem> SetCompletionIgnoredAsync(string itemId, bool ignored, CancellationToken cancellationToken = default)
        {
            CompletionIgnoreCalls.Add((itemId, ignored));
            return Task.FromResult(new SiteItem { Id = itemId, CompletionIgnored = ignored ? 1 : 0 });
        }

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
