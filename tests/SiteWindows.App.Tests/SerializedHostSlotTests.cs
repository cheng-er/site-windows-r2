using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class SerializedHostSlotTests
{
    private sealed class FakeHost
    {
        public int Id { get; init; }
    }

    [TestMethod]
    public async Task EnsureStartedAsync_ConcurrentCalls_StartOnce()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<FakeHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var host = new FakeHost { Id = 1 };

        Task<FakeHost?> Start()
        {
            Interlocked.Increment(ref starts);
            entered.TrySetResult();
            return release.Task!;
        }

        var first = slot.EnsureStartedAsync(Start);
        await entered.Task;
        var second = slot.EnsureStartedAsync(Start);
        Assert.AreEqual(1, starts);
        Assert.IsFalse(second.IsCompleted);
        release.SetResult(host);
        Assert.AreSame(host, await first);
        Assert.AreSame(host, await second);
        Assert.AreEqual(1, starts);
        Assert.AreSame(host, slot.Current);
    }

    [TestMethod]
    public async Task RestartAsync_NeverExceedsOneActiveInstance()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var active = 0;
        var maxActive = 0;
        var starts = 0;
        var stops = 0;
        var firstStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FakeHost?> Start()
        {
            Interlocked.Increment(ref starts);
            var n = Interlocked.Increment(ref active);
            int snap;
            do
            {
                snap = Volatile.Read(ref maxActive);
            } while (n > snap && Interlocked.CompareExchange(ref maxActive, n, snap) != snap);
            return Task.FromResult<FakeHost?>(new FakeHost());
        }

        async Task Stop(FakeHost _)
        {
            var n = Interlocked.Increment(ref stops);
            if (n == 1)
            {
                firstStopEntered.TrySetResult();
                await releaseFirstStop.Task;
            }
            Interlocked.Decrement(ref active);
        }

        Assert.IsNotNull(await slot.EnsureStartedAsync(Start));
        Assert.AreEqual(1, Volatile.Read(ref starts));
        Assert.AreEqual(1, Volatile.Read(ref active));

        var restarts = new Task[8];
        restarts[0] = slot.RestartAsync(Stop, Start);
        await firstStopEntered.Task;
        for (var i = 1; i < restarts.Length; i++)
            restarts[i] = slot.RestartAsync(Stop, Start);

        Assert.AreEqual(8, restarts.Count(t => !t.IsCompleted));
        for (var i = 1; i < restarts.Length; i++)
            Assert.IsFalse(restarts[i].IsCompleted);
        Assert.AreEqual(1, Volatile.Read(ref starts));
        Assert.AreEqual(1, Volatile.Read(ref stops));
        Assert.AreEqual(1, Volatile.Read(ref active));

        releaseFirstStop.SetResult();
        await Task.WhenAll(restarts);
        Assert.AreEqual(1, Volatile.Read(ref active));
        Assert.AreEqual(1, Volatile.Read(ref maxActive));
        Assert.AreEqual(8, Volatile.Read(ref stops));
        Assert.AreEqual(9, Volatile.Read(ref starts));
        Assert.IsNotNull(slot.Current);
    }

    [TestMethod]
    public async Task RestartAsync_Twice_CurrentIsLastInstance()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var first = new FakeHost { Id = 1 };
        var second = new FakeHost { Id = 2 };
        var third = new FakeHost { Id = 3 };
        Assert.AreSame(first, await slot.EnsureStartedAsync(() => Task.FromResult<FakeHost?>(first)));
        Assert.AreSame(second, await slot.RestartAsync(_ => Task.CompletedTask, () => Task.FromResult<FakeHost?>(second)));
        Assert.AreSame(third, await slot.RestartAsync(_ => Task.CompletedTask, () => Task.FromResult<FakeHost?>(third)));
        Assert.AreSame(third, slot.Current);
    }

    [TestMethod]
    public async Task EnsureStartedAsync_StartFailure_AllowsRetry()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var attempts = 0;
        Task<FakeHost?> Start()
        {
            attempts++;
            if (attempts == 1) throw new InvalidOperationException("start-fail");
            return Task.FromResult<FakeHost?>(new FakeHost { Id = 2 });
        }

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => slot.EnsureStartedAsync(Start));
        Assert.IsNull(slot.Current);
        var host = await slot.EnsureStartedAsync(Start);
        Assert.IsNotNull(host);
        Assert.AreEqual(2, host.Id);
        Assert.AreSame(host, slot.Current);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task RestartAsync_StopFailure_DoesNotStartReplacement()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var original = new FakeHost { Id = 1 };
        Assert.AreSame(original, await slot.EnsureStartedAsync(() => Task.FromResult<FakeHost?>(original)));
        var starts = 0;
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            slot.RestartAsync(
                _ => throw new InvalidOperationException("stop-fail"),
                () =>
                {
                    starts++;
                    return Task.FromResult<FakeHost?>(new FakeHost { Id = 2 });
                }));
        Assert.AreEqual(0, starts);
        Assert.AreSame(original, slot.Current);
    }

    [TestMethod]
    public async Task StopIfCurrentAsync_OldInstance_DoesNotStopReplacement()
    {
        var slot = new SerializedHostSlot<FakeHost>();
        var first = new FakeHost { Id = 1 };
        var second = new FakeHost { Id = 2 };
        var stopped = new List<FakeHost>();
        Task Stop(FakeHost host)
        {
            stopped.Add(host);
            return Task.CompletedTask;
        }

        Assert.AreSame(first, await slot.EnsureStartedAsync(() => Task.FromResult<FakeHost?>(first)));
        Assert.AreSame(second, await slot.RestartAsync(Stop, () => Task.FromResult<FakeHost?>(second)));
        await slot.StopIfCurrentAsync(first, Stop);
        Assert.AreSame(second, slot.Current);
        Assert.AreEqual(1, stopped.Count);
        Assert.AreSame(first, stopped[0]);
    }
}