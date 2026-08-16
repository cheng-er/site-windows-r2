using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SiteWindows.App.Services;

/// <summary>W3-F：命名 Mutex 保证单实例，命名管道逐条投递激活动作。</summary>
public sealed class SingleInstanceService : IDisposable
{
    internal static string MutexName
    {
        get
        {
            var suffix = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
            return string.IsNullOrEmpty(suffix)
                ? @"Local\SiteWindows.App.SingleInstance"
                : @"Local\SiteWindows.App.SingleInstance." + suffix;
        }
    }

    internal static string ActivationPipeName
    {
        get
        {
            var baseName = $"SiteWindows.App.ActivationPipe.{Process.GetCurrentProcess().SessionId}";
            var suffix = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
            return string.IsNullOrEmpty(suffix) ? baseName : baseName + "." + suffix;
        }
    }

    private const int ActivationPayloadCapacity = 4096;
    private const string ActivationMessageName = "SiteWindows.App.ActivateWindow";
    private static readonly nint BroadcastWindow = new(0xffff);

    private readonly object _activationGate = new();
    private readonly Queue<string> _pendingActivations = new();
    private Mutex? _mutex;
    private CancellationTokenSource? _pipeCancellation;
    private Task? _pipeListener;
    private Action<string>? _activationRequested;
    private bool _ownsMutex;

    public event Action<string>? ActivationRequested
    {
        add
        {
            string[] pending;
            lock (_activationGate)
            {
                _activationRequested += value;
                pending = _pendingActivations.ToArray();
                _pendingActivations.Clear();
            }
            foreach (var payload in pending) value?.Invoke(payload);
        }
        remove
        {
            lock (_activationGate) _activationRequested -= value;
        }
    }

    public static int ActivationMessage { get; } = checked((int)RegisterWindowMessage(ActivationMessageName));

    public bool TryAcquire()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (createdNew)
        {
            _pipeCancellation = new CancellationTokenSource();
            // 直接调用（不经 Task.Run），确保首个 await 前已创建管道，缩短重复启动竞态窗。
            _pipeListener = ListenForActivationsAsync(_pipeCancellation.Token);
        }
        else
        {
            _mutex.Dispose();
            _mutex = null;
        }
        return createdNew;
    }

    public static bool SignalPrimaryInstance(string payload = "show")
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        if (bytes.Length > ActivationPayloadCapacity)
            throw new ArgumentException("激活参数过长。", nameof(payload));

        // 每个二级进程持有独立管道连接，服务端逐连接读取；并发 Toast 不会覆盖同一槽位。
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    ActivationPipeName,
                    PipeDirection.Out,
                    PipeOptions.CurrentUserOnly);
                client.Connect(100);
                client.Write(BitConverter.GetBytes(bytes.Length));
                client.Write(bytes);
                client.Flush();
                return true;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                if (attempt < 19) Thread.Sleep(50);
            }
        }

        // 仅普通“显示主窗”可用窗口消息降级；携带业务动作时返回 false，调用方不会伪装已送达。
        if (payload == "show" && ActivationMessage != 0)
            PostMessage(BroadcastWindow, unchecked((uint)ActivationMessage), nint.Zero, nint.Zero);
        return false;
    }

    private async Task ListenForActivationsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    ActivationPipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                var lengthBytes = new byte[sizeof(int)];
                await server.ReadExactlyAsync(lengthBytes, cancellationToken).ConfigureAwait(false);
                var length = BitConverter.ToInt32(lengthBytes);
                if (length is <= 0 or > ActivationPayloadCapacity) continue;

                var payloadBytes = new byte[length];
                await server.ReadExactlyAsync(payloadBytes, cancellationToken).ConfigureAwait(false);
                DispatchActivation(Encoding.UTF8.GetString(payloadBytes));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (EndOfStreamException)
            {
                // 二级进程未写完即退出；丢弃这条不完整消息，继续接受下一条。
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void DispatchActivation(string payload)
    {
        Action<string>? handler;
        lock (_activationGate)
        {
            handler = _activationRequested;
            if (handler is null)
            {
                _pendingActivations.Enqueue(payload);
                return;
            }
        }
        handler(payload);
    }

    public void Dispose()
    {
        _pipeCancellation?.Cancel();
        try { _pipeListener?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _pipeListener = null;
        _pipeCancellation?.Dispose();
        _pipeCancellation = null;

        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        _ownsMutex = false;
        _mutex?.Dispose();
        _mutex = null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);
}
