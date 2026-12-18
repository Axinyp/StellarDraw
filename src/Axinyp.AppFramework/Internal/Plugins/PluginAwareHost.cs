using System.Runtime.ExceptionServices;
using Axinyp.AppFramework.Abstractions.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>包装 Generic Host：观察启停并保证「先释放 DI、后卸载插件 ALC」且清理只执行一次。</summary>
internal sealed class PluginAwareHost : IHost, IAsyncDisposable
{
    private const int CleanupNotStarted = 0;
    private const int CleanupRunning = 1;
    private const int CleanupCompleted = 2;

    private readonly StartupPluginState _pluginState;
    private readonly ILogger _logger;
    private IHost? _host;
    private int _cleanupState;
    private TaskCompletionSource<Exception?>? _cleanupCompletion;

    // 停止与清理对 _host 的交接共用同一把锁：保证 Dispose 要么看到已创建的停止任务，
    // 要么在停止任务创建前就把宿主摘走，不会出现「清理已开始、停止才刚启动」的交错。
    private readonly object _lifecycleSync = new();
    private Task<Exception?>? _stopCompletion;

    // 清理执行期间置位：DI 释放回调若重入本包装器的 Dispose/DisposeAsync，
    // 必须立即返回而不能等待「自己」的完成信号，否则停止流程自锁。
    private readonly AsyncLocal<bool> _cleanupReentry = new();

    // 停止任务执行期间置位：宿主内的托管服务若在 StopAsync 中重入本包装器，
    // 必须立即返回而不能等待「自己」，否则停止流程自锁。
    private readonly AsyncLocal<bool> _stopReentry = new();

    public PluginAwareHost(IHost host, StartupPluginState pluginState)
    {
        _host = host;
        _pluginState = pluginState;
        _logger = CreateRuntimeLogger(host);

        // 插件服务容器已在宿主 Build 完成后由 StartupPluginState 挂载到各句柄；
        // 这里只补记 Loaded 事件（发现阶段没有日志实例）；装配阶段已失败的可选插件不再记 Loaded。
        foreach (var handle in pluginState.AllHandles)
        {
            handle.AttachLogger(_logger);
            if (handle.Lifecycle.Phase == PluginLifecyclePhase.Faulted) continue;
            PluginRuntimeLog.Loaded(_logger, handle.Descriptor);
        }
    }

    private static ILogger CreateRuntimeLogger(IHost host)
    {
        try
        {
            return host.Services.GetService<ILoggerFactory>()?
                .CreateLogger("Axinyp.AppFramework.PluginRuntime") ?? NullLogger.Instance;
        }
        catch
        {
            // logger 解析或创建失败不得改变宿主构建结果。
            return NullLogger.Instance;
        }
    }

