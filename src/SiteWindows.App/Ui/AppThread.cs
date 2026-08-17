using System.Collections;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace SiteWindows.App.Ui;

/// <summary>v4.0 R1/R2：所有进 VM 的动作投递到应用线程；渲染期对 VM 集合的枚举取应用线程上的拷贝。桌面 WebView 上二者恒等。</summary>
public static class AppThread
{
    private static Dispatcher? _dispatcher;
    private static readonly ConditionalWeakTable<IEnumerable, object> _lastSnapshot = new();

    public static Dispatcher Dispatcher
    {
        get => _dispatcher ??= System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        set => _dispatcher = value;
    }

    /// <summary>
    /// R1：一律 BeginInvoke，**绝不在调用方的栈上就地执行**。
    /// <para>
    /// 为什么连"已在应用线程"也要投递：桌面 WebView 里的点击是在 WebView2 的
    /// <c>OnWebMessageReceived</c> 回调内、Blazor 渲染器的 <c>DispatchEventAsync</c> 之中派发的。
    /// 若在那条栈上就地执行命令，而命令又调用 <see cref="BlazorDialogHost.ShowModal"/> 开嵌套
    /// 消息循环（<c>PushFrame</c>），渲染器就再也回不到"批次结束"，弹窗永远画不出来 →
    /// 没人能点它的按钮 → <c>Complete()</c> 永不发生 → 整个程序锁死（消息泵还活着，故非死锁，
    /// 而是在等一个不会来的点击）。2026-08-17 v3.3 生产实测：卷宗抽屉「编辑」必现。
    /// 浏览器电路走的是跨线程分支，天然 BeginInvoke，所以探针全绿而桌面照死——两条分支必须一致。
    /// </para>
    /// </summary>
    public static void Post(Action action) => Dispatcher.BeginInvoke(action);

    /// <summary>
    /// 收尾动作专用：在应用线程上就地执行，跨线程则投递（**从不阻塞等待**）。
    /// 只给取消订阅一类"必须尽快生效且绝不会打开模态"的动作用；任何可能触发命令、
    /// 对话框或长任务的动作一律用 <see cref="Post"/>。
    /// </summary>
    public static void RunOrPost(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    /// <summary>R2：应用线程上的 ToList 拷贝；跨线程用 Invoke（2s 超时→回退上次拷贝或空），渲染期永不抛。</summary>
    public static IReadOnlyList<T> Snapshot<T>(IEnumerable<T>? source)
    {
        if (source is null) return Array.Empty<T>();
        if (Dispatcher.CheckAccess()) return Remember(source, source.ToList());
        try
        {
            var copy = Dispatcher.Invoke(() => source.ToList(), DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
            return Remember(source, copy);
        }
        catch (Exception)
        {
            // R2 合同：渲染期永不抛。任何失败（超时/回调异常/Dispatcher 已关闭）都回退上次快照。
            return _lastSnapshot.TryGetValue(source, out var last) && last is IReadOnlyList<T> typed ? typed : Array.Empty<T>();
        }
    }

    private static IReadOnlyList<T> Remember<T>(IEnumerable<T> source, List<T> copy)
    {
        _lastSnapshot.AddOrUpdate(source, copy);
        return copy;
    }
}
