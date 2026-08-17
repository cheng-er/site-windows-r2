using System.Collections.ObjectModel;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class AppThreadTests
{
    // 原名 Post_OnDispatcherThread_RunsSynchronously_AndSnapshotCopies，断言"CheckAccess 为真时
    // Post 必须同步执行"——那正是 2026-08-17 v3.3 生产卡死的根因，**本测试把错误行为固化了**。
    // 改为断言投递语义；就地执行的契约见 AppThreadReentrancyTests。
    [TestMethod]
    public void Post_OnDispatcherThread_DefersToNextTurn_AndSnapshotCopies()
    {
        WpfTestHost.Run(() =>
        {
            var previous = AppThread.Dispatcher;
            AppThread.Dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                var ran = false;
                AppThread.Post(() => ran = true);
                Assert.IsFalse(ran, "R1：Post 一律投递，绝不在调用方栈上就地执行。");
                Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
                Assert.IsTrue(ran, "投递的动作必须在随后的调度轮次里执行。");

                var source = new List<int> { 1, 2, 3 };
                var copy = AppThread.Snapshot(source);
                CollectionAssert.AreEqual(source, copy.ToList());
                Assert.AreNotSame(source, copy);
            }
            finally
            {
                AppThread.Dispatcher = previous;
            }
        });
    }

    [TestMethod]
    public void Snapshot_FromOtherThread_WhileCollectionGrows_DoesNotThrow()
    {
        var previous = AppThread.Dispatcher;
        Dispatcher? appDispatcher = null;
        ObservableCollection<int>? items = null;
        using var ready = new ManualResetEventSlim();
        using var added = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            items = new ObservableCollection<int>();
            appDispatcher = Dispatcher.CurrentDispatcher;
            var remaining = 200;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
            timer.Tick += (_, _) =>
            {
                if (remaining <= 0)
                {
                    timer.Stop();
                    added.Set();
                    return;
                }
                items.Add(200 - remaining);
                remaining--;
            };
            timer.Start();
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "AppThreadTests.SnapshotSta" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(5)), "STA dispatcher did not start.");
        AppThread.Dispatcher = appDispatcher!;
        try
        {
            IReadOnlyList<int>? last = null;
            for (var i = 0; i < 80; i++)
            {
                var snap = AppThread.Snapshot(items);
                var once = snap.ToList();
                var twice = snap.ToList();
                CollectionAssert.AreEqual(once, twice);
                last = snap;
                Thread.Sleep(5);
            }
            Assert.IsTrue(added.Wait(TimeSpan.FromSeconds(10)), "collection did not finish adding.");
            var finalCopy = AppThread.Snapshot(items);
            Assert.AreEqual(200, items!.Count);
            Assert.AreEqual(200, finalCopy.Count);
            Assert.IsNotNull(last);
        }
        finally
        {
            appDispatcher!.InvokeShutdown();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)));
            AppThread.Dispatcher = previous;
        }
    }

    [TestMethod]
    public void Post_FromOtherThread_RunsOnAppThread()
    {
        var previous = AppThread.Dispatcher;
        Dispatcher? appDispatcher = null;
        int? postedThreadId = null;
        int appThreadId = 0;
        using var ready = new ManualResetEventSlim();
        using var posted = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            appThreadId = Environment.CurrentManagedThreadId;
            appDispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "AppThreadTests.PostSta" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(5)));
        AppThread.Dispatcher = appDispatcher!;
        try
        {
            AppThread.Post(() =>
            {
                postedThreadId = Environment.CurrentManagedThreadId;
                posted.Set();
            });
            Assert.IsTrue(posted.Wait(TimeSpan.FromSeconds(5)), "Post did not run on app thread.");
            Assert.AreEqual(appThreadId, postedThreadId);
            Assert.AreNotEqual(Environment.CurrentManagedThreadId, postedThreadId);
        }
        finally
        {
            appDispatcher!.InvokeShutdown();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)));
            AppThread.Dispatcher = previous;
        }
    }

    [TestMethod]
    public void Snapshot_AfterDispatcherShutdown_DoesNotThrow_ReturnsEmptyOrLast()
    {
        var previous = AppThread.Dispatcher;
        Dispatcher? appDispatcher = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            appDispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "AppThreadTests.ShutdownSta" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(5)), "STA dispatcher did not start.");
        AppThread.Dispatcher = appDispatcher!;
        try
        {
            appDispatcher!.InvokeShutdown();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)), "STA dispatcher did not exit.");

            IReadOnlyList<int>? snap = null;
            Exception? thrown = null;
            try
            {
                snap = AppThread.Snapshot(new[] { 1, 2, 3 });
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            Assert.IsNull(thrown, thrown?.ToString());
            Assert.IsNotNull(snap);
            Assert.AreEqual(0, snap.Count);
        }
        finally
        {
            AppThread.Dispatcher = previous;
        }
    }
}
