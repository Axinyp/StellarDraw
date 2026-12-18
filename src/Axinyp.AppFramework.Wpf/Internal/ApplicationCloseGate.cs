using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Lifecycle;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>
/// 只在 UI 线程决定是否从 Idle 进入停机。共享的是准入结论，不是停机结论：
/// null 表示未获准；非空任务交回原协调器，沿用其失败、超时和强制释放规则。
/// </summary>
internal sealed class ApplicationCloseGate(Dispatcher dispatcher, IApplicationCloseGuard[] guards, ILogger logger)
{
    private readonly AsyncLocal<bool> _inGuard = new();
    private Attempt? _pending;

    internal bool IsReentrant => _inGuard.Value;

    private sealed class Attempt
    {
        internal readonly TaskCompletionSource<Task?> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Cancellation = new();
        internal bool ShellRequested;
    }

    internal Task<Task?> RequestAsync(ApplicationCloseReason reason, Func<Task> commit)
    {
        if (guards.Length == 0)
            return Task.FromResult<Task?>(commit());
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return Task.FromResult<Task?>(null);

        dispatcher.VerifyAccess();
        var shellRequested = reason == ApplicationCloseReason.WindowClosing;
        if (_pending is { } current)
        {
            // 只有第一个关窗等待方负责重新投递 Close，避免多次关闭或弹窗。
            if (shellRequested && current.ShellRequested)
                return Task.FromResult<Task?>(null);
            current.ShellRequested |= shellRequested;
            return current.Decision.Task;
        }

        // 先发布再进入业务代码：同步模态对话框也可能泵消息并收到第二次请求。
        var attempt = new Attempt { ShellRequested = shellRequested };
        _pending = attempt;
        dispatcher.ShutdownStarted += OnDispatcherShutdown;
        _ = EvaluateAsync(attempt, reason, commit);
        return attempt.Decision.Task;
    }

    private async Task EvaluateAsync(Attempt attempt, ApplicationCloseReason reason, Func<Task> commit)
    {
        var token = attempt.Cancellation.Token;
        _inGuard.Value = true;
        try
        {
            foreach (var guard in guards)
            {
                if (!await guard.CanCloseAsync(reason, token) || token.IsCancellationRequested)
                    return;
            }

            // 在发布准入结果前同步进入 Stopping，不能让后续 UI 消息开启另一轮守卫。
            _inGuard.Value = false;
            attempt.Decision.TrySetResult(commit());
        }
        catch (OperationCanceledException) { /* 本轮取消，允许重新申请。 */ }
        catch (Exception error)
        {
            try { logger.LogError(WpfHostingEventIds.ApplicationCloseGuardFailed, error, "关闭守卫执行失败，本次关闭已取消。"); }
            catch (Exception) { /* 日志失败不应升级为强制退出。 */ }
        }
        finally
        {
            _inGuard.Value = false;
            dispatcher.ShutdownStarted -= OnDispatcherShutdown;
            _pending = null;
            attempt.Decision.TrySetResult(null);
            attempt.Cancellation.Dispose();
        }
    }

    private void OnDispatcherShutdown(object? sender, EventArgs args) => Abort();

    internal void Abort()
    {
        // 不等待守卫或其 UI 续体。即便守卫忽略令牌，迟到的同意也不能再进入 Stop。
        if (_pending is not { } attempt || !attempt.Decision.TrySetResult(null)) return;
        dispatcher.ShutdownStarted -= OnDispatcherShutdown;
        _ = CancelSafelyAsync(attempt.Cancellation);
    }

    private static async Task CancelSafelyAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* 第三方取消回调不得阻断不可取消的退出。 */ }
    }
}
