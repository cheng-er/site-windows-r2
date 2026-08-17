using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Tests;

/// <summary>
/// v3.3 生产卡死的防回潮契约（2026-08-17）。
/// 根因：<c>AppThread.Post</c> 在应用线程上就地执行，于是 <c>BlazorDialogHost.ShowModal</c> 的
/// <c>PushFrame</c> 开在了 WebView2 的 <c>OnWebMessageReceived</c> 回调内、Blazor 渲染器的事件派发之中；
/// 渲染器回不到批次结束 → 弹窗永远画不出来 → 没人能点 <c>Complete()</c> → 程序永久锁死。
/// 浏览器电路走跨线程分支（天然 BeginInvoke）故探针全绿，桌面照死——两条分支必须一致。
/// </summary>
[TestClass]
public sealed class AppThreadReentrancyTests
{
    [TestMethod]
    public void Post_NeverRunsInline_EvenWhenAlreadyOnAppThread()
    {
        WpfTestHost.Run(() =>
        {
            AppThread.Dispatcher = Dispatcher.CurrentDispatcher;
            var ran = false;

            AppThread.Post(() => ran = true);

            Assert.IsFalse(
                ran,
                "R1：Post 必须投递。就地执行会把 PushFrame 开进 WebView2 回调里，弹窗画不出来即永久卡死。");

            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            Assert.IsTrue(ran, "投递的动作必须在随后的调度轮次里真的执行。");
        });
    }

    [TestMethod]
    public void RunOrPost_RunsInline_OnAppThread()
    {
        WpfTestHost.Run(() =>
        {
            AppThread.Dispatcher = Dispatcher.CurrentDispatcher;
            var ran = false;

            AppThread.RunOrPost(() => ran = true);

            Assert.IsTrue(ran, "收尾动作（取消订阅）必须立即生效，不能推迟到下一轮。");
        });
    }

    [TestMethod]
    public void ShowModal_NestedOpen_ReturnsFalse_InsteadOfThrowing()
    {
        WpfTestHost.Run(() =>
        {
            var host = new BlazorDialogHost(Dispatcher.CurrentDispatcher);
            bool? nested = null;

            host.Changed += () =>
            {
                if (host.ActiveDialog is null) return;
                // 模拟用户双击：第一次的嵌套泵里又跑到一次 ShowModal。
                nested ??= host.ShowModal(new object());
                host.Complete(true);
            };

            var result = host.ShowModal(new object());

            Assert.IsTrue(result);
            Assert.IsFalse(
                nested!.Value,
                "嵌套打开必须返回 false。在 Dispatcher 回调里抛未捕获异常会直接崩掉整个程序。");
        });
    }
}
