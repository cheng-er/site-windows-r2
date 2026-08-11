using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

/// <summary>CR-033 §8：冲突收件箱 ViewModel。用 fake ISyncConflictService 覆盖加载/排序透传/
/// busy 防重入/四动作/取消/失败不移除/成功刷新/非法 custom JSON。</summary>
[TestClass]
public sealed class SyncConflictViewModelTests
{
    private static SyncConflictRecord Record(string conflictId, string field = "owner", string status = "open") =>
        new(
            conflictId,
            "items",
            "item-1",
            field,
            "2026-08-11T13:00:00.000+08:00",
            "00000000000000000000000000000001",
            "\"甲\"",
            5,
            "pc-abcdefgh",
            "00000000000000000000000000000002",
            "\"乙\"",
            4,
            "pc-abcdefgh",
            "00000000000000000000000000000001",
            "00000000000000000000000000000002",
            status,
            "",
            "",
            "",
            "");

    private static SyncConflictViewModel CreateViewModel(FakeSyncConflictService service, bool confirm = true) =>
        new(service, _ => confirm);

    [TestMethod]
    public async Task Load_PassesThroughServiceOrderAndShowsCount()
    {
        var service = new FakeSyncConflictService(
            [Record("c1", "owner"), Record("c2", "priority")]);
        var viewModel = CreateViewModel(service);

        await viewModel.LoadAsync();

        Assert.AreEqual(2, viewModel.Items.Count);
        Assert.AreEqual("c1", viewModel.Items[0].ConflictId, "必须按 service 顺序透传。");
        Assert.AreEqual("c2", viewModel.Items[1].ConflictId);
        Assert.AreEqual("2 条待处理", viewModel.OpenCountText);
        Assert.IsFalse(viewModel.IsBusy);
        Assert.AreEqual("", viewModel.ErrorText);
    }

    [TestMethod]
    public async Task Load_RefreshReloadsRows()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();
        service.Rows = [Record("c1"), Record("c2")];

        await viewModel.RefreshAsync();

