using System.Windows.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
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

    [TestMethod]
    public async Task LoadAsync_ShowsSingleNextActionWhenOnlyNextActionIsFilled()
    {
        var viewModel = new DossierViewModel();
        var item = new SiteItem
        {
            Id = "task-1",
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "周五复查基坑",
            NextAction = "周五复查",
            NextSteps = "[]",
            CreatedAt = "2026-08-12T08:00:00+08:00",
            UpdatedAt = "2026-08-12T08:00:00+08:00",
        };

        await viewModel.LoadAsync(new FakeQuery([]), new ItemCardViewModel(item));

        Assert.IsFalse(viewModel.HasChecklist);
        Assert.IsTrue(viewModel.HasSingleNextAction);
        Assert.AreEqual("周五复查", viewModel.SingleNextActionText);
    }

    [TestMethod]
    public async Task LoadAsync_PrefersChecklistOverSingleNextAction()
    {
        var viewModel = new DossierViewModel();
        var item = new SiteItem
        {
            Id = "task-2",
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "分条待办",
            NextAction = "应被清单盖住",
            NextSteps = """[{"text":"回环一步","done":0,"done_at":""}]""",
            CreatedAt = "2026-08-12T08:00:00+08:00",
            UpdatedAt = "2026-08-12T08:00:00+08:00",
        };

        await viewModel.LoadAsync(new FakeQuery([]), new ItemCardViewModel(item));

        Assert.IsTrue(viewModel.HasChecklist);
        Assert.IsFalse(viewModel.HasSingleNextAction);
        Assert.AreEqual("回环一步", viewModel.ChecklistSteps[0].Text);
        Assert.AreEqual("", viewModel.SingleNextActionText);
    }

    [TestMethod]
    public async Task LoadAsync_NoteTextStripsTitleLine_AndCreatedFooterUsesSource()
    {
        var viewModel = new DossierViewModel();
        var item = new SiteItem
        {
            Id = "task-3",
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "蜗壳混凝土施工协同管理\n仓面交接后才能拆模。",
            CreatedAt = "2026-08-12T08:00:00+08:00",
            CreatedBy = "pc",
            UpdatedAt = "2026-08-12T08:00:00+08:00",
            DueAt = "2026-08-18T00:00:00+08:00",
            Priority = "督办",
        };

        await viewModel.LoadAsync(new FakeQuery([]), new ItemCardViewModel(item));

        Assert.AreEqual("蜗壳混凝土施工协同管理", viewModel.TitleText);
        Assert.AreEqual("仓面交接后才能拆模。", viewModel.NoteText);
        Assert.AreEqual("8月12日由电脑端创建", viewModel.CreatedFooterText);
        Assert.IsTrue(viewModel.IsImportant);
        Assert.IsTrue(viewModel.HasDue);
    }

    [TestMethod]
    public async Task AddStepAsync_FromEmpty_WritesSingleNextAction()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "", NextSteps: "[]");

        await viewModel.AddStepAsync("  周五复查  ");

        var fields = host.LastPatch!.Fields;
        Assert.AreEqual("周五复查", fields["next_action"]);
        Assert.AreEqual("[]", fields["next_steps"]);
        CollectionAssert.AreEqual(new[] { "已添加下一步" }, host.Toasts);
    }

    [TestMethod]
    public async Task AddStepAsync_FromSingleNextAction_PromotesToChecklist()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "周五复查", NextSteps: "[]");

        await viewModel.AddStepAsync("回环第二步");

        var fields = host.LastPatch!.Fields;
        Assert.AreEqual("", fields["next_action"]);
        var steps = NextStepList.Parse(fields["next_steps"] as string);
        Assert.AreEqual(2, steps.Count);
        Assert.AreEqual("周五复查", steps[0].Text);
        Assert.IsFalse(steps[0].Done);
        Assert.AreEqual("回环第二步", steps[1].Text);
        Assert.IsFalse(steps[1].Done);
    }

    [TestMethod]
    public async Task AddStepAsync_FromChecklist_AppendsAndKeepsDoneState()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(
            host,
            NextAction: "",
            NextSteps: """[{"text":"已做","done":1,"done_at":"2026-08-12T08:00:00+08:00"},{"text":"未做","done":0,"done_at":""}]""");

        await viewModel.AddStepAsync("第三条");

        var fields = host.LastPatch!.Fields;
        Assert.AreEqual("", fields["next_action"]);
        var steps = NextStepList.Parse(fields["next_steps"] as string);
        Assert.AreEqual(3, steps.Count);
        Assert.AreEqual("已做", steps[0].Text);
        Assert.IsTrue(steps[0].Done);
        Assert.AreEqual("2026-08-12T08:00:00+08:00", steps[0].DoneAt);
        Assert.AreEqual("未做", steps[1].Text);
        Assert.IsFalse(steps[1].Done);
        Assert.AreEqual("第三条", steps[2].Text);
        Assert.IsFalse(steps[2].Done);
    }

    [TestMethod]
    public async Task AddStepAsync_Whitespace_DoesNotPatch()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "", NextSteps: "[]");

        await viewModel.AddStepAsync("   ");
        await viewModel.AddStepAsync("");

        Assert.IsNull(host.LastPatch);
        Assert.AreEqual(0, host.Toasts.Count);
    }

    [TestMethod]
    public async Task DeleteStepAsync_SingleNextAction_ClearsNextAction()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "周五复查", NextSteps: "[]");

        await viewModel.DeleteStepAsync(0);

        var fields = host.LastPatch!.Fields;
        Assert.AreEqual("", fields["next_action"]);
        Assert.AreEqual("[]", fields["next_steps"]);
        CollectionAssert.Contains(host.Toasts, "已删除下一步");
    }

    [TestMethod]
    public async Task RenameStepAsync_UpdatesSingleNextAction()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "周五复查", NextSteps: "[]");

        await viewModel.RenameStepAsync(0, "周一复查");

        Assert.AreEqual("周一复查", host.LastPatch!.Fields["next_action"]);
        Assert.AreEqual("[]", host.LastPatch.Fields["next_steps"]);
    }

    [TestMethod]
    public async Task ToggleStepAsync_SingleNextAction_WritesDoneChecklistThenOpensClosureDialog()
    {
        // CR-B10（用户裁定②甲）：勾完最后一条**不得**静默闭环。
        // 「已闭环」是终态、全仓没有反向写路径，闭环措施又要进日报与档案 —— 必须让用户过一次弹窗。
        var host = new RecordingHost();
        var interaction = new RecordingInteraction();
        var previous = AppInteraction.Current;
        AppInteraction.Current = interaction;
        try
        {
            var viewModel = await LoadWithHostAsync(host, NextAction: "周五复查", NextSteps: "[]");

            await viewModel.ToggleStepAsync(0);

            var steps = NextStepList.Parse(host.LastPatch!.Fields["next_steps"] as string);
            Assert.AreEqual("", host.LastPatch.Fields["next_action"]);
            Assert.AreEqual(1, steps.Count);
            Assert.IsTrue(steps[0].Done);
            Assert.AreEqual(1, interaction.CloseDialogs.Count, "勾完最后一条必须打开闭环弹窗。");
            Assert.AreEqual(CloseMode.Normal, interaction.CloseDialogs[0]);
        }
        finally
        {
            AppInteraction.Current = previous;
        }
    }

    [TestMethod]
    public async Task SetRemindPresetAsync_WritesRemindAt()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "", NextSteps: "[]");

        await viewModel.SetRemindPresetAsync("hour");

        Assert.IsFalse(string.IsNullOrWhiteSpace(host.LastPatch!.Fields["remind_at"] as string));
        StringAssert.Contains(host.Toasts[0], "已设置提醒");
    }

    [TestMethod]
    public async Task SaveNoteAsync_AppendsTimelineNote()
    {
        var host = new RecordingHost();
        var viewModel = await LoadWithHostAsync(host, NextAction: "", NextSteps: "[]");

        await viewModel.SaveNoteAsync("仓面交接后再拆。");

        Assert.AreEqual("note", host.LastTimeline!.Action);
        Assert.AreEqual("仓面交接后再拆。", host.LastTimeline.Content);
        CollectionAssert.Contains(host.Toasts, "已保存备注");
    }

    private static async Task<DossierViewModel> LoadWithHostAsync(
        RecordingHost host,
        string NextAction,
        string NextSteps)
    {
        var viewModel = new DossierViewModel { Host = host };
        var item = new SiteItem
        {
            Id = "task-add",
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            CanonicalStatus = "OPEN",
            Status = "未处理",
            Text = "基坑复查",
            NextAction = NextAction,
            NextSteps = NextSteps,
            CreatedAt = "2026-08-12T08:00:00+08:00",
            UpdatedAt = "2026-08-12T08:00:00+08:00",
        };
        host.Items.Add(item);
        await viewModel.LoadAsync(new FakeQuery([], host.Items), new ItemCardViewModel(item));
        return viewModel;
    }

    /// <summary>只记不弹的交互桩：用来断言"闭环走没走弹窗"。</summary>
    private sealed class RecordingInteraction : IAppInteraction
    {
        public List<CloseMode> CloseDialogs { get; } = [];

        public bool ShowCloseItem(IWriteHost host, ItemCardViewModel card, CloseMode mode = CloseMode.Normal)
        {
            CloseDialogs.Add(mode);
            return true;
        }

        public bool ShowNewItem(IWriteHost host, string? presetType = null, NewItemPrefill? prefill = null) => true;
        public bool ShowCompleteItem(IWriteHost host, ItemCardViewModel card, AiPrefillSuggestion? suggestion = null) => true;
        public bool ShowCompleteItemEdit(IWriteHost host, ItemCardViewModel card) => true;
        public bool ShowPromoteItem(IWriteHost host, ItemCardViewModel card) => true;
        public bool ShowPostponeItem(IWriteHost host, ItemCardViewModel card) => true;
        public bool ShowAuditLog(IAuditLogStore store, IWriteHost host) => true;
        public bool ShowWebDavConfig(SyncConfigService service, IWriteHost host) => true;
        public bool Confirm(string message, string caption = "确认") => true;
        public void Alert(string title, string message) { }
        public IReadOnlyList<string> PickFiles() => [];
    }

    private sealed class RecordingHost : IWriteHost
    {
        public ItemPatch? LastPatch { get; set; }
        public TimelineAppendRequest? LastTimeline { get; set; }
        public List<string> Toasts { get; } = [];
        public List<SiteItem> Items { get; } = [];

        public IQueryService Query => new FakeQuery([], Items);
        public IItemWriter Writer => new RecordingWriter(this);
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
        public void ShowToast(string message) => Toasts.Add(message);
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

        private sealed class RecordingWriter(RecordingHost host) : IItemWriter
        {
            public Task<SiteItem> PatchAsync(string itemId, ItemPatch patch, CancellationToken cancellationToken = default)
            {
                host.LastPatch = patch;
                return Task.FromResult(new SiteItem { Id = itemId });
            }

            public Task<SiteItem> CreateAsync(ItemDraft draft, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<SiteItem> SetStepDoneAsync(string itemId, int stepIndex, bool done, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<SiteItem> SetCompletionIgnoredAsync(string itemId, bool ignored, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<SiteItem> SetLifecycleStatusAsync(string itemId, string canonicalStatus, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<SiteItem> CloseAsync(string itemId, string result, CloseMode mode, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<SiteItem> DeleteAsync(string itemId, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<TimelineEntry> AppendTimelineAsync(string itemId, TimelineAppendRequest request, CancellationToken cancellationToken = default)
            {
                host.LastTimeline = request;
                return Task.FromResult(new TimelineEntry { ItemId = itemId, Action = request.Action, Content = request.Content });
            }
            public Task<PromotionResult> PromoteAsync(string noteId, PromotionDraft draft, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }
    }

    private sealed class FakeQuery(IReadOnlyList<ProgressNode> nodes, IReadOnlyList<SiteItem>? items = null) : IQueryService
    {
        public Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(nodes);

        public Task<IReadOnlyList<SiteItem>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(items ?? Array.Empty<SiteItem>());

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
