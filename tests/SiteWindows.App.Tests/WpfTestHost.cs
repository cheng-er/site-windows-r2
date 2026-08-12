using System.Windows;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.App.Tests;

/// <summary>Single STA dispatcher and Application for all WPF render contracts.</summary>
public static class WpfTestHost
{
    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim Ready = new();
    private static Thread? _thread;
    private static Dispatcher? _dispatcher;
    private static Exception? _startupFailure;

    public static void Run(Action action)
    {
        EnsureStarted();
        if (_startupFailure is not null) Assert.Fail(_startupFailure.ToString());
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        _dispatcher!.BeginInvoke(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        });
        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(60)), "Shared WPF test host timed out.");
        if (failure is not null) Assert.Fail(failure.ToString());
    }

    private static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_thread is not null) return;
            _thread = new Thread(() =>
            {
                try
                {
                    _dispatcher = Dispatcher.CurrentDispatcher;
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                }
                catch (Exception exception)
                {
                    _startupFailure = exception;
                }
                finally
                {
                    Ready.Set();
                }
                Dispatcher.Run();
            }) { IsBackground = true, Name = "SiteWindows.App.Tests.WpfHost" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        Assert.IsTrue(Ready.Wait(TimeSpan.FromSeconds(15)), "Shared WPF test host did not start.");
    }
}