    public IServiceProvider Services
        => (_host ?? throw new ObjectDisposedException(nameof(PluginAwareHost))).Services;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        var current = _host ?? throw new ObjectDisposedException(nameof(PluginAwareHost));
        return StartCoreAsync(current, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => AwaitStopAsync(GetOrStartStop(), cancellationToken);

    /// <summary>
    /// 首次调用创建唯一停止任务，后到调用复用同一任务并重放结论。
    /// 停止操作本身以无取消令牌执行，调用方取消只结束自己的等待，避免半停机。
    /// </summary>
    private Task<Exception?> GetOrStartStop()
    {
        if (_stopReentry.Value)
            return Task.FromResult<Exception?>(null);

        lock (_lifecycleSync)
        {
            var current = _host ?? throw new ObjectDisposedException(nameof(PluginAwareHost));
            return _stopCompletion ??= RunStopAsync(current, _pluginState.RuntimeAccess.Close());
        }
    }

    private Task<Exception?> RunStopAsync(IHost current, PluginLifecycleService? runtime) => Task.Run(async () =>
    {
        _stopReentry.Value = true;
        try
        {
            // 运行期插件可能依赖启动期插件；即使前者停止失败，也必须继续停止宿主。
            var failures = new List<Exception>();
            if (runtime is not null) await runtime.DrainAsync(failures).ConfigureAwait(false);
            try { await StopCoreAsync(current, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            return CombineFailures(failures);
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            _stopReentry.Value = false;
        }
    });

    private static async Task AwaitStopAsync(Task<Exception?> completion, CancellationToken cancellationToken)
    {
        var failure = cancellationToken.CanBeCanceled
            ? await completion.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await completion.ConfigureAwait(false);
        RethrowIfFailed(failure);
    }

    public void Dispose()
    {
        if (!TryBeginCleanup())
        {
            if (!_cleanupReentry.Value) RethrowIfFailed(WaitForCompletion());
            return;
        }

        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _cleanupCompletion, completion);

        var failures = new List<Exception>(4);
        var (current, pendingStop, runtime) = DetachHostForCleanup();
        _cleanupReentry.Value = true;
        try
        {
            WaitForInFlightStop(pendingStop);
            if (runtime is not null) runtime.DrainAsync(failures).GetAwaiter().GetResult();
            DetachLifetimeAwareComponents(current);
            ReleaseModuleCatalog(current);
            // 插件服务容器由各句柄独占，必须先于根 DI 释放；失败不得阻断后续清理。
            ReleasePluginServices(failures);

            try { current?.Dispose(); }
            catch (Exception exception) { failures.Add(exception); }

            try { _pluginState.Dispose(OutcomeFor(failures)); }
            catch (Exception exception) { failures.Add(exception); }
        }
        finally
        {
            _cleanupReentry.Value = false;
        }

        FinishCleanup(completion, failures);
    }

    /// <summary>
    /// Generic Host 自身实现 IAsyncDisposable；若这里不转发，`await using` 与
    /// HostingAbstractionsHostExtensions 的异步释放路径都会退化为 sync-over-async 的
    /// <see cref="IDisposable.Dispose"/>，在 WPF UI 线程上有死锁风险。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!TryBeginCleanup())
        {
            if (!_cleanupReentry.Value) RethrowIfFailed(await WaitForCompletionAsync().ConfigureAwait(false));
            return;
        }

        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _cleanupCompletion, completion);

        var failures = new List<Exception>(4);
        var (current, pendingStop, runtime) = DetachHostForCleanup();
        _cleanupReentry.Value = true;
        try
        {
            await WaitForInFlightStopAsync(pendingStop).ConfigureAwait(false);
            if (runtime is not null) await runtime.DrainAsync(failures).ConfigureAwait(false);
            DetachLifetimeAwareComponents(current);
            ReleaseModuleCatalog(current);
            await ReleasePluginServicesAsync(failures).ConfigureAwait(false);

            try
            {
                if (current is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else
                    current?.Dispose();
            }
            catch (Exception exception) { failures.Add(exception); }

            try { _pluginState.Dispose(OutcomeFor(failures)); }
            catch (Exception exception) { failures.Add(exception); }
        }
        finally
        {
            _cleanupReentry.Value = false;
        }

        FinishCleanup(completion, failures);
    }

    /// <summary>
    /// 在释放插件服务容器之前退订生命周期感知组件，避免 lifetime 保留插件对象的强引用。
    /// 清理不依赖退订结果：解析或退订失败都不得改变清理结论。
    /// 直接取订阅注册表单例而不是枚举 <see cref="IHostedService"/>：
    /// 枚举会触发宿主与用户注册的服务工厂，对从未启动的宿主产生不必要副作用。
    /// </summary>
    private static void DetachLifetimeAwareComponents(IHost? host)
    {
        if (host is null) return;

        try
        {
            host.Services.GetService<LifetimeSubscriptionRegistry>()?.DetachAll();
        }
        catch
        {
            // 退订属 best-effort；容器与 ALC 清理必须继续。
        }
    }

    /// <summary>
    /// 切断模块目录对插件模块的引用。宿主构建成功但从未启动时，`FrameworkHostedLifecycleService`
    /// 从未被创建（Generic Host 在 `StartAsync` 才实例化托管服务），目录清理不能只寄托于它的 `Dispose`；
    /// 调用方保留 builder 时，目录仍会经服务描述符持有插件模块，阻止 ALC 回收。
    /// 直接解析单例实例，不枚举 <see cref="IHostedService"/>。
    /// </summary>
    private static void ReleaseModuleCatalog(IHost? host)
    {
        if (host is null) return;

        try
        {
            (host.Services.GetService<IModuleCatalog>() as ModuleCatalog)?.ReleaseModules();
        }
        catch
        {
            // 引用切断属 best-effort；容器与 ALC 清理必须继续。
        }
    }

    private void ReleasePluginServices(List<Exception> failures)
    {
        foreach (var handle in _pluginState.AcceptedHandles.Reverse())
        {
            var failure = handle.ReleasePluginServices();
            if (failure is null) continue;

            PluginRuntimeLog.ServicesDisposeFailed(_logger, handle.Descriptor, failure.GetType().FullName);
            failures.Add(failure);
        }
    }

    private async ValueTask ReleasePluginServicesAsync(List<Exception> failures)
    {
        foreach (var handle in _pluginState.AcceptedHandles.Reverse())
        {
            var failure = await handle.ReleasePluginServicesAsync().ConfigureAwait(false);
            if (failure is null) continue;

            PluginRuntimeLog.ServicesDisposeFailed(_logger, handle.Descriptor, failure.GetType().FullName);
            failures.Add(failure);
        }
    }

    private async Task StartCoreAsync(IHost current, CancellationToken cancellationToken)
    {
        try
        {
            await current.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            foreach (var handle in _pluginState.AcceptedHandles)
                if (handle.PluginServices is PluginServiceContainer container)
                    await container.DeactivateAsync().ConfigureAwait(false);
            MarkStartFailure(current, exception);
            throw;
        }

        foreach (var handle in _pluginState.AcceptedHandles)
        {
            handle.Lifecycle.MarkActive();
            (handle.PluginServices as PluginServiceContainer)?.Activate();
            PluginRuntimeLog.Activated(_logger, handle.Descriptor);
        }

        lock (_lifecycleSync)
        {
            if (_host is not null && _stopCompletion is null)
                _pluginState.RuntimeAccess.Open();
        }
    }

    private void MarkStartFailure(IHost current, Exception exception)
    {
        // Generic Host 的 StartAsync 在托管服务启动失败时只记录并重抛，不会进入 StopAsync/StoppedAsync；
        // 框架协调器可能已完成挂接，必须在这里退订，否则 lifetime 会继续持有插件对象。
        DetachLifetimeAwareComponents(current);

        FrameworkStartupResult? result = null;
        try { result = current.Services.GetService<FrameworkStartupResult>(); }
        catch { /* 归因失败不得覆盖原始启动异常 */ }

        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        foreach (var handle in _pluginState.AcceptedHandles)
        {
            if (result?.Snapshot is { ExceptionType: { } failureType } failed)
            {
                handle.Lifecycle.MarkFrameworkStartupFailed(failed.Stage, failureType);
                PluginRuntimeLog.Faulted(_logger, handle.Descriptor, failed.Stage, failureType);
            }
            else
            {
                handle.Lifecycle.MarkHostStartupFailed(exceptionType);
                PluginRuntimeLog.HostStartFailed(_logger, handle.Descriptor, exceptionType);
            }
        }
    }

    private async Task StopCoreAsync(IHost current, CancellationToken cancellationToken)
    {
        foreach (var handle in _pluginState.AcceptedHandles)
        {
            if (handle.Lifecycle.Phase != PluginLifecyclePhase.Active) continue;
            handle.Lifecycle.MarkStopRequested();
            PluginRuntimeLog.StopRequested(_logger, handle.Descriptor);
        }

        try
        {
            await current.StopAsync(cancellationToken).ConfigureAwait(false);
            MarkStopped(PluginStopOutcome.Completed);
        }
        catch
        {
            MarkStopped(PluginStopOutcome.Failed);
            throw;
        }
    }

    private void MarkStopped(PluginStopOutcome outcome)
    {
        foreach (var handle in _pluginState.AcceptedHandles)
        {
            if (handle.Lifecycle.Phase != PluginLifecyclePhase.StopRequested) continue;
            handle.Lifecycle.MarkStopped(outcome);
            PluginRuntimeLog.Stopped(_logger, handle.Descriptor, outcome);
        }
    }

    private (IHost? Host, Task<Exception?>? PendingStop, PluginLifecycleService? Runtime) DetachHostForCleanup()
    {
        lock (_lifecycleSync)
        {
            var host = _host;
            _host = null;
            // 已有停止任务时，运行期服务已经移交给该任务，不会重复清理。
            return (host, _stopCompletion, _pluginState.RuntimeAccess.Close());
        }
    }

    // 停止失败由 StopAsync 调用方观察；清理不因停止失败改变自身结论，也不重复上抛。
    // 在停止任务内部重入（如托管服务的 StopAsync 调用本包装器 Dispose）时不能等待自己。
    private void WaitForInFlightStop(Task<Exception?>? pendingStop)
    {
        if (pendingStop is null || pendingStop.IsCompleted || _stopReentry.Value) return;
        pendingStop.GetAwaiter().GetResult();
    }

    private async Task WaitForInFlightStopAsync(Task<Exception?>? pendingStop)
    {
        if (pendingStop is null || pendingStop.IsCompleted || _stopReentry.Value) return;
        await pendingStop.ConfigureAwait(false);
    }

    private bool TryBeginCleanup()
        => Interlocked.CompareExchange(ref _cleanupState, CleanupRunning, CleanupNotStarted) == CleanupNotStarted;

    private void FinishCleanup(TaskCompletionSource<Exception?> completion, List<Exception> failures)
    {
        var failure = CombineFailures(failures);
        Volatile.Write(ref _cleanupState, CleanupCompleted);
        completion.TrySetResult(failure);
        RethrowIfFailed(failure);
    }

    private Task<Exception?> WaitForCompletionAsync()
    {
        while (true)
        {
            var completion = Volatile.Read(ref _cleanupCompletion);
            if (completion is not null) return completion.Task;
            Thread.Yield();
        }
    }

    private Exception? WaitForCompletion() => WaitForCompletionAsync().GetAwaiter().GetResult();

    private static PluginCleanupOutcome OutcomeFor(List<Exception> failures)
        => failures.Count == 0 ? PluginCleanupOutcome.Success : PluginCleanupOutcome.Failed;

    private static Exception? CombineFailures(List<Exception> failures) => failures.Count switch
    {
        0 => null,
        1 => failures[0],
        _ => new AggregateException("插件宿主清理失败。", failures)
    };

    private static void RethrowIfFailed(Exception? failure)
    {
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
