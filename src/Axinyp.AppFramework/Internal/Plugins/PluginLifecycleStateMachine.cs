namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>插件句柄的生命周期阶段；与 docs/plugin-lifecycle-state-machine.md 第 3 节一致。</summary>
internal enum PluginLifecyclePhase
{
    Loaded,
    Active,
    StopRequested,
    Stopped,
    Disposed,
    Unloaded,
    Faulted
}

internal enum PluginStartupStatus
{
    Pending,
    Succeeded,
    Failed
}

internal enum PluginStopOutcome
{
    NotStopped,
    Completed,
    Failed
}

internal enum PluginCleanupOutcome
{
    NotDisposed,
    Success,
    Failed
}

internal sealed record PluginStartupResult(PluginStartupStatus Status, string? Stage = null, string? ExceptionType = null);

internal sealed record PluginLifecycleDiagnostic(string PluginId, string Code, PluginLifecyclePhase From, PluginLifecyclePhase To);

/// <summary>单插件句柄的状态机：只做迁移断言与结果记录，不持有锁、不执行宿主操作。</summary>
/// <remarks>
/// 生命周期入口（Active/StopRequested/Stopped）的非法迁移视为编程错误并抛出；
/// 清理路径（Disposed/Unloaded）的非法迁移只记录诊断并返回 false，不打断卸载。
/// </remarks>
internal sealed class PluginLifecycleStateMachine
{
    private const string InvalidTransitionCode = "plugin.runtime.invalid-transition";
    private const string HostStartFailureCode = "plugin.runtime.host-start-failed";

    private static readonly PluginLifecyclePhase[] LoadedOnly = [PluginLifecyclePhase.Loaded];
    private static readonly PluginLifecyclePhase[] ActiveOnly = [PluginLifecyclePhase.Active];
    private static readonly PluginLifecyclePhase[] StopRequestedOnly = [PluginLifecyclePhase.StopRequested];
    private static readonly PluginLifecyclePhase[] DisposableSources =
    [
        PluginLifecyclePhase.Loaded,
        PluginLifecyclePhase.Active,
        PluginLifecyclePhase.StopRequested,
        PluginLifecyclePhase.Stopped,
        PluginLifecyclePhase.Faulted
    ];
    private static readonly PluginLifecyclePhase[] DisposedOnly = [PluginLifecyclePhase.Disposed];
    private static readonly PluginLifecyclePhase[] HostStartFailureSources = [PluginLifecyclePhase.Loaded, PluginLifecyclePhase.Active];

    private readonly string _pluginId;
    private readonly Action<PluginLifecycleDiagnostic>? _diagnostics;
    private int _phase = (int)PluginLifecyclePhase.Loaded;
    private PluginStartupResult _startupResult = new(PluginStartupStatus.Pending);
    private string? _hostStartFailure;
    private int _stopOutcome;
    private int _cleanupOutcome;

    public PluginLifecycleStateMachine(string pluginId, Action<PluginLifecycleDiagnostic>? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        _pluginId = pluginId;
        _diagnostics = diagnostics;
    }

    public string PluginId => _pluginId;

    public PluginLifecyclePhase Phase => (PluginLifecyclePhase)Volatile.Read(ref _phase);

    public PluginStartupResult StartupResult => Volatile.Read(ref _startupResult);

    /// <summary>宿主级启动失败（无法归因到框架启动阶段）时的异常类型；成功启动为 null。</summary>
    public string? HostStartFailure => Volatile.Read(ref _hostStartFailure);

    public PluginStopOutcome StopOutcome => (PluginStopOutcome)Volatile.Read(ref _stopOutcome);

    public PluginCleanupOutcome CleanupOutcome => (PluginCleanupOutcome)Volatile.Read(ref _cleanupOutcome);

    /// <summary>框架启动阶段（Initialize/StartupTask/Start）失败并已回滚。</summary>
    public void MarkFrameworkStartupFailed(string stage, string exceptionType)
    {
        TransitionOrThrow(LoadedOnly, PluginLifecyclePhase.Faulted);
        Volatile.Write(ref _startupResult, new PluginStartupResult(PluginStartupStatus.Failed, stage, exceptionType));
    }

    public void MarkActive()
    {
        TransitionOrThrow(LoadedOnly, PluginLifecyclePhase.Active);
        Volatile.Write(ref _startupResult, new PluginStartupResult(PluginStartupStatus.Succeeded));
    }

    /// <summary>宿主级启动失败：不改变生命周期阶段，也不得据此声称框架模块失败或已回滚。</summary>
    public void MarkHostStartupFailed(string exceptionType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exceptionType);
        var current = Phase;
        if (Array.IndexOf(HostStartFailureSources, current) < 0)
            Fail(current, current, InvalidTransitionCode);

        Interlocked.CompareExchange(ref _hostStartFailure, exceptionType, null);
        _diagnostics?.Invoke(new PluginLifecycleDiagnostic(_pluginId, HostStartFailureCode, current, current));
    }

    public void MarkStopRequested() => TransitionOrThrow(ActiveOnly, PluginLifecyclePhase.StopRequested);

    public void MarkStopped(PluginStopOutcome outcome)
    {
        if (outcome == PluginStopOutcome.NotStopped)
            throw new ArgumentOutOfRangeException(nameof(outcome), "Stopped 必须携带 Completed 或 Failed 结果。");

        TransitionOrThrow(StopRequestedOnly, PluginLifecyclePhase.Stopped);
        Volatile.Write(ref _stopOutcome, (int)outcome);
    }

    /// <summary>清理路径：返回本次调用是否为唯一一次迁移；重复或非法来源只记录诊断。</summary>
    public bool TryMarkDisposed(PluginCleanupOutcome outcome)
    {
        if (outcome == PluginCleanupOutcome.NotDisposed)
            throw new ArgumentOutOfRangeException(nameof(outcome), "Disposed 必须携带 Success 或 Failed 结果。");

        if (!TryTransition(DisposableSources, PluginLifecyclePhase.Disposed))
        {
            Fail(Phase, PluginLifecyclePhase.Disposed, InvalidTransitionCode);
            return false;
        }

        Volatile.Write(ref _cleanupOutcome, (int)outcome);
        return true;
    }

    /// <summary>清理路径：只有 Disposed 可迁移到 Unloaded，每句柄只成功一次。</summary>
    public bool TryMarkUnloaded()
    {
        if (!TryTransition(DisposedOnly, PluginLifecyclePhase.Unloaded))
        {
            Fail(Phase, PluginLifecyclePhase.Unloaded, InvalidTransitionCode);
            return false;
        }

        return true;
    }

    private void TransitionOrThrow(PluginLifecyclePhase[] sources, PluginLifecyclePhase next)
    {
        var current = Phase;
        if (TryTransition(sources, next)) return;

        Fail(current, next, InvalidTransitionCode);
        throw new InvalidOperationException($"插件 {_pluginId} 无法从 {Phase} 迁移到 {next}。");
    }

    private bool TryTransition(PluginLifecyclePhase[] sources, PluginLifecyclePhase next)
    {
        while (true)
        {
            var current = Phase;
            if (Array.IndexOf(sources, current) < 0) return false;
            if (Interlocked.CompareExchange(ref _phase, (int)next, (int)current) == (int)current) return true;
        }
    }

    private void Fail(PluginLifecyclePhase from, PluginLifecyclePhase to, string code)
        => _diagnostics?.Invoke(new PluginLifecycleDiagnostic(_pluginId, code, from, to));
}
