using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>
/// Shell 窗口的协调停机状态机：
/// Idle --首次关闭/可控退出--&gt; Stopping --成功--&gt; Completed（真正关闭）
///                                        --失败--&gt; Faulted（窗口保持打开；下一次关闭走有界强制释放）。
/// 释放期间保持 <see cref="ShutdownState.Disposing"/>：窗口关闭与可控退出共享同一个在途任务，
/// 重复关闭继续取消，直到释放完成或强制退出等待超时才允许窗口关闭。
/// </summary>
internal sealed class CoordinatedShutdown(
    ILogger logger,
    IHost host,
    Window shell,
    WpfApplicationLifecycleOptions options,
    IApplicationCloseGuard[]? guards = null,
    WpfExceptionMonitor? monitor = null)
{
    private readonly ApplicationCloseGate _closeGate = new(shell.Dispatcher, guards ?? [], logger);

    private enum ShutdownState
    {
        Idle,
        Stopping,
        Disposing,
        Completed,
        Faulted,
    }

    private static readonly TimeSpan ExitDisposeTimeout = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    // 清理回调重入（例如释放实现再次触发关窗或调用可控退出）必须立即返回，
    // 否则会等待「自己」的完成信号而自锁。
    private readonly AsyncLocal<bool> _shutdownReentry = new();
    private ShutdownState _state = ShutdownState.Idle;
    private Task? _gracefulTask;
    // 优雅停机的完成信号：期限超时（强制关窗）或 Exit 兜底发布超时结论时用它唤醒等待方。
    private TaskCompletionSource? _gracefulCompletion;
    // 实际停机工作（业务收尾、停止与释放）：与对外结论分离。
    // 超时发布只结束「对外结论」，实际工作仍在途时任何路径都不得接管释放——
    // 给调用方的结果任务已失败（IsCompleted）不代表停止已经结束。
    private Task? _gracefulWork;
    // 期限超时结论已发布：迟到的优雅停机完成不得改写状态或结论，Exit 兜底仍视在途任务为清理所有者。
    private bool _deadlineTimeoutPublished;
    private Task? _forcedDisposeTask;
    // 强制释放的完成信号：关窗期限先到时用它把超时结论发布给等待方。
    private TaskCompletionSource? _forcedDisposeCompletion;
    // 释放已成功完成；只有成功结束才置位，失败后允许强制路径重试。
    private bool _hostDisposed;
    // 最后一次宿主释放尝试：优雅、强制与 Exit 兜底共享同一任务，在途期间绝不并发释放；
    // 只有上一次尝试已明确结束（失败）时，强制路径才允许发起新的尝试。
    private Task? _disposeTask;
    // 释放尝试本身失败（默认 DI 会把作用域标记为已释放并中断遍历，再次释放可能只是空操作）：
    // 之后的强制重试只当尽力清理，不能把「重试返回」当作「清理补齐」。
    private Exception? _disposeFailure;
    // 优雅阶段的原始异常：只作诊断（日志与最终超时异常的 Data），
    // 不是停机结论——强制释放接管后，等待方一律以释放结果为准。
    private Exception? _gracefulFailure;
    // 停机结论：null 表示清理完成；关窗许可由 _closeAllowed 单独表示。
    // ShutdownAsync 在 Completed 状态重放该结论，不能把「已放行关窗」误报成「清理完成」。
    private Exception? _shutdownFailure;
    // 首次对外发布的停机终态一经提交不可覆盖：后到的重试/Exit 兜底不得把
    // 已告知等待方的释放失败改写为成功（或反向）。持有 _gate 时读写。
    private bool _conclusionCommitted;
    // 强制退出计时起点：Exit 兜底按剩余时限等待，不重复计算完整窗口。
    private long? _forceCloseStartedAt;
    // 最近一次强制释放尝试的起点与预算：释放超时后 Exit 兜底不得再追加一个完整窗口。
    private long? _forcedDisposeStartedAt;
    private TimeSpan _forcedDisposeTimeout = TimeSpan.Zero;
    // 用户在停机期间再次关窗：超过等待上限后放行关窗，但不再重复启动停机。
    private bool _forceCloseRequested;
    // 已放行关闭（时限已到或停机完成）：之后的 Closing 直接通过。
    // 与 _forceCloseRequested 分离，避免计时未到时的再次关闭被误放行。
    private bool _closeAllowed;
    // Application.Exit 已开始：Exit 回调同步阻塞 Dispatcher 线程，释放所有权在 Exit 内认领
    // （不依赖 UI 线程）。该信号只用于重入判定：经嵌套消息泵重入的关窗/停机请求
    // 不得再启动一次停机或另起强制计时。
    private readonly TaskCompletionSource _processExitObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Exit 兜底直接释放的对外结论：实际释放任务超时后仍可能在运行，
    // 经嵌套消息泵重入的等待方必须挂在结论上，而不是永远等原始任务。
    private TaskCompletionSource? _exitConclusion;

    public async void OnShellClosing(object? sender, CancelEventArgs e)
    {
        try
        {
            if (_processExitObserved.Task.IsCompleted)
            {
                // Application.Exit 已认领（或即将认领）释放：不再启动停机、强制计时或重复释放。
                // 关闭本身放行——Exit 路径上窗口正在拆除，保持打开只会拖住退出。
                return;
            }

            if (_closeAllowed)
                return;

            if (_forceCloseRequested)
            {
                // 强制退出计时已启动但尚未放行：窗口保持打开。
                e.Cancel = true;
                return;
            }

            switch (_state)
            {
                case ShutdownState.Completed:
                    return;

                case ShutdownState.Stopping:
                case ShutdownState.Disposing:
                {
                    if (_shutdownReentry.Value)
                    {
                        // 清理回调经 Dispatcher 调度回来的关窗请求保留执行上下文，可据此识别：
                        // 它不是用户要求的二次关闭，保持窗口且不得启动强制退出计时。
                        e.Cancel = true;
                        return;
                    }

                    // 状态与在途任务必须在同一临界区内读取：后台可能恰好在此刻完成释放、
                    // 把状态置为 Completed。分两次读取会取到尚未创建的强制释放任务，
                    // 随后「强制退出已请求」被置位却没有任何路径放行关窗，窗口再也关不掉。
                    Task? inFlight = null;
                    var completed = false;
                    var faulted = false;
                    lock (_gate)
                    {
                        switch (_state)
                        {
                            case ShutdownState.Completed:
                                completed = true;
                                break;
                            case ShutdownState.Stopping:
                                inFlight = _gracefulWork ?? _gracefulTask;
                                break;
                            case ShutdownState.Disposing:
                                inFlight = _forcedDisposeTask;
                                break;
                            default:
                                faulted = true;
                                break;
                        }

                        if (!completed && !faulted && inFlight is not null)
                            _forceCloseRequested = true;
                    }

                    if (completed)
                    {
                        // 释放已在后台完成：本次关闭直接放行，不启动强制退出计时。
                        return;
                    }

                    if (faulted || inFlight is null)
                    {
                        // 状态已转入失败（或任务尚未登记）：按失败路径有界释放后再关窗。
                        e.Cancel = true;
                        await TryDisposeAfterFaultAsync();
                        _ = shell.Dispatcher.BeginInvoke(CloseShellSafely);
                        return;
                    }

                    // 停机/释放已在途：保持窗口打开；用户再次关闭则进入有界强制退出。
                    e.Cancel = true;
                    _ = ForceCloseAfterDeadlineAsync(inFlight);
                    return;
                }

                case ShutdownState.Faulted:
                    // 上一次优雅停机已失败：不再重复可能半停的 StopAsync，
                    // 但同样必须异步释放：同步阻塞会让依赖 Dispatcher 的续体无法回流。
                    // 强制释放失败/超时不得阻止窗口关闭（已记录日志）。
                    e.Cancel = true;
                    await TryDisposeAfterFaultAsync();
                    _ = shell.Dispatcher.BeginInvoke(CloseShellSafely);
                    return;
            }

            if (e.Cancel) return;
            e.Cancel = true;
            var shutdown = await _closeGate.RequestAsync(ApplicationCloseReason.WindowClosing, StartGracefulShutdownAsync);
            if (shutdown is null) return;
            try
            {
                await shutdown;
            }
            catch
            {
                // 强制关窗的期限已发布时窗口即将由强制路径关闭：用户已经发出第二次关闭请求，
                // 不应再提示「请再次关闭」。其余失败仍需提示并保持窗口打开。
                if (!_deadlineTimeoutPublished && options.ShowFailureDialogs)
                    MessageBox.Show(options.ShutdownFailureMessage, options.FailureCaption,
                        MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // 若上面的 await 全部同步完成，此刻仍处于原 Closing 事件的派发栈内，
            // WPF 禁止在窗口关闭序列中再次调用 Close（VerifyNotClosing）。
            // 统一经 Dispatcher 调度重新关闭，保证脱离当前 Closing 派发。
            _ = shell.Dispatcher.BeginInvoke(CloseShellSafely);
        }
        catch (Exception exception)
        {
            _state = ShutdownState.Faulted;
            LogError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
                "协调停机失败；下一次关闭请求将强制退出。");
            if (options.ShowFailureDialogs)
                MessageBox.Show(options.ShutdownFailureMessage, options.FailureCaption,
                    MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 在途停机超过等待上限仍未返回时放行关窗：不重复调用 <see cref="IAsyncDisposable.DisposeAsync"/>，
    /// 在途任务在后台继续（或保持挂起），窗口与进程不再被其阻塞。
    /// 若在途任务在期限内先失败（例如 BeforeHostStopAsync 抛错），释放尚未发生：
    /// 用计时剩余额度尝试一次强制释放后再放行，避免「停机失败」直接变成「不清理就关窗」。
    /// </summary>
    private async Task ForceCloseAfterDeadlineAsync(Task inFlight)
    {
        _forceCloseStartedAt = Stopwatch.GetTimestamp();
        // 无论以何种方式结束都观察在途任务异常：窗口关闭后可能已无人 await 它。
        _ = inFlight.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        if (await Task.WhenAny(inFlight, Task.Delay(options.ForceExitTimeout)).ConfigureAwait(false) != inFlight)
        {
            // 在途任务仍持有实际清理（不得另起释放），但等待同一停机的调用方必须
            // 得到可观察的超时结论，否则它的 await 永远等不到完成，收尾代码走不到下一步。
            // 发布方自行判断状态：释放阶段的期限超时走另一条发布路径。
            // 先提交结论并投递关窗，最后才写诊断日志：日志提供程序阻塞（同步 IO）
            // 不得位于强退的关键路径上。
            PublishDeadlineTimeout();
            _closeAllowed = true;
            _ = shell.Dispatcher.BeginInvoke(CloseShellSafely);
            LogWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                "停机等待超过 {Timeout}，强制关闭窗口；不再等待在途释放。", options.ForceExitTimeout);
            return;
        }

        if (!IsHostDisposed())
        {
            // 实际工作已结束但清理未确认（业务收尾/停止失败，或释放失败）：
            // 「工作已完成」不代表释放成功，不能在此直接放行关窗。
            // 在关窗的剩余额度内等待接管后的释放结论；仍不完成则在放行关窗前发布超时。
            var remaining = options.ForceExitTimeout - Stopwatch.GetElapsedTime(_forceCloseStartedAt.Value);
            var forced = DisposeAfterFaultAsync(remaining);
            _ = forced.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            var wait = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            if (await Task.WhenAny(forced, Task.Delay(wait)).ConfigureAwait(false) != forced)
                PublishForcedDeadlineTimeout();
        }

        _closeAllowed = true;
        _ = shell.Dispatcher.BeginInvoke(CloseShellSafely);
    }

    /// <summary>
    /// 供调用方在自行发起退出（如菜单“退出”、程序化关闭）时使用：
    /// 与窗口关闭共享同一次停机，等待业务收尾、停止宿主并异步释放后才返回，
    /// 调用方随后再执行 <see cref="Application.Shutdown()"/>。
    /// 相比 <see cref="Application.Exit"/> 兜底，这条路径可以安全等待依赖 Dispatcher 的释放实现。
    /// 停机结论统一以释放结果为准：优雅阶段失败会转入强制释放，宿主成功释放即视为完成
    /// （优雅阶段的原始异常只进日志与最终超时异常的 Data，不再抛给等待方）；
    /// 释放失败或超时才以异常告知调用方（此时资源未确认释放）。
    /// 强制关窗的期限先到时，等待中的调用方收到 <see cref="TimeoutException"/>，收尾不会被永久阻塞；
    /// 无论先来后到，所有等待方观察到同一份结论。
    /// 在停机/释放回调内重入调用会抛出 <see cref="InvalidOperationException"/>，不得当作清理完成。
    /// </summary>
    internal async Task ShutdownAsync()
    {
        // 停机/释放回调内再次调用会等待「自己」的完成信号；重入不是清理成功，
        // 静默返回会让 `await ShutdownAsync(); Application.Shutdown();` 在宿主停止前退出。
        if (_shutdownReentry.Value || _closeGate.IsReentrant)
            throw new InvalidOperationException(
                "协调停机进行中：不能在关闭守卫、停机或释放回调内调用 ShutdownAsync 等待自身完成。");

        // 本方法可能由后台调用方经 Dispatcher 派发后在 UI 线程执行：等待共享完成信号时
        // 绝不能捕获 UI 上下文。Dispatcher 在停机期间结束时，回到 UI 的续体会被丢弃，
        // 共享任务明明已经完成，后台调用方却永远等不到结果。
        switch (_state)
        {
            case ShutdownState.Completed:
                // 已完成不等于已成功：强制释放超时/失败后再次调用必须得到同一结论。
                ThrowStickyFailure();
                return;

            case ShutdownState.Idle when _processExitObserved.Task.IsCompleted:
            {
                // Application.Exit 已认领清理所有权（认领发生在任何消息泵之前）：
                // Exit 阻塞 Dispatcher 期间经嵌套消息泵重入的退出续体不得再启动一次停机，
                // 否则 BeforeHostStopAsync/StopAsync 会在正被并发释放的宿主上重跑。
                // 只认领同一释放任务并重放其结论。
                Task attempt;
                Task? conclusion;
                lock (_gate)
                {
                    attempt = ClaimDisposeAttemptLocked(allowRetry: false);
                    conclusion = _exitConclusion?.Task;
                }

                if (conclusion is null)
                {
                    await ReplayTaskFailureAsync(attempt).ConfigureAwait(false);
                    return;
                }

                // 直接释放超时只提交结论，释放任务本身可能永远不结束：
                // 等待原始任务会永久挂起，等待方必须挂在 Exit 发布的结论上。
                await Task.WhenAny(attempt, conclusion).ConfigureAwait(false);
                if (attempt.IsCompleted)
                {
                    await ReplayTaskFailureAsync(attempt).ConfigureAwait(false);
                    return;
                }

                if (GetCommittedFailure() is { } committed)
                    ExceptionDispatchInfo.Capture(committed).Throw();
                return;
            }

            case ShutdownState.Disposing:
                // 与关窗路径共享同一个在途释放任务，不得提前返回；
                // 该任务在超时或失败时以异常结束，调用方必须知道清理未完成。
                await ReplayTaskFailureAsync(_forcedDisposeTask ?? Task.CompletedTask).ConfigureAwait(false);
                return;

            case ShutdownState.Faulted:
                // 优雅阶段失败：与关窗路径等待同一份强制释放结论；
                // 释放成功即视为停机完成（优雅阶段异常仅记录日志）。
                await ReplayTaskFailureAsync(
                    DisposeAfterFaultAsync(RemainingForceCloseBudget())).ConfigureAwait(false);
                return;

            case ShutdownState.Stopping:
            {
                Exception? taskFailure = null;
                try
                {
                    await _gracefulTask!.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    taskFailure = exception;
                }

                // 期限超时（强制关窗）或 Exit 兜底的超时已成为最终结论时，
                // 重放同一结论，而不是把在途任务抛出的原始停机异常交给先到的等待方。
                if (GetPublishedFailure() is { } published)
                    ExceptionDispatchInfo.Capture(published).Throw();

                if (taskFailure is null)
                    return;

                // 优雅阶段失败：原始异常只作诊断；既有与后续等待方统一等待
                // 强制释放的最终结论（关闭路径可能已接管同一任务）。
                await ReplayTaskFailureAsync(
                    DisposeAfterFaultAsync(RemainingForceCloseBudget())).ConfigureAwait(false);
                return;
            }

            default:
            {
                var shutdown = await _closeGate.RequestAsync(
                    ApplicationCloseReason.ShutdownRequested, StartGracefulShutdownAsync).ConfigureAwait(false);
                if (shutdown is null)
                    throw new OperationCanceledException("本轮关闭未获守卫批准，已取消停机请求。");

                Exception? taskFailure = null;
                try
                {
                    await shutdown.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    taskFailure = exception;
                }

                if (GetPublishedFailure() is { } published)
                    ExceptionDispatchInfo.Capture(published).Throw();

                if (taskFailure is null)
                    return;

                await ReplayTaskFailureAsync(
                    DisposeAfterFaultAsync(RemainingForceCloseBudget())).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// 等待在途任务并按最终结论返回：已发布的结论（期限/Exit 超时或释放失败）
    /// 优先于任务自身抛出的异常，保证先来后到的等待方观察到同一结果；
    /// 任务成功且没有任何已发布结论时正常返回。
    /// </summary>
    private async Task ReplayTaskFailureAsync(Task task)
    {
        Exception? taskFailure = null;
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            taskFailure = exception;
        }

        if (GetPublishedFailure() is { } published)
            ExceptionDispatchInfo.Capture(published).Throw();
        if (GetCommittedFailure() is { } committed)
            ExceptionDispatchInfo.Capture(committed).Throw();
        if (taskFailure is not null)
            ExceptionDispatchInfo.Capture(taskFailure).Throw();
    }

    /// <summary>重放已发布的最终停机结论（超时或释放失败）；清理完成时不抛。</summary>
    private void ThrowStickyFailure()
    {
        if (GetStickyFailure() is { } failure)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>在锁内读取最终结论：释放失败与超时发布共用同一临界区，读取方不得看到半发布状态。</summary>
    private Exception? GetStickyFailure()
    {
        lock (_gate)
            return _shutdownFailure;
    }

    /// <summary>
    /// 期限/Exit 兜底超时一经发布即为最终结论：在锁内读取，保证与标志位一致。
    /// 先来后到的等待方都必须重放同一份结论，不能收到原始停机异常。
    /// </summary>
    private Exception? GetPublishedFailure()
    {
        lock (_gate)
            return _deadlineTimeoutPublished ? _shutdownFailure : null;
    }

    /// <summary>已提交的失败结论（成功提交为 null），供重放路径优先于任务自身抛出的异常。</summary>
    private Exception? GetCommittedFailure()
    {
        lock (_gate)
            return _conclusionCommitted ? _shutdownFailure : null;
    }

    /// <summary>
    /// 已提交的对外结论不可改写：已有首次结论（释放失败或超时）时，
    /// 迟到的重试超时或失败只能用这份结论结束等待方，保证退出前后重放同一结果。
    /// 持有 <see cref="_gate"/> 时调用。
    /// </summary>
    private Exception PreferCommittedConclusion(Exception fallback)
        => _conclusionCommitted && _shutdownFailure is not null ? _shutdownFailure : fallback;

    /// <summary>超时成为最终结论时随附优雅阶段异常，避免原始失败原因只剩日志可查。</summary>
    private TimeoutException CreateTimeoutException(string message)
    {
        var exception = new TimeoutException(message);
        if (_gracefulFailure is not null)
            exception.Data[nameof(_gracefulFailure)] = _gracefulFailure;
        return exception;
    }

    /// <summary>
    /// 业务收尾是否已无法推进：只有 Dispatcher 开始/完成拆除时才成立。
    /// Exit 阻塞 Dispatcher 线程并不等于拆除——嵌套消息泵仍会驱动排队的 UI 续体，
    /// 此时必须继续等待收尾。
    /// </summary>
    private bool IsShellDispatcherTornDown()
    {
        var dispatcher = shell.Dispatcher;
        return dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished;
    }

    /// <summary>宿主是否已成功释放：关窗路径只以该事实判断「清理完成」，不以在途任务结束代替。</summary>
    private bool IsHostDisposed()
    {
        lock (_gate)
            return _hostDisposed;
    }

    /// <summary>
    /// 强制退出计时的剩余额度：二次关闭的期限已启动时，所有接管释放的路径都与关窗
    /// 共用同一个截止时间，不能让等待方在窗口关闭后再多等一个完整窗口；未启动计时时使用完整超时。
    /// </summary>
    private TimeSpan RemainingForceCloseBudget()
    {
        if (_forceCloseStartedAt is not { } startedAt)
            return options.ForceExitTimeout;

        var remaining = options.ForceExitTimeout - Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>兜底：任何绕过协调停机的退出路径（如 Application.Shutdown）尽力释放容器。</summary>
    public void OnApplicationExit(object? sender, ExitEventArgs e) => DisposeHostOnProcessExit();

    /// <summary>同步有界释放入口，供 Exit 事件与直测使用（<see cref="ExitEventArgs"/> 无公开构造函数）。</summary>
    internal void DisposeHostOnProcessExit()
    {
        // 先标记再等待：Exit 回调同步阻塞 Dispatcher 线程，UI 亲和的业务收尾
        // 只能在进程退出后由 WPF 拆除，优雅管线不得继续等它。
        _processExitObserved.TrySetResult();
        monitor?.Dispose();
        _closeGate.Abort();

        // 直接释放期间经消息泵重入的清理回调（例如释放实现再次调用 ShutdownAsync）
        // 等待的是「自己」：必须与停机管线同样立即失败，而不是把退出路径挂死。
        var previousReentry = _shutdownReentry.Value;
        _shutdownReentry.Value = true;
        try
        {
            DisposeHostOnce();
        }
        finally
        {
            _shutdownReentry.Value = previousReentry;
        }
    }

    private Task StartGracefulShutdownAsync()
    {
        monitor?.Dispose();
        lock (_gate)
        {
            if (_gracefulTask is not null) return _gracefulTask;

            // 先登记任务再开跑：同步执行段内重入的关闭/退出请求能看到在途任务。
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _gracefulTask = completion.Task;
            _gracefulCompletion = completion;
            _gracefulWork = work.Task;
            _ = RunGracefulShutdownAsync(completion, work);
            return completion.Task;
        }
    }

    /// <summary>
    /// 运行优雅停机管线：<paramref name="completion"/> 是给等待方的结论（超时可提前结束），
    /// <paramref name="work"/> 是实际工作（业务收尾、停止与释放）的结束信号。
    /// 两者必须分开：结论已超时不代表宿主已停止，释放所有权仍属于在途工作。
    /// 整条管线在线程池执行：真实应用退出（<c>Application.Shutdown()</c>）会忽略窗口取消，
    /// 并在同步阻塞的 Exit 回调中等待清理；若业务收尾在 UI 线程启动，
    /// 它的 await 续体会排进 Dispatcher，永远不会被推进，宿主也就永远得不到停止与释放。
    /// </summary>
    private Task RunGracefulShutdownAsync(TaskCompletionSource completion, TaskCompletionSource work)
    {
        // 重入标记只覆盖本次调用创建的线程池工作任务；调用方（例如首次 Closing 派发栈）
        // 不得因同步执行段残留该标记而把后续正常关窗误判为清理回调重入。
        // Task.Run 在调用时捕获执行上下文，池内续体仍能识别清理回调。
        var previousReentry = _shutdownReentry.Value;
        _shutdownReentry.Value = true;
        try
        {
            _state = ShutdownState.Stopping;

            return Task.Run(async () =>
            {
                // 诊断在线程池上写：本调用发生在 UI 线程的首次关窗栈内，
                // 日志提供程序同步阻塞时不得让停机管线与强制退出计时推迟启动。
                LogInformation(WpfHostingEventIds.ApplicationShutdownStarting, "协调停机开始。");
                try
                {
                    if (options.BeforeHostStopAsync is not null)
                    {
                        try
                        {
                            var teardown = options.BeforeHostStopAsync();
                            // 业务收尾若要调度回 UI（消费者的 UI 亲和收尾），Dispatcher 开始拆除后
                            // 这些续体才不会再被推进。Application.Exit 只是同步阻塞了 Dispatcher 线程，
                            // 嵌套消息泵仍会驱动排队的续体：此时必须继续等待收尾，
                            // 不能把仍在访问宿主的任务当成已交出清理所有权。
                            await AwaitTeardownAsync(teardown).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            HandleGracefulFailure(completion, exception);
                            return;
                        }
                    }

                    try
                    {
                        await host.StopModularHostAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        // 停止已确认结束（失败）：允许立即接管释放，不再受在途工作守卫约束。
                        HandleGracefulFailure(completion, exception);
                        return;
                    }

                    await DisposeAndPublishAsync(completion).ConfigureAwait(false);
                }
                finally
                {
                    work.TrySetResult();
                }
            });
        }
        finally
        {
            _shutdownReentry.Value = previousReentry;
        }
    }

    private static readonly TimeSpan TeardownDispatcherPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// 等待业务收尾完成；Dispatcher 开始拆除是唯一允许放弃等待 UI 收尾的条件
    /// （与启动分区的孤儿判定一致）。收尾若挂起在排回 Dispatcher 的续体上，
    /// 拆除后该续体不会再执行，继续等待会让管线永远走不到 StopAsync 与释放；
    /// 放弃等待只解除等待本身，任务异常仍被观察，不影响最终结论。
    /// </summary>
    private async Task AwaitTeardownAsync(Task teardown)
    {
        while (!teardown.IsCompleted)
        {
            if (!IsShellDispatcherTornDown())
            {
                await Task.WhenAny(teardown, Task.Delay(TeardownDispatcherPollInterval))
                    .ConfigureAwait(false);
                continue;
            }

            LogWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                "Dispatcher 已开始拆除：业务收尾的 UI 续体无法再推进，跳过收尾继续停止与释放。");
            _ = teardown.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            return;
        }

        // 已完成（含失败）时回到原语义：异常交给停机管线判定。
        await teardown.ConfigureAwait(false);
    }

    /// <summary>优雅停机失败（停止或业务收尾）：状态与在途结论落定后按需发起尽力释放。</summary>
    private void HandleGracefulFailure(TaskCompletionSource completion, Exception exception)
    {
        _gracefulFailure = exception;

        bool deadlineTimedOut;
        bool forceCloseRequested;
        lock (_gate)
        {
            // 期限超时（强制关窗）可能已发布失败结论，迟到的真实失败不得改写状态；
            // 状态转换与在途结论发布在同一临界区完成：期限发布方要么看到超时已发布、
            // 要么看到 Faulted，不会出现「窗口已按期限放行、等待方却收不到结论」。
            deadlineTimedOut = _deadlineTimeoutPublished;
            if (!deadlineTimedOut)
            {
                if (_state == ShutdownState.Stopping)
                    _state = ShutdownState.Faulted;
                completion.TrySetException(exception);
            }

            forceCloseRequested = _forceCloseRequested;
        }

        // Application.Exit 已认领退出时没有人会接管释放：Exit 只等待在途工作、
        // 不另起释放；若这里不启动释放，实际工作任务结束后宿主将永不释放。
        var processExitObserved = _processExitObserved.Task.IsCompleted;

        if (deadlineTimedOut || forceCloseRequested || processExitObserved)
        {
            // 用户已要求强退（或窗口已按期限放行、或 Exit 已在等待）：停止已确认结束（失败），
            // 不会与 Stop 并发，立即发起一次尽力释放；释放与关窗共用同一截止时间，
            // 避免既无人接管、又没有释放，宿主永远得不到释放。
            // 本调用来自停机管线内部：实际工作尚未收尾，但停止已结束，跳过在途工作守卫。
            // 先认领释放再写日志：日志提供程序同步阻塞时，实际工作任务不能因此迟迟不结束，
            // 否则退出兜底仍把它当清理所有者，既不会接管也没人释放。
            var forced = DisposeAfterFaultAsync(RemainingForceCloseBudget(), fromGracefulPipeline: true);
            _ = forced.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        LogError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
            "协调停机失败；下一次关闭请求将强制退出。");
    }

    /// <summary>停止成功后释放宿主并发布共享结论；在无 UI 上下文的工作任务内执行。</summary>
    private async Task DisposeAndPublishAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeHostOnceAsync();
        }
        catch (Exception exception)
        {
            // 释放失败后默认 DI 已把作用域标记为已释放：后续对同一宿主的重试可能不补齐，
            // 记录为独立的释放失败结论，强制路径不得把它改写为成功。
            _disposeFailure = exception;
            lock (_gate)
            {
                if (_state == ShutdownState.Stopping && !_deadlineTimeoutPublished)
                {
                    _state = ShutdownState.Faulted;
                    _shutdownFailure = exception;
                    // 首次释放失败即首个对外结论：强制重试成功也不得把它改写。
                    _conclusionCommitted = true;
                }

                // 与成功路径相同：状态提交与等待方唤醒在同一临界区完成，日志不得夹在中间。
                completion.TrySetException(exception);
            }

            LogError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
                "协调停机时释放宿主失败；下一次关闭请求将强制重试。");
            return;
        }

        lock (_gate)
        {
            // 已被强制关窗的期限结论取代时不再发布成功；已提交的终态不可改写。
            if (_state != ShutdownState.Stopping || _deadlineTimeoutPublished || _conclusionCommitted)
                return;
            _state = ShutdownState.Completed;
            _shutdownFailure = null;
            _conclusionCommitted = true;
            // 终态与共享结论在同一临界区发布：后到的 ShutdownAsync 看到 Completed 时，
            // 先到的等待方必须也已能拿到结论；日志写在线程池上可能阻塞（提供程序同步 IO），
            // 不能让它把「状态已提交」与「等待方被唤醒」拆开。
            completion.TrySetResult();
        }

        LogInformation(WpfHostingEventIds.ApplicationShutdownCompleted, "协调停机完成。");
    }

    /// <summary>
    /// 强制关窗的期限已到但优雅停机仍未返回：把超时结论发布给共享的完成信号，
    /// 让等待 <see cref="ShutdownAsync"/> 的调用方可以继续收尾。
    /// 实际清理仍由在途任务独占，不在此另起释放。
    /// </summary>
    private void PublishDeadlineTimeout()
    {
        var completion = _gracefulCompletion;
        if (completion is null) return;

        var timeout = CreateTimeoutException(
            $"停机等待超过 {options.ForceExitTimeout}，窗口已强制关闭，清理未完成。");
        lock (_gate)
        {
            if (_state != ShutdownState.Stopping || _deadlineTimeoutPublished) return;
            // 先落定结论与标志，再唤醒等待方：续体在锁外的线程池上立即运行，
            // 若先 TrySetException，它会读到未发布的标志并把超时误判成优雅失败，
            // 从而在 StopAsync 仍在途时另起释放。
            _shutdownFailure = timeout;
            _deadlineTimeoutPublished = true;
            _conclusionCommitted = true;
            completion.TrySetException(timeout);
        }
    }

    /// <summary>
    /// 强制释放的期限已到仍未完成：发布超时结论，保证关窗后等待 `ShutdownAsync` 的调用方立即返回。
    /// 实际释放仍在后台继续，下一次进程级 Exit 不重复释放。
    /// </summary>
    private void PublishForcedDeadlineTimeout()
    {
        var completion = _forcedDisposeCompletion;
        if (completion is null) return;

        lock (_gate)
        {
            if (_deadlineTimeoutPublished || completion.Task.IsCompleted) return;
            var timeout = PreferCommittedConclusion(CreateTimeoutException(
                $"强制退出等待宿主释放超过 {options.ForceExitTimeout}，清理未完成。"));
            // 与释放结果发布共用一把锁：先落定结论与标志，再唤醒等待方，
            // 迟到的真实释放结果不会被误当成首次结论。
            _shutdownFailure = timeout;
            _deadlineTimeoutPublished = true;
            _conclusionCommitted = true;
            completion.TrySetException(timeout);
        }
    }

    /// <summary>
    /// 期限超时结论一经发布即为最终结论：之后实际清理返回的结果（含成功）不得改写，
    /// 否则同一次停机向不同调用方给出相反结论。
    /// </summary>
    private void RecordShutdownResult(Exception? failure)
    {
        if (_deadlineTimeoutPublished || _conclusionCommitted) return;
        _shutdownFailure = failure;
        _conclusionCommitted = true;
    }

    private Task DisposeAfterFaultAsync(TimeSpan? remainingDeadline = null, bool fromGracefulPipeline = false)
    {
        lock (_gate)
        {
            if (_forcedDisposeTask is not null) return _forcedDisposeTask;

            // 实际停机工作仍在途（StopAsync 可能仍在使用插件容器）时不得另起释放：
            // 释放所有权尚未移交，等待实际工作结束即可。
            // 判断依据必须是实际工作而非对外结论——Exit 兜底或期限超时可能已把结论
            // 标为失败，但停止仍在运行；以结论为准会把「超时」误判成「停止已结束」。
            // 停机管线内部（停止已确认失败）调用时跳过本守卫，由调用方保证不并发。
            if (!fromGracefulPipeline && _state == ShutdownState.Stopping && _gracefulWork is { IsCompleted: false })
                return _gracefulWork;

            // 二次关闭的期限已启动时，强制释放必须与关窗共享同一截止时间，
            // 不能另起一个完整窗口让等待方在窗口关闭后继续空等。
            var timeout = remainingDeadline ?? options.ForceExitTimeout;
            if (timeout > options.ForceExitTimeout) timeout = options.ForceExitTimeout;
            if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _forcedDisposeTask = completion.Task;
            _forcedDisposeCompletion = completion;
            _forcedDisposeStartedAt = Stopwatch.GetTimestamp();
            _forcedDisposeTimeout = timeout;
            _ = RunForcedDisposeAsync(completion, timeout);
            return completion.Task;
        }
    }

    /// <summary>
    /// 关窗路径的强制释放：失败与超时已在 <see cref="RunForcedDisposeAsync"/> 记录，
    /// 这里吞掉异常，保证窗口仍能关闭；可控退出路径改用 <see cref="ShutdownAsync"/> 的抛出版本。
    /// </summary>
    private async Task TryDisposeAfterFaultAsync()
    {
        try
        {
            await DisposeAfterFaultAsync();
        }
        catch (Exception)
        {
            // 已在强制释放路径记录；关闭窗口不因清理失败被阻断。
        }
    }

    /// <summary>
    /// 强制退出路径必须有界：释放实现挂死时窗口仍要能关闭。
    /// 释放放到线程池执行——同步 Dispose 或首次挂起前的阻塞会拖住调用线程，
    /// 超时计时与窗口关闭都无法进行；离开 UI 线程后 Dispatcher 仍可泵消息，
    /// 依赖 Dispatcher 的异步续体不受影响。
    /// 超时与失败以异常结束共享任务：「允许退出」与「清理完成」不是同一结论，
    /// 可控退出调用方必须能区分；下一次进程级 Exit 不再重复释放。
    /// </summary>
    private async Task RunForcedDisposeAsync(TaskCompletionSource completion, TimeSpan timeout)
    {
        _shutdownReentry.Value = true;
        _state = ShutdownState.Disposing;
        try
        {
            var dispose = DisposeHostForcedAsync();
            // 本方法可能从 UI 线程启动（关窗处理器）：等待不得捕获 UI 上下文，
            // 否则 Dispatcher 在强制释放期间结束，共享任务即使已在线程池完成也发布不出结论。
            if (await Task.WhenAny(dispose, Task.Delay(timeout)).ConfigureAwait(false) != dispose)
            {
                _ = dispose.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
                var timeoutException = CreateTimeoutException(
                    $"强制退出等待宿主释放超过 {timeout}，清理未完成。");
                // 关窗路径可能已按同一截止时间发布超时：保留先发布的结论。
                // 与发布方共用一把锁：完成状态与结论的判定必须是同一临界区。
                // 首次释放失败已提交时（重试超时不能补齐清理），仍以首次结论结束等待方。
                // 结论先于日志发布：日志提供程序阻塞不得推迟等待方观察到超时。
                lock (_gate)
                {
                    var conclusion = PreferCommittedConclusion(timeoutException);
                    if (completion.TrySetException(conclusion))
                        RecordShutdownResult(conclusion);
                }
                LogWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                    "强制退出等待宿主释放超时（{Timeout}），跳过等待继续退出。", timeout);
                return;
            }

            try
            {
                await dispose.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // 首次释放失败已提交时，重试的另一种失败也不得改写首次结论。
                _disposeFailure ??= exception;
                lock (_gate)
                {
                    var conclusion = PreferCommittedConclusion(exception);
                    if (completion.TrySetException(conclusion))
                        RecordShutdownResult(conclusion);
                }
                LogError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
                    "强制退出时释放宿主失败。");
                return;
            }

            var priorFailure = GetCommittedFailure() ?? _disposeFailure;
            if (priorFailure is not null)
            {
                // 之前的释放尝试已失败：重试返回不代表补齐（默认 DI 在首个服务抛错后
                // 就不再遍历剩余服务）。保留首次失败的结论，只把本次重试当尽力清理。
                // 结论先于日志发布：日志提供程序阻塞不得推迟等待方观察到失败。
                lock (_gate)
                {
                    if (completion.TrySetException(priorFailure))
                        RecordShutdownResult(priorFailure);
                }
                LogWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                    "强制重试释放已返回，但首次释放失败仍视为清理未完成。");
                return;
            }

            lock (_gate)
            {
                if (completion.TrySetResult())
                    RecordShutdownResult(null);
            }
        }
        finally
        {
            _state = ShutdownState.Completed;
        }
    }

    private void CloseShellSafely()
    {
        try
        {
            shell.Close();
        }
        catch (Exception exception)
        {
            LogError(WpfHostingEventIds.ApplicationShutdownFailed, exception, "停机完成后的窗口关闭失败。");
        }
    }

    /// <summary>
    /// 优雅停机端到端等待 <see cref="IAsyncDisposable.DisposeAsync"/>。
    /// 释放一律在线程池执行：默认 DI 的 DisposeAsync 会在首次挂起前内联执行同步服务的
    /// <see cref="IDisposable.Dispose"/>（Generic Host 与插件宿主都实现了 IAsyncDisposable），
    /// 在 UI 线程执行会冻结 Dispatcher，二次关闭的强制退出计时根本不会启动。
    /// 线程契约：释放实现不得依赖 UI 线程亲和；需要 UI 线程的资源必须自行经 Dispatcher 调度
    /// （UI 线程同时在等待，消息泵仍会处理这些续体）。
    /// </summary>
    private async Task DisposeHostOnceAsync()
    {
        Task attempt;
        lock (_gate)
            attempt = ClaimDisposeAttemptLocked(allowRetry: false);
        await attempt;
    }

    /// <summary>强制退出专用：认领共享释放任务；已有在途尝试时等待同一任务，不再另行释放。</summary>
    private Task DisposeHostForcedAsync()
    {
        lock (_gate)
            return ClaimDisposeAttemptLocked(allowRetry: true);
    }

    /// <summary>
    /// 持有 <see cref="_gate"/> 时调用：认领一次宿主释放。
    /// 已有在途尝试时返回同一任务——所有入口共享，绝不并发释放同一个宿主；
    /// 上一次尝试已失败结束时，仅强制路径（<paramref name="allowRetry"/>）可发起新的尝试。
    /// </summary>
    private Task ClaimDisposeAttemptLocked(bool allowRetry)
    {
        if (_hostDisposed)
            return Task.CompletedTask;
        if (_disposeTask is { IsCompleted: false })
            return _disposeTask;
        if (_disposeTask is not null && !allowRetry)
            return _disposeTask;

        _disposeTask = Task.Run(DisposeHostCoreAsync);
        return _disposeTask;
    }

    private async Task DisposeHostCoreAsync()
    {
        await DisposeHostAsync(host);
        _hostDisposed = true;
    }

    /// <summary>
    /// 同步兜底入口，仅用于 <see cref="Application.Exit"/>。该事件无法等待异步契约，
    /// 只能有界等待：释放放线程池执行可避开隐式捕获的 UI 上下文，但依赖
    /// `Dispatcher.InvokeAsync` 的释放实现仍无法在阻塞的 UI 线程上完成；
    /// 超时、失败或取消都只记录日志并继续退出，由进程终止回收剩余资源。
    /// 若停机任务仍在途，释放所有权属于该任务：本入口只等待、不得另起释放
    /// （模块可能仍在 StopAsync，并发释放会让停止逻辑访问已释放服务）；
    /// 额度内等不到时发布可重放的超时结论，等待同一停机的调用方不会永久挂起。
    /// 正常关机与可控退出路径必须使用 <see cref="DisposeHostOnceAsync"/> 或 <see cref="ShutdownAsync"/>。
    /// </summary>
    private void DisposeHostOnce()
    {
        Task? inFlight;
        TimeSpan wait;
        lock (_gate)
        {
            if (_hostDisposed) return;
            inFlight = _state switch
            {
                // 等实际工作而不是对外结论：结论可能已被 Exit 兜底按超时结束，
                // 而 StopAsync 仍在运行，此时必须继续把它视为清理所有者。
                ShutdownState.Stopping => _gracefulWork ?? _gracefulTask,
                ShutdownState.Disposing => _forcedDisposeTask,
                _ => null,
            };
            wait = _closeAllowed ? TimeSpan.Zero : ExitWaitBudget();
        }

        if (inFlight is not null)
        {
            // 在途任务仍持有清理所有权：只做有界等待，不得并发释放。
            // 但它在额度内结束后清理可能仍未发生（例如 StopAsync 失败且没有等待
            // ShutdownAsync 的调用方接管）：此时由 Exit 兜底补一次有界释放，否则宿主永不释放。
            var startedAt = Stopwatch.GetTimestamp();
            if (!WaitForInFlightShutdown(inFlight, wait))
            {
                // 在途任务在额度内没有结束：清理所有权仍留在它身上（不得另起释放），
                // 但等待同一停机的调用方必须得到可观察、可重放的超时结论，
                // 否则它们的 await 在进程退出后永远等不到完成。
                // 先发布结论再写日志，且日志不落在同步退出路径上：
                // 日志提供程序阻塞不得推迟等待方观察到结论，也不得拖住进程退出。
                PublishExitWaitTimeout(inFlight, wait);
                LogExitWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                    "Application.Exit 等待在途停机在 {Timeout} 内未完成，继续退出。", wait);
                return;
            }

            // 兜底接管与在途等待共用同一绝对截止时间：不重复计算完整窗口。
            DisposeOnExitBounded(BudgetRemaining(startedAt, wait));
            return;
        }

        DisposeOnExitBounded(wait);
    }

    /// <summary>从一份预算中扣除已消耗的时间；耗尽时返回零，表示不再追加等待。</summary>
    private static TimeSpan BudgetRemaining(long startedAt, TimeSpan budget)
    {
        var remaining = budget - Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Exit 兜底在额度内没等到在途停机：把超时结论发布给该停机的共享完成信号，
    /// 清理所有权保持不变（在途任务继续在后台执行，不另起释放）。
    /// 已发布的结论可重放：退出前已开始等待的调用方与退出后的重放调用方看到同一结果。
    /// </summary>
    private void PublishExitWaitTimeout(Task inFlight, TimeSpan wait)
    {
        lock (_gate)
        {
            if (_deadlineTimeoutPublished) return;
            // 在途对象可能是实际工作或对外结论（构造间隙）：两者都映射到同一结论信号。
            var completion = ReferenceEquals(inFlight, _gracefulWork) || ReferenceEquals(inFlight, _gracefulTask)
                ? _gracefulCompletion
                : ReferenceEquals(inFlight, _forcedDisposeTask)
                    ? _forcedDisposeCompletion
                    : null;
            if (completion is null || completion.Task.IsCompleted) return;

            var timeout = PreferCommittedConclusion(CreateTimeoutException(
                $"Application.Exit 等待在途停机超过 {wait}，清理未完成。"));
            // 先落定结论与标志，再唤醒等待方（与其它超时发布同一临界区）。
            _shutdownFailure = timeout;
            _deadlineTimeoutPublished = true;
            _conclusionCommitted = true;
            completion.TrySetException(timeout);
        }
    }

    /// <summary>
    /// Exit 兜底的直接释放：认领共享释放任务后在给定额度内等待，失败只记录日志；
    /// 已有在途尝试时等待同一任务，不并发另起释放。
    /// 额度由调用方按同一绝对截止时间换算（在途等待已消耗的部分不再重复计算），
    /// 强制释放已经超时后不得再追加一个完整窗口，否则进程在窗口已强制关闭后
    /// 仍被拖住最多 <see cref="ExitDisposeTimeout"/>。
    /// 结束后发布可重放的终态：Dispatcher 已关闭时，之后的公开调用只能读取结论。
    /// </summary>
    private void DisposeOnExitBounded(TimeSpan wait)
    {
        Task attempt;
        TaskCompletionSource conclusion;
        lock (_gate)
        {
            attempt = ClaimDisposeAttemptLocked(allowRetry: false);
            conclusion = _exitConclusion ??=
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (wait <= TimeSpan.Zero)
        {
            // 清理未确认完成：先发布结论，退出后的公开调用只重放，不再推进停机；
            // 日志后置且投递到线程池，提供程序阻塞不推迟等待方观察到结论，也不拖住退出。
            var timeout = CreateTimeoutException(
                "Application.Exit 兜底释放在停机期限内未完成，清理未完成。");
            PublishExitConclusion(timeout);
            CompleteExitConclusion(conclusion, timeout);
            LogExitWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                "Application.Exit 兜底释放在停机期限内未完成，不再追加等待，继续退出。");
            return;
        }

        Exception? failure = null;
        try
        {
            // 释放实现可能经 Dispatcher 回到 UI（例如界面收尾）：
            // 在 Exit 阻塞 Dispatcher 线程期间，只有支持消息泵的有界等待才能让它完成。
            if (!DispatcherSynchronousWait.Wait(attempt, wait))
            {
                // 清理未确认完成：发布超时结论，退出后的公开调用只重放，不再推进停机。
                failure = CreateTimeoutException(
                    $"Application.Exit 兜底释放在 {wait} 内未完成，清理未完成。");
                PublishExitConclusion(failure);
                CompleteExitConclusion(conclusion, failure);
                LogExitWarning(WpfHostingEventIds.ApplicationShutdownFailed,
                    "Application.Exit 兜底释放在 {Timeout} 内未完成，跳过等待继续退出。", wait);
                return;
            }
        }
        catch (AggregateException exception)
        {
            // 先发布失败结论再记录日志：等待方不得被日志提供程序阻塞。
            failure = exception.InnerException ?? exception;
            PublishExitConclusion(failure);
            CompleteExitConclusion(conclusion, failure);
            LogExitError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
                "Application.Exit 兜底释放宿主失败（失败或被取消）。");
            return;
        }

        PublishExitConclusion(failure);
        CompleteExitConclusion(conclusion, failure);
    }

    /// <summary>
    /// 直接释放的对外结论：已提交的首次结论优先于本次结果，
    /// 保证退出期间重入的等待方与退出后的重放调用方观察到同一结果。
    /// </summary>
    private void CompleteExitConclusion(TaskCompletionSource source, Exception? failure)
    {
        var conclusion = GetCommittedFailure() ?? failure;
        if (conclusion is null)
            source.TrySetResult();
        else
            source.TrySetException(conclusion);
    }

    /// <summary>
    /// Exit 兜底直接释放结束后发布可重放的终态：Dispatcher 已关闭时，之后的公开调用
    /// 只能读取结论，不能在后台再推进一次停机（<c>BeforeHostStopAsync</c>/<c>StopAsync</c>
    /// 不得在已释放的宿主上重跑）。在途停机（<see cref="ShutdownState.Stopping"/>/
    /// <see cref="ShutdownState.Disposing"/>）持有自己的结论，不在此改写。
    /// </summary>
    private void PublishExitConclusion(Exception? failure)
    {
        lock (_gate)
        {
            if (_state is ShutdownState.Stopping or ShutdownState.Disposing) return;
            if (_deadlineTimeoutPublished) return;
            // 已发布的终态（尤其是首次释放失败）不得被后到的 Exit 兜底改写为成功：
            // 强制重试即使正常返回也可能没有补齐清理，等待方在退出前后必须看到同一结论。
            if (_conclusionCommitted) return;
            _state = ShutdownState.Completed;
            _shutdownFailure = failure;
            _conclusionCommitted = true;
        }
    }

    /// <summary>
    /// Exit 兜底的等待额度：不超过 <see cref="ExitDisposeTimeout"/> 与配置的强制退出窗口，
    /// 并截断到在途关机（强制关窗计时）与在途强制释放各自的剩余期限，绝不重复计算同一个窗口。
    /// 持有 <see cref="_gate"/> 时调用。
    /// </summary>
    private TimeSpan ExitWaitBudget()
    {
        var wait = ExitDisposeTimeout;
        // 用户主动缩小强制退出窗口时，Exit 兜底同样不得超出该窗口。
        if (options.ForceExitTimeout < wait)
            wait = options.ForceExitTimeout;

        if (_forceCloseStartedAt is { } closeStartedAt)
        {
            var remaining = options.ForceExitTimeout - Stopwatch.GetElapsedTime(closeStartedAt);
            if (remaining < wait) wait = remaining;
        }

        if (_forcedDisposeStartedAt is { } disposeStartedAt)
        {
            var remaining = _forcedDisposeTimeout - Stopwatch.GetElapsedTime(disposeStartedAt);
            if (remaining < wait) wait = remaining;
        }

        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <summary>
    /// Exit 期间已有在途停机时只做有界等待，不重复释放。
    /// <paramref name="wait"/> 由调用方按强制退出/强制释放的剩余期限计算：
    /// 计时未到期时不能因为 Exit 提前放行而跳过等待，已到期则不再追加，避免总时长翻倍。
    /// 等待期间泵 Dispatcher：Exit 已阻塞 Dispatcher，停在 Dispatcher 上的启动续体
    /// （例如宿主启动期的本地化初始化）只有靠嵌套消息泵才能推进，否则直到上限都无法清理。
    /// 返回 true 表示在途任务已在额度内结束（失败也算结束）：清理是否完成由调用方再判断。
    /// </summary>
    private bool WaitForInFlightShutdown(Task inFlight, TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero)
            return false;

        // 同步兜底不接受无限等待：Task.Wait(TimeSpan) 上限是 int.MaxValue 毫秒，
        // 而配置允许的 ForceExitTimeout 远大于它；超出部分按 ExitDisposeTimeout 截断。
        if (wait > ExitDisposeTimeout)
            wait = ExitDisposeTimeout;

        try
        {
            return DispatcherSynchronousWait.Wait(inFlight, wait);
        }
        catch (AggregateException exception)
        {
            // 在途任务以失败结束：停止/释放可能未完成，但任务已不再持有清理，
            // 交回 Exit 兜底按「已结束」处理。
            LogExitError(WpfHostingEventIds.ApplicationShutdownFailed, exception,
                "Application.Exit 等待的在途停机失败（失败或被取消）。");
            return true;
        }
    }

    private static async ValueTask DisposeHostAsync(IHost target)
    {
        if (target is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync();
        else
            target.Dispose();
    }

    /// <summary>
    /// 日志提供程序可能在停机期间抛出（管线已部分释放）；日志失败不得让共享停机任务悬挂，
    /// 也不得改变停机结论。
    /// </summary>
    private void LogInformation(EventId eventId, string message)
    {
        try { logger.LogInformation(eventId, message); }
        catch (Exception) { }
    }

    private void LogWarning(EventId eventId, string message, params object?[] arguments)
    {
        try { logger.LogWarning(eventId, message, arguments); }
        catch (Exception) { }
    }

    private void LogError(EventId eventId, Exception exception, string message)
    {
        try { logger.LogError(eventId, exception, message); }
        catch (Exception) { }
    }

    /// <summary>
    /// Exit 回调在 Dispatcher 线程上同步执行，日志提供程序可能同步阻塞（文件/网络 IO）：
    /// 退出路径上的诊断必须离开同步阶段投递到线程池，不能让日志把进程退出无限拖住。
    /// 进程随即终止时这些日志可能来不及写出，退出及时性优先于可观察性。
    /// </summary>
    private void LogExitWarning(EventId eventId, string message, params object?[] arguments)
    {
        _ = Task.Run(() =>
        {
            try { logger.LogWarning(eventId, message, arguments); }
            catch (Exception) { }
        });
    }

    private void LogExitError(EventId eventId, Exception exception, string message)
    {
        _ = Task.Run(() =>
        {
            try { logger.LogError(eventId, exception, message); }
            catch (Exception) { }
        });
    }
}
