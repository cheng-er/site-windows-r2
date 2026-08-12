using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

/// <summary>
/// D7：同步配置门锁必须是有限等待。waiter 成功返回时由调用方持有门锁；
/// 失败（超时）返回 false 且绝不 Release。测试注入 TimeSpan.Zero，不按真实 2 秒等待。
/// </summary>
[TestClass]
public sealed class SyncConfigurationGateWaiterTests
{
    [TestMethod]
    public async Task TryAcquireAsync_WhenGateIsOccupied_TimesOutReportsOnceAndNeverReleases()
    {
        var gate = new SemaphoreSlim(1, 1);
        var diagnostics = new List<string>();
        await gate.WaitAsync();

        var waiter = CreateWaiter(gate, TimeSpan.Zero, diagnostics.Add);
        var acquired = await TryAcquireAsync(waiter);

        Assert.IsFalse(acquired, "被占用的门锁必须超时失败。");
        Assert.AreEqual(1, diagnostics.Count, "超时必须恰好写一次诊断。");
        Assert.IsFalse(string.IsNullOrWhiteSpace(diagnostics[0]));
        Assert.AreEqual(0, gate.CurrentCount, "失败路径绝不 Release：占用方仍持有门锁。");
        gate.Release();
        Assert.AreEqual(1, gate.CurrentCount, "只有占用方自己 Release 才能恢复。");
    }

    [TestMethod]
    public async Task TryAcquireAsync_WhenGateIsFree_ReturnsTrueAndCallerHoldsTheGate()
    {
        var gate = new SemaphoreSlim(1, 1);
        var diagnostics = new List<string>();

        var waiter = CreateWaiter(gate, TimeSpan.Zero, diagnostics.Add);
        var acquired = await TryAcquireAsync(waiter);

        Assert.IsTrue(acquired, "可用门锁必须立即获取。");
        Assert.AreEqual(0, diagnostics.Count);
        Assert.AreEqual(0, gate.CurrentCount, "返回 true 后调用方确实持有门锁。");
        gate.Release();
        Assert.AreEqual(1, gate.CurrentCount, "调用方 Release 后恢复为 1。");
    }

    [TestMethod]
    public async Task TryAcquireAsync_WithRealTimeout_EventuallyTimesOutWithoutReleasing()
    {
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var diagnostics = new List<string>();

        var waiter = CreateWaiter(gate, TimeSpan.FromMilliseconds(30), diagnostics.Add);
        var acquired = await TryAcquireAsync(waiter);

        Assert.IsFalse(acquired);
        Assert.AreEqual(1, diagnostics.Count);
        Assert.AreEqual(0, gate.CurrentCount, "超时方不得夺走占用方的持有权。");
        gate.Release();
    }

    private static object CreateWaiter(SemaphoreSlim gate, TimeSpan timeout, Action<string> onDiagnostic)
    {
        var type = typeof(AppEnvironment).Assembly.GetType("SiteWindows.App.Services.SyncConfigurationGateWaiter");
        if (type is null)
            Assert.Fail("SiteWindows.App.Services.SyncConfigurationGateWaiter 类型缺失，冻结 API 未落地。");
        var ctor = type.GetConstructor(new[] { typeof(SemaphoreSlim), typeof(TimeSpan), typeof(Action<string>) });
        if (ctor is null || !ctor.IsPublic || ctor.IsStatic)
            Assert.Fail("SyncConfigurationGateWaiter 缺少 public (SemaphoreSlim, TimeSpan, Action<string>) 构造函数，冻结 API 未落地。");
        return ctor.Invoke(new object[] { gate, timeout, onDiagnostic });
    }

    private static async Task<bool> TryAcquireAsync(object waiter)
    {
        var method = waiter.GetType().GetMethod("TryAcquireAsync", Type.EmptyTypes);
        if (method is null || !method.IsPublic || method.IsStatic || method.ReturnType != typeof(Task<bool>))
            Assert.Fail("SyncConfigurationGateWaiter 缺少 public instance TryAcquireAsync()（返回 Task<bool>），冻结 API 未落地。");
        return await (Task<bool>)method.Invoke(waiter, null)!;
    }
}
