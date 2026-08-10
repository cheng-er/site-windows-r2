using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class PeerSyncCoordinatorTests
{
    [TestMethod]
    public void ShouldRunPhoneSync_Disables03OnlyForEnabledSecondary()
    {
        Assert.IsFalse(PeerSyncCoordinator.ShouldRunPhoneSync(multiEndpointEnabled: true, "secondary"));
        Assert.IsTrue(PeerSyncCoordinator.ShouldRunPhoneSync(multiEndpointEnabled: true, "primary"));
        Assert.IsTrue(PeerSyncCoordinator.ShouldRunPhoneSync(multiEndpointEnabled: false, "secondary"));
    }

    [TestMethod]
    public async Task NotifyConfigurationChanged_EnablesImmediatePrimaryRun()
    {
        var enabled = false;
        var role = "primary";
        var service = new FakePeerC2CService();
        await using var coordinator = new PeerSyncCoordinator(
            service,
            new FakePeerDeviceService("pc-local"),
            () => enabled,
            () => role,
            TimeSpan.FromHours(1),
            () => DateTimeOffset.Parse("2026-08-09T11:00:00+08:00"));

        coordinator.Start();
        await Task.Delay(50);
        Assert.AreEqual(0, service.CallCount);

        enabled = true;
        coordinator.NotifyConfigurationChanged();
        var call = await service.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual("pc-local", call.DeviceId);
        Assert.IsTrue(call.RelayPhoneChanges);
        await WaitUntilAsync(() => !coordinator.Snapshot.IsRunning);
        Assert.AreEqual("多端同步正常", coordinator.Snapshot.StateText);
        Assert.AreEqual(1, coordinator.Snapshot.AppliedCount);
    }

    [TestMethod]
    public async Task SecondaryRole_NeverRequestsPhoneRelay()
    {
        var service = new FakePeerC2CService();
        await using var coordinator = new PeerSyncCoordinator(
            service,
            new FakePeerDeviceService("pc-secondary"),
            () => true,
            () => "secondary",
            TimeSpan.FromHours(1));

        coordinator.Start();
        var call = await service.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(call.RelayPhoneChanges);
    }

    [TestMethod]
    public async Task DisablingMultiEndpoint_CancelsActiveRunAndPreventsFurtherActions()
    {
        var enabled = true;
        var service = new FakePeerC2CService { BlockUntilCancelled = true };
        await using var coordinator = new PeerSyncCoordinator(
            service,
            new FakePeerDeviceService("pc-local"),
            () => enabled,
            () => "primary",
            TimeSpan.FromMilliseconds(20));

        coordinator.Start();
        _ = await service.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(2));
        enabled = false;
        coordinator.NotifyConfigurationChanged();
        await service.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var callsAtDisable = service.CallCount;
        await Task.Delay(80);

        Assert.AreEqual(callsAtDisable, service.CallCount);
        Assert.AreEqual("多端同步已关闭", coordinator.Snapshot.StateText);
    }

    [TestMethod]
    public async Task MissingRole_ReportsConfigurationProblemWithoutRemoteAction()
    {
        var service = new FakePeerC2CService();
        await using var coordinator = new PeerSyncCoordinator(
            service,
            new FakePeerDeviceService("pc-local"),
            () => true,
            () => "",
            TimeSpan.FromHours(1));
        var observed = new TaskCompletionSource<PeerSyncSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.StatusChanged += snapshot =>
        {
            if (snapshot.StateText == "多端同步配置未完成") observed.TrySetResult(snapshot);
        };

        coordinator.Start();
        var snapshot = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(0, service.CallCount);
        StringAssert.Contains(snapshot.Error, "主机或从机");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.IsTrue(condition(), "等待协调器状态超时。");
    }

    private sealed class FakePeerDeviceService(string deviceId) : IPeerDeviceService
    {
        public Task<string> GetOrCreateDeviceIdAsync(CancellationToken ct = default) =>
            Task.FromResult(deviceId);
    }

    private sealed class FakePeerC2CService : IPeerC2CService
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public bool BlockUntilCancelled { get; init; }
        public TaskCompletionSource<Call> FirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PeerC2CRunResult> SyncOnceAsync(
            string deviceId,
            bool relayPhoneChanges,
            DateTimeOffset now,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            FirstCall.TrySetResult(new Call(deviceId, relayPhoneChanges));
            if (BlockUntilCancelled)
            {
                using var registration = ct.Register(() => Cancelled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return new PeerC2CRunResult
            {
                PublishedRevision = 3,
                Peers =
                [
                    new PeerC2CPeerResult
                    {
                        DeviceId = "pc-peer",
                        GeneratedAt = "2026-08-09T10:00:00+08:00",
                        Merge = new PeerMergeResult
                        {
                            PeerId = "pc-peer",
                            MergedAt = now,
                            AddedCount = 1,
                        },
                    },
                ],
            };
        }
    }

    private sealed record Call(string DeviceId, bool RelayPhoneChanges);
}
