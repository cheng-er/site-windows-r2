namespace SiteWindows.App.Services;

/// <summary>
/// D7：同步配置门锁的有限等待边界。成功返回 true 时调用方确实持有 gate；
/// 失败（超时）返回 false 且绝不 Release，并恰好写一次安全诊断。
/// 产品调用固定 2 秒；测试注入 TimeSpan.Zero 或极短确定性 timeout。
/// </summary>
public sealed class SyncConfigurationGateWaiter
{
    private readonly SemaphoreSlim _gate;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _onDiagnostic;

    public SyncConfigurationGateWaiter(
        SemaphoreSlim gate,
        TimeSpan timeout,
        Action<string> onDiagnostic)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(onDiagnostic);
        _gate = gate;
        _timeout = timeout;
        _onDiagnostic = onDiagnostic;
    }

    public async Task<bool> TryAcquireAsync()
    {
        var acquired = await _gate.WaitAsync(_timeout);
        if (!acquired)
        {
            _onDiagnostic("同步配置门锁等待超时，本次配置变更已安全跳过。");
        }

        return acquired;
    }
}
