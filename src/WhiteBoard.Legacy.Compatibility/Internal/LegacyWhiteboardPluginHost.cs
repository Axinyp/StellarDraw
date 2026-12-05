using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Windows.Controls;
using System.Windows.Threading;
using WhiteBoard.Contracts.Plugin;
using WhiteBoard.Contracts.Wpf;

namespace WhiteBoard.Legacy.Compatibility.Internal;

/// <summary>
/// 在应用侧承载单个 frozen legacy WPF plugin 的内部生命周期实现。
/// 它只使用公开 plugin contracts，不是 Axinyp 模块，也不构成安全隔离边界。
/// </summary>
internal sealed class LegacyWhiteboardPluginHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private LegacyWhiteboardPluginLoadContext? _loadContext;
    private WeakReference<AssemblyLoadContext>? _weakLoadContext;
    private IWhiteboardWpfPlugin? _plugin;
    private IPluginViewHandle? _viewHandle;
    // 视图引用在 UI 线程挂接时捕获：清理可能来自后台线程或 Dispatcher 已拆除的路径，
    // 此时再读插件的 View 属性可能跨线程访问或抛异常，会跳过后续停止、释放与 ALC 卸载。
    private object? _view;
    private CancellationTokenSource? _lifecycleCancellation;
    private ContentControl? _pluginHost;
    // 门闩持有者登记：门闩持有者是「加载」且其 Dispatcher 已拆除时，加载的续体
    // 不会再提交状态、也不会释放门闩，等待方才能安全放弃。必须按持有者而不是等待者判断：
    // 卸载持有门闩、另有加载排队时，等待方看到有加载在排队就放弃会绕过仍在运行的清理。
    private readonly object _gateStateLock = new();
    private GateHolder _gateHolder;
    // 门闩当前的加载轮次：接管必须认领到观察时的那一轮，否则旧加载结束后新加载写入的
    // 待定资源会被当作旧一轮的孤儿资源取消、卸载。
    private LoadRound? _gateRound;
    // 已创建但尚未提交到宿主状态的加载资源：加载续体被拆除丢弃后不会再有人清理它们，
    // 释放/卸载路径必须能接管（取消加载令牌、请求卸载 ALC，并如实报告无法执行的 UI 清理）。
    private IWhiteboardWpfPlugin? _pendingPlugin;
    private IPluginViewHandle? _pendingViewHandle;
    private CancellationTokenSource? _pendingCancellation;
    private LegacyWhiteboardPluginLoadContext? _pendingLoadContext;
    // 中断加载的接管：在锁内与轮次观察一起认领唯一一次，结论绑定到那一轮加载；
    // 所有并发等待方等待并观察同一结论，不会在「已认领、尚无失败」的窗口里第二个调用报告成功。
    private AbandonedLoadCleanup? _abandonedLoadCleanup;
    // 加载失败回滚的完成信号：在进入可能跨线程推进的回滚之前登记，退出路径据此区分
    // 「被中断的加载」与「仍在推进的回滚」，不重复清理同一批资源。信号携带回滚的清理结论，
    // 并且只属于发起它的那次加载——回滚结束后清除，下一次加载的接管不得把它当成自己的回滚。
    private Task<InvalidOperationException?>? _loadRollbackCleanup;
    // 清理未能确认完成时保留结论：活动状态已清空（不再有可重试的清理入口），
    // 后续卸载/释放必须重放同一失败，不能把「没有活动状态」当成清理成功。
    private InvalidOperationException? _unconfirmedCleanupFailure;

    private readonly record struct PendingLoadState(
        IWhiteboardWpfPlugin? Plugin,
        IPluginViewHandle? ViewHandle,
        CancellationTokenSource? Cancellation,
        LegacyWhiteboardPluginLoadContext? LoadContext);

    /// <summary>
    /// 一次加载的轮次标识：轮次决定中断判定与接管归属，Dispatcher 拆除后该轮不会再提交状态。
    /// </summary>
    private sealed class LoadRound(Dispatcher dispatcher)
    {
        public Dispatcher Dispatcher { get; } = dispatcher;
    }

    /// <summary>
    /// 被中断加载的接管结论：绑定发起认领的那一轮加载，后续调用不得把别的轮次
    /// （或旧轮结束后的新加载）当作同一批资源。
    /// </summary>
    private sealed record AbandonedLoadCleanup(
        LoadRound Round,
        Task<InvalidOperationException?> Completion);

    /// <summary>
    /// 门闩入口结果：<see cref="Acquired"/> 为 true 表示门闩已由调用方占用；
    /// 否则 <see cref="InterruptedRound"/> 是观察到的中断轮次，
    /// <see cref="Takeover"/> 是该轮接管的清理任务（仅在要求认领时非空）。
    /// </summary>
    private readonly record struct GateEntry(
        bool Acquired,
        LoadRound? InterruptedRound,
        Task<InvalidOperationException?>? Takeover);

    private enum GateHolder
    {
        None,
        Load,
        Unload,
    }

    internal bool IsLoaded => _plugin is not null;

    internal async Task LoadAsync(
        string pluginAssemblyPath,
        ContentControl pluginHost,
        IPluginMessageBus messageBus,
        IHostCapabilities hostCapabilities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pluginHost);
        ArgumentNullException.ThrowIfNull(messageBus);
        ArgumentNullException.ThrowIfNull(hostCapabilities);
        ValidatePluginAssemblyPath(pluginAssemblyPath);

        while (true)
        {
            var entry = await EnterLifecycleGateAsync(cancellationToken, claimInterruptedLoad: false)
                .ConfigureAwait(false);
            if (entry.Acquired)
                break;

            // 观察到的中断轮次仍由门闩持有：本次加载不能在门闩永久占用的宿主上开始。
            // 持有者已换代（旧加载实际结束）时重新等待，而不是据过期观察拒绝加载。
            if (IsLoadRoundStillHeld(entry.InterruptedRound!))
            {
                throw new InvalidOperationException(
                    "上一次 legacy 插件加载已被 WPF Dispatcher 拆除中断，无法开始新的加载。");
            }
        }

        MarkGateHeld(GateHolder.Load, new LoadRound(pluginHost.Dispatcher));
        try
        {
            // 门闩等待的续体不捕获 UI 上下文（否则拆除后永不返回），等待期间调用线程
            // 可能已离开所属 Dispatcher：视图挂接与插件生命周期必须显式派发回去，
            // 不能把「UI 线程发起的加载」误判为跨线程调用。
            var dispatcher = pluginHost.Dispatcher;
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && !dispatcher.CheckAccess())
            {
                Task dispatched;
                try
                {
                    dispatched = dispatcher.InvokeAsync(
                        () => LoadCommittedStateAsync(
                            pluginAssemblyPath, pluginHost, messageBus, hostCapabilities, cancellationToken),
                        DispatcherPriority.ApplicationIdle).Task.Unwrap();
                }
                catch (Exception dispatchException)
                {
                    throw new InvalidOperationException(
                        "WPF Dispatcher 在 legacy 插件加载开始前已拆除。", dispatchException);
                }

                await dispatched.ConfigureAwait(false);
            }
            else
            {
                await LoadCommittedStateAsync(
                    pluginAssemblyPath, pluginHost, messageBus, hostCapabilities, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseGate();
        }
    }

    private async Task LoadCommittedStateAsync(
        string pluginAssemblyPath,
        ContentControl pluginHost,
        IPluginMessageBus messageBus,
        IHostCapabilities hostCapabilities,
        CancellationToken cancellationToken)
    {
        EnsureDispatcherCanHostView(pluginHost.Dispatcher);
        if (IsLoaded)
            throw new InvalidOperationException("Legacy 白板插件已加载；请先卸载当前插件。");
        if (pluginHost.Content is not null)
            throw new InvalidOperationException("Legacy 白板插件内容槽已被占用。");

        await LoadCoreAsync(pluginAssemblyPath, pluginHost, messageBus, hostCapabilities, cancellationToken);
    }

    internal async Task UnloadAsync()
    {
        // 门闩释放不得依赖 Dispatcher：卸载可能在 UI 线程开始，等待期间 Dispatcher 拆除后
        // 回到 UI 的续体被丢弃，finally 永远不执行，后续 DisposeAsync 与 DI 服务都会卡死。
        // 入口也不校验调用线程：门闩等待会把续体移出 UI 线程（异步加载期间关窗时，
        // 卸载正是排到 UI 后又被移到线程池继续的），而清理中的 UI 亲和工作全部单独派发，
        // 不再依赖卸载入口所在线程。
        var entry = await EnterLifecycleGateAsync(default, claimInterruptedLoad: true).ConfigureAwait(false);
        if (!entry.Acquired)
        {
            // 加载续体随 Dispatcher 拆除被丢弃、不会提交状态：接管加载中已创建的资源，
            // 未能执行的 UI 清理如实抛出，不能报告成卸载成功。
            await AwaitAbandonedLoadTakeoverAsync(entry.Takeover).ConfigureAwait(false);
            return;
        }

        MarkGateHeld(GateHolder.Unload, loadRound: null);
        try
        {
            if (!IsLoaded)
            {
                // 上一次清理未确认完成时状态已清空：必须重放同一失败，不能当成卸载成功。
                ReplayUnconfirmedCleanupFailure();
                return;
            }

            var pluginHost = _pluginHost
                ?? throw new InvalidOperationException("Legacy 白板插件缺少内容槽状态。");

            var cleanupErrors = await TakeStateAndCleanUpAsync(pluginHost).ConfigureAwait(false);
            if (cleanupErrors.Count > 0)
            {
                var failure = new InvalidOperationException("Legacy 白板插件卸载失败，请查看应用诊断。");
                RecordUnconfirmedCleanupFailure(failure);
                WriteDiagnostics("Legacy 白板插件卸载失败。", cleanupErrors);
                throw failure;
            }
        }
        finally
        {
            ReleaseGate();
        }
    }

    /// <summary>
    /// 等待生命周期门闩，期间观察 Dispatcher 拆除与在途加载：加载的续体随拆除被丢弃后
    /// 门闩不会再释放，但加载也不会再提交任何状态，等待方可以安全放弃。
    /// 观察与接管认领在同一临界区内完成：只有持有者仍是观察到的那一轮加载时才认领，
    /// 持有者已换代（旧加载结束、新加载接手）时继续等待，不把新加载的待定资源当作孤儿。
    /// 返回未占用门闩时，<see cref="GateEntry.Takeover"/> 可能为空——那表示观察已过期，
    /// 调用方应重新等待（新的持有者可能仍存活，门闩也可能已释放）。
    /// </summary>
    private async Task<GateEntry> EnterLifecycleGateAsync(
        CancellationToken cancellationToken, bool claimInterruptedLoad)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_lifecycleGate.Wait(0))
                return new GateEntry(Acquired: true, InterruptedRound: null, Takeover: null);

            LoadRound? interrupted;
            Task<InvalidOperationException?>? takeover = null;
            lock (_gateStateLock)
            {
                interrupted = ObserveInterruptedLoadLocked();
                if (interrupted is not null && claimInterruptedLoad)
                    takeover = ClaimOrGetAbandonedLoadLocked(interrupted);
            }

            if (interrupted is not null)
                return new GateEntry(Acquired: false, InterruptedRound: interrupted, Takeover: takeover);

            await Task.Delay(DispatcherTeardownPollInterval, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 在状态锁内观察已中断的加载轮次；返回 null 表示当前加载可能继续
    /// （持有者不是加载、其 Dispatcher 仍存活，或已认领的结论属于已被取代的旧轮）。
    /// </summary>
    private LoadRound? ObserveInterruptedLoadLocked()
    {
        if (_abandonedLoadCleanup is { } recorded)
        {
            // 结论只属于一轮加载：持有者已换代（新加载在另一个存活 Dispatcher 上接手）时不适用。
            if (_gateRound is not null && !ReferenceEquals(_gateRound, recorded.Round))
                return null;
            return recorded.Round;
        }

        if (_gateHolder == GateHolder.Load && _gateRound is { Dispatcher.HasShutdownFinished: true })
            return _gateRound;

        return null;
    }

    /// <summary>
    /// 在状态锁内认领（或复用）被中断加载的清理任务：取走该轮的待定资源并发布共享任务，
    /// 并发等待方等待同一次清理、观察同一结论。
    /// </summary>
    private Task<InvalidOperationException?>? ClaimOrGetAbandonedLoadLocked(LoadRound round)
    {
        if (_abandonedLoadCleanup is { } existing)
            return ReferenceEquals(existing.Round, round) ? existing.Completion : null;

        // 清理放到线程池执行：取消回调与 ALC 卸载可能耗时，不能在持有状态锁时执行。
        var state = TakePendingLoadStateLocked();
        var rollback = _loadRollbackCleanup;
        var completion = Task.Run(() => CleanUpAbandonedLoadAsync(state, rollback));
        _abandonedLoadCleanup = new AbandonedLoadCleanup(round, completion);
        return completion;
    }

    /// <summary>观察到的中断轮次仍是门闩持有者（加载不会被新的加载绕过）。</summary>
    private bool IsLoadRoundStillHeld(LoadRound round)
    {
        lock (_gateStateLock)
            return _gateHolder == GateHolder.Load && ReferenceEquals(_gateRound, round);
    }

    /// <summary>等待被中断加载的清理结论：失败随之抛出，未确认清理不得报告成功。</summary>
    private static async Task AwaitAbandonedLoadTakeoverAsync(Task<InvalidOperationException?>? takeover)
    {
        if (takeover is null)
            return;

        var failure = await takeover.ConfigureAwait(false);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void MarkGateHeld(GateHolder holder, LoadRound? loadRound)
    {
        lock (_gateStateLock)
        {
            _gateHolder = holder;
            _gateRound = loadRound;
        }
    }

    private void ReleaseGate()
    {
        lock (_gateStateLock)
        {
            _gateHolder = GateHolder.None;
            _gateRound = null;
        }

        _lifecycleGate.Release();
    }

    private void ReplayUnconfirmedCleanupFailure()
    {
        Exception? failure;
        lock (_gateStateLock)
            failure = _unconfirmedCleanupFailure;

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private InvalidOperationException RecordUnconfirmedCleanupFailure(InvalidOperationException failure)
    {
        lock (_gateStateLock)
            return _unconfirmedCleanupFailure ??= failure;
    }

    /// <summary>
    /// 被中断加载的接管清理：加载续体随 Dispatcher 拆除被丢弃后，已创建但未提交的插件、
    /// 取消源与加载上下文不再有人清理。取消加载令牌与请求卸载 ALC 可跨线程安全执行；
    /// 停止与释放是 UI 亲和操作，所属 Dispatcher 已拆除后无法确认完成——
    /// 如实报告为未确认清理，不能把「没有可清理内容」当作成功。
    /// 若加载失败后回滚仍在推进，由回滚完成清理，这里只等它的结论，不重复取消/卸载。
    /// </summary>
    private async Task<InvalidOperationException?> CleanUpAbandonedLoadAsync(
        PendingLoadState state, Task<InvalidOperationException?>? rollbackConclusion)
    {
        if (rollbackConclusion is not null)
        {
            // 回滚在线程池上继续推进（其 UI 亲和操作已由拆除看门狗放弃）：
            // 由它清理资源并通过信号发布结论，这里只等结果，不重复取消/卸载。
            return await rollbackConclusion.ConfigureAwait(false);
        }

        if (state.Plugin is null
            && state.ViewHandle is null
            && state.Cancellation is null
            && state.LoadContext is null)
        {
            // 没有可接管的资源（此前的回滚已把待定资源收走）：结论只能来自已记录的清理失败，
            // 不能把「无资源可清理」报告成成功。
            lock (_gateStateLock)
                return _unconfirmedCleanupFailure;
        }

        var errors = new List<Exception>();
        TryCancel(state.Cancellation, errors);
        if (state.Plugin is not null)
            errors.Add(new InvalidOperationException(
                "Legacy 插件在加载被中断前已创建：停止与释放是 UI 亲和操作，所属 Dispatcher 已拆除后无法确认完成。"));
        if (state.ViewHandle is not null)
            errors.Add(new InvalidOperationException(
                "Legacy 插件视图句柄在加载被中断前已创建：所属 Dispatcher 已拆除后无法确认清理完成。"));
        TryAction(state.Cancellation is null ? null : state.Cancellation.Dispose, errors);
        TryAction(state.LoadContext is null ? null : state.LoadContext.Unload, errors);

        if (errors.Count == 0)
            return null;

        WriteDiagnostics("Legacy 白板插件加载被 Dispatcher 拆除中断，加载中资源未能全部清理。", errors);
        var failure = new InvalidOperationException(
            "Legacy 白板插件加载被 Dispatcher 拆除中断，加载中资源未确认清理。",
            new AggregateException(errors));
        RecordUnconfirmedCleanupFailure(failure);
        return failure;
    }

    /// <summary>锁内取走待定加载资源；调用方在 <see cref="_gateStateLock"/> 内持有派生状态。</summary>
    private PendingLoadState TakePendingLoadStateLocked()
    {
        var state = new PendingLoadState(
            _pendingPlugin, _pendingViewHandle, _pendingCancellation, _pendingLoadContext);
        _pendingPlugin = null;
        _pendingViewHandle = null;
        _pendingCancellation = null;
        _pendingLoadContext = null;
        return state;
    }

    private void ClearPendingLoadState()
    {
        lock (_gateStateLock)
            TakePendingLoadStateLocked();
    }

    internal void VerifyAlcUnloaded()
    {
        if (_weakLoadContext is null)
            return;

        for (var i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (!_weakLoadContext.TryGetTarget(out _))
            {
                _weakLoadContext = null;
                return;
            }
        }

        System.Diagnostics.Debug.WriteLine(
            "[LegacyCompatibility] Collectible ALC is still pending collection after unload.");
    }

    /// <summary>
    /// 首选在所属 Dispatcher 上调用 <see cref="UnloadAsync"/> 完成视图脱离与插件卸载；
    /// 应用退出等 Dispatcher 已无法派发的场景下，这里尽力释放非 UI 资源
    /// （停插件、释放视图句柄与 ALC），其余线程的视图脱离与句柄清理改为派发到 Dispatcher 执行。
    /// 未能完成的清理以异常暴露，不能被当作卸载成功。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // 与卸载共用拆除观察：加载续体被丢弃后门闩不会释放，但加载也未提交状态，
        // 释放路径不得因此永久等待（否则 DI 释放整条链路挂死）。
        var entry = await EnterLifecycleGateAsync(default, claimInterruptedLoad: true).ConfigureAwait(false);
        if (!entry.Acquired)
        {
            await AwaitAbandonedLoadTakeoverAsync(entry.Takeover).ConfigureAwait(false);
            return;
        }

        MarkGateHeld(GateHolder.Unload, loadRound: null);
        try
        {
            if (!IsLoaded)
            {
                // 上一次清理未确认完成时状态已清空：释放必须重放同一失败，不能报告成清理成功。
                ReplayUnconfirmedCleanupFailure();
                return;
            }

            var pluginHost = _pluginHost
                ?? throw new InvalidOperationException("Legacy 白板插件缺少内容槽状态。");

            var dispatcher = pluginHost.Dispatcher;
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && dispatcher.CheckAccess())
            {
                throw new InvalidOperationException(
                    "释放 LegacyWhiteboardPluginHost 前必须先调用 UnloadAsync。");
            }

            var cleanupErrors = await TakeStateAndCleanUpAsync(pluginHost).ConfigureAwait(false);
            if (cleanupErrors.Count > 0)
            {
                var failure = new InvalidOperationException("Legacy 白板插件释放未能完成清理，请查看应用诊断。");
                RecordUnconfirmedCleanupFailure(failure);
                WriteDiagnostics("Legacy 白板插件在释放路径上未能完成清理。", cleanupErrors);
                throw failure;
            }
        }
        finally
        {
            ReleaseGate();
        }
    }

    private async Task LoadCoreAsync(
        string pluginAssemblyPath,
        ContentControl pluginHost,
        IPluginMessageBus messageBus,
        IHostCapabilities hostCapabilities,
        CancellationToken cancellationToken)
    {
        var fullPath = ValidatePluginAssemblyPath(pluginAssemblyPath);
        var loadContext = new LegacyWhiteboardPluginLoadContext(fullPath);
        _weakLoadContext = new WeakReference<AssemblyLoadContext>(loadContext);
        _pendingLoadContext = loadContext;

        IWhiteboardWpfPlugin? plugin = null;
        IPluginViewHandle? viewHandle = null;
        object? view = null;
        CancellationTokenSource? lifecycleCancellation = null;
        var attached = false;

        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(fullPath);
            plugin = CreatePlugin(assembly);
            _pendingPlugin = plugin;
            lifecycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _pendingCancellation = lifecycleCancellation;

            await plugin.InitializeAsync(messageBus, hostCapabilities, lifecycleCancellation.Token);
            viewHandle = plugin.CreateView();
            _pendingViewHandle = viewHandle;
            // View 属性只在所属 Dispatcher 上读取一次：清理路径不得再次询问插件的视图。
            view = viewHandle.View;
            await plugin.StartAsync(lifecycleCancellation.Token);

            pluginHost.Content = view;
            attached = true;
            CommitActiveState(pluginHost, plugin, viewHandle, view, lifecycleCancellation, loadContext);
        }
        catch (Exception loadException)
        {
            TaskCompletionSource<InvalidOperationException?>? rollbackConclusion = null;
            lock (_gateStateLock)
            {
                if (_abandonedLoadCleanup is null)
                {
                    // 回滚从这里起可能在线程池上继续推进：先在锁内把待定资源移交给回滚，
                    // 退出路径不得再把它们当作「无人清理的加载」而重复取消/卸载同一批资源。
                    rollbackConclusion = new TaskCompletionSource<InvalidOperationException?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _loadRollbackCleanup = rollbackConclusion.Task;
                    TakePendingLoadStateLocked();
                }
            }

            if (rollbackConclusion is null)
            {
                // 退出接管已认领这批资源：由接管路径完成清理并报告结论，这里不重复清理。
                throw CreateLifecycleException("Legacy 白板插件加载失败。", loadException, []);
            }

            InvalidOperationException? cleanupFailure = null;
            IReadOnlyCollection<Exception> rollbackErrors = [];
            try
            {
                rollbackErrors = await CleanupAsync(
                    pluginHost,
                    plugin,
                    viewHandle,
                    view,
                    lifecycleCancellation,
                    loadContext,
                    attached).ConfigureAwait(false);
                if (rollbackErrors.Count > 0)
                {
                    // 回滚未能确认完成且加载失败可能无人观察：先记录结论再唤醒等待方，
                    // 接管路径经信号拿到的是同一实例。对外消息保持通用，具体失败
                    // （停止/视图清理/ALC 卸载）作为内部异常附加，供诊断定位。
                    cleanupFailure = RecordUnconfirmedCleanupFailure(new InvalidOperationException(
                        "Legacy 白板插件加载失败且清理未确认完成，请查看应用诊断。",
                        new AggregateException(rollbackErrors)));
                }
            }
            catch (Exception rollbackException)
            {
                cleanupFailure = RecordUnconfirmedCleanupFailure(new InvalidOperationException(
                    "Legacy 白板插件加载失败且清理未确认完成，请查看应用诊断。", rollbackException));
                throw;
            }
            finally
            {
                rollbackConclusion.TrySetResult(cleanupFailure);
                lock (_gateStateLock)
                {
                    // 信号只属于本次加载：回滚结束后清除，下一次加载的接管不得把它当成自己的回滚。
                    if (ReferenceEquals(_loadRollbackCleanup, rollbackConclusion.Task))
                        _loadRollbackCleanup = null;
                }
            }

            throw CreateLifecycleException("Legacy 白板插件加载失败。", loadException, rollbackErrors);
        }
        finally
        {
            // 提交成功时主状态已持有同一批资源；失败时清理已执行或已移交给回滚/接管。两种情况都不再由待定状态管理。
            ClearPendingLoadState();
        }
    }

    private async Task<List<Exception>> TakeStateAndCleanUpAsync(ContentControl pluginHost)
    {
        var plugin = _plugin;
        var viewHandle = _viewHandle;
        var view = _view;
        var lifecycleCancellation = _lifecycleCancellation;
        var loadContext = _loadContext;
        ClearState();

        return await CleanupAsync(
            pluginHost,
            plugin,
            viewHandle,
            view,
            lifecycleCancellation,
            loadContext,
            attached: true).ConfigureAwait(false);
    }

    private void CommitActiveState(
        ContentControl pluginHost,
        IWhiteboardWpfPlugin plugin,
        IPluginViewHandle viewHandle,
        object? view,
        CancellationTokenSource lifecycleCancellation,
        LegacyWhiteboardPluginLoadContext loadContext)
    {
        _pluginHost = pluginHost;
        _plugin = plugin;
        _viewHandle = viewHandle;
        _view = view;
        _lifecycleCancellation = lifecycleCancellation;
        _loadContext = loadContext;
        // 新插件已完整接管活动状态：上一次清理的未确认结论与中断接管/回滚标记不再适用。
        lock (_gateStateLock)
        {
            _unconfirmedCleanupFailure = null;
            _abandonedLoadCleanup = null;
            _loadRollbackCleanup = null;
        }
    }

    private static async Task<List<Exception>> CleanupAsync(
        ContentControl pluginHost,
        IWhiteboardWpfPlugin? plugin,
        IPluginViewHandle? viewHandle,
        object? view,
        CancellationTokenSource? lifecycleCancellation,
        LegacyWhiteboardPluginLoadContext? loadContext,
        bool attached)
    {
        var errors = new List<Exception>();

        if (attached)
            await DetachVisualTreeAsync(pluginHost, view, errors).ConfigureAwait(false);

        TryCancel(lifecycleCancellation, errors);
        // 插件的停止与释放与视图操作一样属于 UI 亲和工作：Dispatcher 存活时派发回所属 Dispatcher
        // 执行，拆除后改为后台尽力执行（非 UI 部分仍要释放）。
        var pluginStopped = true;
        if (plugin is not null)
            pluginStopped = await RunPluginOperationAsync(
                pluginHost, () => plugin.StopAsync(CancellationToken.None), errors, "legacy 插件停止")
                .ConfigureAwait(false);
        // 视图句柄的 Detach/Dispose 会直接修改 WPF 控件，必须与 Content 清空一样
        // 回到句柄所属 Dispatcher 执行；无法派发时记为清理失败，不能静默当作成功。
        if (viewHandle is not null)
            await InvokeOnDispatcherAsync(
                pluginHost, () => viewHandle.DetachAsync(CancellationToken.None), errors).ConfigureAwait(false);
        if (viewHandle is not null)
            await InvokeOnDispatcherAsync(pluginHost, viewHandle.DisposeAsync, errors).ConfigureAwait(false);
        // 停止未确认完成（Dispatcher 拆除后等待超时）时跳过插件释放：二者并发会同时
        // 操作插件状态；失败已由停止步骤记录，卸载/释放路径会以异常暴露。
        if (plugin is not null && pluginStopped)
            await RunPluginOperationAsync(
                pluginHost, () => plugin.DisposeAsync().AsTask(), errors, "legacy 插件释放").ConfigureAwait(false);

        TryAction(lifecycleCancellation is null ? null : lifecycleCancellation.Dispose, errors);
        TryAction(loadContext is null ? null : loadContext.Unload, errors);
        return errors;
    }

    /// <summary>
    /// Dispatcher 拆除观察的轮询间隔：清理期间 UI 亲和操作的续体随拆除被丢弃，
    /// 等待方必须能在不依赖 Dispatcher 的情况下结束并释放门闩。
    /// </summary>
    private static readonly TimeSpan DispatcherTeardownPollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Dispatcher 已拆除时插件停止/释放的有界等待：超时如实记为清理失败并跳过后续释放，
    /// 不把「等待超时」当作资源已经交出。
    /// </summary>
    private static readonly TimeSpan InflightPluginOperationTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 在所属 Dispatcher 上执行插件停止/释放。返回 true 表示操作已确认结束（成功或失败）。
    /// Dispatcher 在调用前已拆除时直接在线程池执行并等待完成：该分支不依赖 UI 续体，
    /// 不能套用「拆除即视为已清理」——否则后续插件释放会与仍在运行的停止并发。
    /// 派发执行的操作在等待期间发现 Dispatcher 完成拆除时放弃等待（记录为清理失败、
    /// 继续观察异常），返回 false；调用方据此跳过后续释放。同步抛错表示操作已经结束、
    /// 没有在途任务，按已确认结束处理（记录失败后仍尝试释放）。
    /// </summary>
    private static async Task<bool> RunPluginOperationAsync(
        ContentControl pluginHost, Func<Task> operation, ICollection<Exception> errors, string description)
    {
        var dispatcher = pluginHost.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            // 插件可能在返回 Task 前同步阻塞（旧版实现的停止流程），把调用本身也放进
            // 线程池任务，五秒上限才能覆盖同步阶段，而不是在调用线程上无限等待。
            var inline = Task.Run(operation);
            var completed = await Task.WhenAny(inline, Task.Delay(InflightPluginOperationTimeout))
                .ConfigureAwait(false) == inline;
            if (!completed)
            {
                errors.Add(new InvalidOperationException(
                    $"WPF Dispatcher 已拆除，{description}未在 {InflightPluginOperationTimeout.TotalSeconds:0} 秒内完成；" +
                    "跳过后续插件释放以避免并发清理。"));
                _ = inline.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
                return false;
            }

            try
            {
                await inline.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            return true;
        }

        Task pending;
        try
        {
            pending = dispatcher.CheckAccess()
                ? operation()
                : dispatcher.InvokeAsync(operation, DispatcherPriority.ApplicationIdle).Task.Unwrap();
        }
        catch (Exception ex)
        {
            // 同步抛错（插件在返回 Task 前失败，或派发本身被拒绝）：操作没有在途任务，
            // 已经结束。记录失败后仍允许后续释放——跳过释放只保留给「已派发但随
            // Dispatcher 拆除无法确认完成」的情形。
            errors.Add(ex);
            return true;
        }

        return await AwaitUiOperationAsync(pending, dispatcher, errors, description).ConfigureAwait(false);
    }

    /// <summary>
    /// 等待 UI 亲和操作，期间观察 Dispatcher 拆除：拆除后操作不可再确认完成，
    /// 记为清理失败并停止等待（任务异常继续被观察），调用方据此释放门闩并跳过后续释放。
    /// 返回 true 表示操作已确认结束（成功或失败）。
    /// </summary>
    private static async Task<bool> AwaitUiOperationAsync(
        Task operation, Dispatcher dispatcher, ICollection<Exception> errors, string description)
    {
        while (!operation.IsCompleted)
        {
            if (dispatcher.HasShutdownFinished)
            {
                errors.Add(new InvalidOperationException(
                    $"WPF Dispatcher 已结束，{description}未能确认完成。"));
                _ = operation.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
                return false;
            }

            await Task.Delay(DispatcherTeardownPollInterval).ConfigureAwait(false);
        }

        try
        {
            await operation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }

        return true;
    }

    /// <summary>
    /// Legacy 视图句柄的清理会直接修改 WPF 控件（断开 DataContext、释放子控件），
    /// 必须在其所属 Dispatcher 上执行；无法派发时记为清理失败，不能静默当作成功。
    /// </summary>
    private static async Task InvokeOnDispatcherAsync(
        ContentControl pluginHost,
        Func<Task> operation,
        ICollection<Exception> errors)
    {
        var dispatcher = pluginHost.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            errors.Add(new InvalidOperationException(
                "WPF Dispatcher 正在关闭，legacy 视图句柄清理无法执行。"));
            return;
        }

        Task pending;
        try
        {
            pending = dispatcher.CheckAccess()
                ? operation()
                : dispatcher.InvokeAsync(operation, DispatcherPriority.ApplicationIdle).Task.Unwrap();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
            return;
        }

        // 清理期间 Dispatcher 拆除时排队的操作会被取消、插件的 UI 续体也不会再被派发：
        // 放弃等待并记录为清理失败，门闩与后续非 UI 清理不得因此挂起。
        await AwaitUiOperationAsync(pending, dispatcher, errors, "legacy 视图句柄清理").ConfigureAwait(false);
    }

    private static Task InvokeOnDispatcherAsync(
        ContentControl pluginHost,
        Func<ValueTask> operation,
        ICollection<Exception> errors)
        => InvokeOnDispatcherAsync(pluginHost, () => operation().AsTask(), errors);

    private static async Task DetachVisualTreeAsync(
        ContentControl pluginHost,
        object? view,
        ICollection<Exception> errors)
    {
        var dispatcher = pluginHost.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            System.Diagnostics.Debug.WriteLine(
                "[LegacyCompatibility] WPF Dispatcher is shutting down; skipped legacy view detachment.");
            return;
        }

        try
        {
            // Content 的读取与修改都必须发生在控件所属 Dispatcher 上；
            // 等待期间 Dispatcher 拆除时放弃等待并记录失败，非 UI 清理继续。
            var detach = dispatcher.CheckAccess()
                ? RunDetachOnDispatcher()
                : dispatcher.InvokeAsync(DetachOnDispatcher, DispatcherPriority.ApplicationIdle).Task;
            await AwaitUiOperationAsync(detach, dispatcher, errors, "legacy 视图脱离").ConfigureAwait(false);

            if (dispatcher.HasShutdownFinished)
                return;

            var flush = dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle).Task;
            await AwaitUiOperationAsync(flush, dispatcher, errors, "legacy 视图脱离刷新").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }

        Task RunDetachOnDispatcher()
        {
            DetachOnDispatcher();
            return Task.CompletedTask;
        }

        void DetachOnDispatcher()
        {
            if (!ReferenceEquals(pluginHost.Content, view))
                return;

            pluginHost.Content = null;
            pluginHost.UpdateLayout();
        }
    }

    private void ClearState()
    {
        _pluginHost = null;
        _plugin = null;
        _viewHandle = null;
        _view = null;
        _lifecycleCancellation = null;
        _loadContext = null;
    }

    private static string ValidatePluginAssemblyPath(string pluginAssemblyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginAssemblyPath);
        if (!Path.IsPathFullyQualified(pluginAssemblyPath))
            throw new ArgumentException("legacy plugin 路径必须是绝对路径。", nameof(pluginAssemblyPath));

        var fullPath = Path.GetFullPath(pluginAssemblyPath);
        if (!string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("legacy plugin 路径必须指向 .dll 文件。", nameof(pluginAssemblyPath));
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("未找到 legacy plugin DLL。", fullPath);

        _ = AssemblyName.GetAssemblyName(fullPath);
        return fullPath;
    }

    private static IWhiteboardWpfPlugin CreatePlugin(Assembly assembly)
    {
        var pluginTypes = assembly.GetExportedTypes()
            .Where(type => !type.IsAbstract && typeof(IWhiteboardWpfPlugin).IsAssignableFrom(type))
            .Take(2)
            .ToArray();

        return pluginTypes.Length switch
        {
            1 => (IWhiteboardWpfPlugin)(Activator.CreateInstance(pluginTypes[0])
                ?? throw new InvalidOperationException($"无法创建 legacy plugin '{pluginTypes[0].FullName}'.")),
            0 => throw new InvalidOperationException(
                $"程序集 '{assembly.GetName().Name}' 未导出 IWhiteboardWpfPlugin 实现。"),
            _ => throw new InvalidOperationException(
                $"程序集 '{assembly.GetName().Name}' 导出了多个 IWhiteboardWpfPlugin 实现。"),
        };
    }

    private static void EnsureDispatcherCanHostView(Dispatcher dispatcher)
    {
        EnsureDispatcherAccess(dispatcher);
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            throw new InvalidOperationException("WPF Dispatcher 正在关闭，不能加载 legacy plugin 视图。");
    }

    private static void EnsureDispatcherAccess(Dispatcher dispatcher)
    {
        if (!dispatcher.CheckAccess())
            throw new InvalidOperationException("Legacy plugin 视图生命周期必须在其所属 WPF Dispatcher 上执行。");
    }

    private static void TryCancel(CancellationTokenSource? cancellation, ICollection<Exception> errors)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static void TryAction(Action? action, ICollection<Exception> errors)
    {
        try
        {
            action?.Invoke();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static Exception CreateLifecycleException(
        string message,
        Exception cause,
        IReadOnlyCollection<Exception> cleanupErrors)
    {
        System.Diagnostics.Debug.WriteLine($"[LegacyCompatibility] {message} {cause}");
        WriteDiagnostics(message, cleanupErrors);
        return new InvalidOperationException($"{message}请查看应用诊断。");
    }

    private static void WriteDiagnostics(string message, IEnumerable<Exception> errors)
    {
        foreach (var error in errors)
            System.Diagnostics.Debug.WriteLine($"[LegacyCompatibility] {message} {error}");
    }
}
