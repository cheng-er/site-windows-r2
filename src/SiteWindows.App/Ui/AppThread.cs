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

    /// <summary>R1：在应用线程上直接执行；否则 BeginInvoke，不等待。</summary>
    public static void Post(Action action)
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
