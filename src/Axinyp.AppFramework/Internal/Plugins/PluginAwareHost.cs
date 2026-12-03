using System.Runtime.ExceptionServices;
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

    // 清理执行期间置位：DI 释放回调若重入本包装器的 Dispose/DisposeAsync，
    // 必须立即返回而不能等待「自己」的完成信号，否则停止流程自锁。
    private readonly AsyncLocal<bool> _cleanupReentry = new();

    public PluginAwareHost(IHost host, StartupPluginState pluginState, Func<IServiceScope>? createPluginScope = null)
    {
        _host = host;
        _pluginState = pluginState;
        _logger = CreateRuntimeLogger(host);
        createPluginScope ??= () => host.Services.CreateAsyncScope();

        // 发现阶段无日志实例；句柄创建完成后的 Loaded 事件统一在宿主构建完成后补记。
        foreach (var handle in pluginState.AllHandles)
        {
            handle.AttachLogger(_logger);
            PluginRuntimeLog.Loaded(_logger, handle.Descriptor);
        }

        // 被接受插件各持有一个独立 scope；重复 ID 副本未注册服务，不创建。
        // 部分创建失败时，已挂载 scope 必须在宿主仍存活时逆序释放，不能落入
        // 外层「先释放根 DI」的装配失败路径。
        try
        {
            foreach (var handle in pluginState.AcceptedHandles)
                handle.AttachPluginScope(createPluginScope());
        }
        catch (Exception exception)
        {
            var scopeFailures = new List<Exception>(2);
            ReleasePluginScopes(scopeFailures);
            if (scopeFailures.Count == 0) throw;
            throw new AggregateException("插件 scope 创建失败后的清理未完成。", [exception, .. scopeFailures]);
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
    {
        var current = _host ?? throw new ObjectDisposedException(nameof(PluginAwareHost));
        return StopCoreAsync(current, cancellationToken);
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
        var current = Interlocked.Exchange(ref _host, null);
        _cleanupReentry.Value = true;
        try
        {
            // 插件 scope 依赖宿主容器，先于根 DI 释放；失败不得阻断后续清理。
            ReleasePluginScopes(failures);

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
        var current = Interlocked.Exchange(ref _host, null);
        _cleanupReentry.Value = true;
        try
        {
            await ReleasePluginScopesAsync(failures).ConfigureAwait(false);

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

    private void ReleasePluginScopes(List<Exception> failures)
    {
        foreach (var handle in _pluginState.AcceptedHandles.Reverse())
        {
            var failure = handle.ReleasePluginScope();
            if (failure is null) continue;

            PluginRuntimeLog.ScopeDisposeFailed(_logger, handle.Descriptor, failure.GetType().FullName);
            failures.Add(failure);
        }
    }

    private async ValueTask ReleasePluginScopesAsync(List<Exception> failures)
    {
        foreach (var handle in _pluginState.AcceptedHandles.Reverse())
        {
            var failure = await handle.ReleasePluginScopeAsync().ConfigureAwait(false);
            if (failure is null) continue;

            PluginRuntimeLog.ScopeDisposeFailed(_logger, handle.Descriptor, failure.GetType().FullName);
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
            MarkStartFailure(current, exception);
            throw;
        }

        foreach (var handle in _pluginState.AcceptedHandles)
        {
            handle.Lifecycle.MarkActive();
            PluginRuntimeLog.Activated(_logger, handle.Descriptor);
        }
    }

    private void MarkStartFailure(IHost current, Exception exception)
    {
        FrameworkStartupResult? result = null;
        try { result = current.Services.GetService<FrameworkStartupResult>(); }
        catch { /* 归因失败不得覆盖原始启动异常 */ }

        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        foreach (var handle in _pluginState.AcceptedHandles)
        {
            if (result is { Failed: true } failed)
            {
                var stage = failed.Stage ?? "Unknown";
                handle.Lifecycle.MarkFrameworkStartupFailed(stage, failed.ExceptionType ?? exception.GetType().Name);
                PluginRuntimeLog.Faulted(_logger, handle.Descriptor, stage, failed.ExceptionType ?? exception.GetType().Name);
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