        Assert.AreEqual(2, viewModel.Items.Count);
        Assert.AreEqual("2 条待处理", viewModel.OpenCountText);
    }

    [TestMethod]
    public async Task Load_FailureShowsErrorAndClearsItems()
    {
        var service = new FakeSyncConflictService([Record("c1")]) { FailList = true };
        var viewModel = CreateViewModel(service);

        await viewModel.LoadAsync();

        Assert.AreEqual(0, viewModel.Items.Count);
        Assert.IsTrue(viewModel.ErrorText.Contains("加载失败", StringComparison.Ordinal), viewModel.ErrorText);
        Assert.IsFalse(viewModel.IsBusy);
    }

    [TestMethod]
    public async Task Busy_PreventsConcurrentResolutionReentry()
    {
        var service = new FakeSyncConflictService([Record("c1")]) { SlowResolve = true };
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];

        var first = item.KeepWinnerAsync();
        var second = item.KeepWinnerAsync();
        await first;
        await second;

        Assert.AreEqual(1, service.ResolveCalls, "busy 期间重复点击必须被拒。");
    }

    [TestMethod]
    public async Task KeepWinner_ResolvesAndReloadsRemovingRow()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();

        var result = await viewModel.Items[0].KeepWinnerAsync();

        Assert.AreEqual("resolved", result!.Status);
        Assert.AreEqual(SyncConflictResolutionKind.KeepWinner, service.LastKind);
        Assert.AreEqual(0, viewModel.Items.Count, "成功后刷新，该条从 open 列表消失。");
    }

    [TestMethod]
    public async Task ReapplyLoser_ResolvesWithLoserValue()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();

        var result = await viewModel.Items[0].ReapplyLoserAsync();

        Assert.AreEqual("resolved", result!.Status);
        Assert.AreEqual(SyncConflictResolutionKind.ReapplyLoser, service.LastKind);
        Assert.AreEqual(0, viewModel.Items.Count);
    }

    [TestMethod]
    public async Task Custom_ResolvesWithEnteredJson()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];
        Assert.IsFalse(item.CanSubmitCustom, "空白 JSON 不可执行。");

        item.CustomValueJson = "\"自定义值\"";

        Assert.IsTrue(item.CanSubmitCustom);
        var result = await item.SubmitCustomAsync();

        Assert.AreEqual(SyncConflictResolutionKind.Custom, service.LastKind);
        Assert.AreEqual("\"自定义值\"", service.LastCustomValueJson);
        Assert.AreEqual("resolved", result!.Status);
    }

    [TestMethod]
    public async Task Custom_InvalidJson_DisablesSubmitAndShowsError()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];

        item.CustomValueJson = "不是 JSON";

        Assert.IsFalse(item.CanSubmitCustom, "非法 JSON 必须禁用提交。");
        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => item.SubmitCustomAsync());
        Assert.IsTrue(exception.Message.Contains("JSON", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Dismiss_HidesRowAfterSuccess()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();

        var result = await viewModel.Items[0].DismissAsync();

        Assert.AreEqual("dismissed", result!.Status);
        Assert.AreEqual(SyncConflictResolutionKind.Dismiss, service.LastKind);
        Assert.AreEqual(0, viewModel.Items.Count);
    }

    [TestMethod]
    public async Task Failure_KeepsRowInListAndShowsError()
    {
        var service = new FakeSyncConflictService([Record("c1")]) { FailResolve = true };
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();

        var result = await viewModel.Items[0].KeepWinnerAsync();

        Assert.IsNull(result, "失败必须返回 null 而非抛异常。");
        Assert.AreEqual(1, service.ResolveCalls);
        Assert.AreEqual(1, viewModel.Items.Count, "失败不得先从列表隐藏再异步写。");
        Assert.IsTrue(viewModel.ErrorText.Contains("解决失败", StringComparison.Ordinal), viewModel.ErrorText);
        Assert.AreEqual("解决失败", viewModel.StatusText);
    }

    [TestMethod]
    public async Task EntityConflict_DisablesReapplyAndCustom()
    {
        var service = new FakeSyncConflictService([Record("c1", "$entity")]);
        var viewModel = CreateViewModel(service);
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];

        Assert.IsFalse(item.CanResolveWriter, "$entity 冲突必须禁用恢复败方/自定义。");
        Assert.IsTrue(item.CanKeepWinner);
        Assert.IsTrue(item.CanDismiss);
        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => item.ReapplyLoserAsync());
        Assert.IsTrue(exception.Message.Contains("$entity", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ReapplyLoser_Cancelled_DoesNotCallService()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service, confirm: false);
        await viewModel.LoadAsync();

        var result = await viewModel.Items[0].ReapplyLoserAsync();

        Assert.IsNull(result, "取消必须立即返回。");
        Assert.AreEqual(0, service.ResolveCalls, "取消不得调用 service。");
        Assert.AreEqual(1, viewModel.Items.Count, "取消不移除行。");
        Assert.AreEqual("", viewModel.ErrorText, "取消不设错误。");
        Assert.IsFalse(viewModel.IsBusy);
    }

    [TestMethod]
    public async Task Custom_Cancelled_DoesNotCallService()
    {
        var service = new FakeSyncConflictService([Record("c1")]);
        var viewModel = CreateViewModel(service, confirm: false);
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];
        item.CustomValueJson = "\"自定义值\"";

        var result = await item.SubmitCustomAsync();

        Assert.IsNull(result);
        Assert.AreEqual(0, service.ResolveCalls, "取消不得调用 service。");
        Assert.AreEqual(1, viewModel.Items.Count);
        Assert.AreEqual("", viewModel.ErrorText);
        Assert.IsFalse(viewModel.IsBusy);
    }

    [TestMethod]
    public async Task WinnerIsOpB_MetadataStillMatchesWinnerAndLoser()
    {
        // winner=opB（0000...0002），loser=opA（0000...0001）：value/opId/version/origin 四元组必须成对。
        var record = new SyncConflictRecord(
            "c1",
            "items",
            "item-1",
            "owner",
            "2026-08-11T13:00:00.000+08:00",
            "00000000000000000000000000000001",
            "\"甲\"",
            4,
            "pc-aaaaaaa1",
            "00000000000000000000000000000002",
            "\"乙\"",
            9,
            "pc-bbbbbbb2",
            "00000000000000000000000000000002",
            "00000000000000000000000000000001",
            "open",
            "",
            "",
            "",
            "");
        var viewModel = CreateViewModel(new FakeSyncConflictService([record]));
        await viewModel.LoadAsync();
        var item = viewModel.Items[0];

        Assert.IsFalse(item.IsWinnerOpA);
        Assert.AreEqual("00000000000000000000000000000002", item.WinnerOpId);
        Assert.AreEqual("\"乙\"", item.WinnerValueJson);
        Assert.AreEqual(9L, item.WinnerLogicalVersion);
        Assert.AreEqual("pc-bbbbbbb2", item.WinnerOrigin);
        Assert.AreEqual("00000000000000000000000000000001", item.LoserOpId);
        Assert.AreEqual("\"甲\"", item.LoserValueJson);
        Assert.AreEqual(4L, item.LoserLogicalVersion);
        Assert.AreEqual("pc-aaaaaaa1", item.LoserOrigin);
    }

    private sealed class FakeSyncConflictService : ISyncConflictService
    {
        public FakeSyncConflictService(IReadOnlyList<SyncConflictRecord> rows)
        {
            Rows = rows.ToList();
        }

        public List<SyncConflictRecord> Rows { get; set; }
        public bool FailList { get; set; }
        public bool FailResolve { get; set; }
        public bool SlowResolve { get; set; }
        public int ResolveCalls { get; private set; }
        public SyncConflictResolutionKind? LastKind { get; private set; }
        public string? LastCustomValueJson { get; private set; }

        public Task<IReadOnlyList<SyncConflictRecord>> ListOpenAsync(CancellationToken cancellationToken = default)
        {
            if (FailList)
            {
                throw new InvalidOperationException("注入的列表失败");
            }

            return Task.FromResult<IReadOnlyList<SyncConflictRecord>>(Rows);
        }

        public async Task<SyncConflictResolutionResult> ResolveAsync(
            SyncConflictResolutionRequest request,
            CancellationToken cancellationToken = default)
        {
            ResolveCalls++;
            LastKind = request.Kind;
            LastCustomValueJson = request.CustomValueJson;
            if (SlowResolve)
            {
                await Task.Delay(50);
            }

            if (FailResolve)
            {
                throw new InvalidOperationException("注入的解决失败");
            }

            Rows = Rows.Where(row => row.ConflictId != request.ConflictId).ToList();
            return new SyncConflictResolutionResult(
                request.ConflictId,
                request.Kind == SyncConflictResolutionKind.Dismiss ? "dismissed" : "resolved",
                request.Kind switch
                {
                    SyncConflictResolutionKind.KeepWinner => "keep_winner",
                    SyncConflictResolutionKind.ReapplyLoser => "reapply_loser",
                    SyncConflictResolutionKind.Custom => "custom",
                    _ => "",
                },
                "");
        }
    }
}
