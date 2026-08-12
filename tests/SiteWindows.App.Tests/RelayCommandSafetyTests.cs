using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Tests;

/// <summary>
/// R5：命令不得吞崩溃 —— 异步命令经 Func&lt;Task&gt; 路径等待，
/// 异常走 onError 上报，绝不成为 async void 撕裂进程。
/// </summary>
[TestClass]
public sealed class RelayCommandSafetyTests
{
    [TestMethod]
    public async Task AsyncCommand_BodyThrowing_SurfacesThroughOnError_AndDoesNotTearDown()
    {
        Exception? surfaced = null;
        var command = new RelayCommand(
            async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            },
            onError: exception => surfaced = exception);

        command.Execute(null);
        await Task.Delay(100);

        Assert.IsNotNull(surfaced, "命令体抛出的异常必须经 onError 上报。");
        Assert.AreEqual("boom", surfaced.Message);
    }

    [TestMethod]
    public async Task AsyncCommand_WithoutOnError_StillDoesNotTearDown()
    {
        var command = new RelayCommand(async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException("silent-but-contained");
        });

        command.Execute(null);
        await Task.Delay(100);
    }

    [TestMethod]
    public void SyncCommand_Behaviour_IsUnchanged()
    {
        var executed = false;
        var command = new RelayCommand(_ => executed = true);
        command.Execute(null);
        Assert.IsTrue(executed);
    }

    [TestMethod]
    public void AsyncCommand_CanExecute_PredicateStillApplies()
    {
        var command = new RelayCommand(async _ => await Task.Yield(), null, _ => false);
        Assert.IsFalse(command.CanExecute(null));
    }
}
