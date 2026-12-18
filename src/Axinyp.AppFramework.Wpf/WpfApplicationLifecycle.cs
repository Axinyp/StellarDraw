using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Diagnostics;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Wpf.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Axinyp.AppFramework.Wpf;

/// <summary>
/// WPF <see cref="Application"/> 与模块化宿主的启停编排。
/// <para>
/// WPF 的 <c>OnStartup</c>/<c>OnExit</c> 都是同步契约：<c>async void</c> 覆写在第一个
/// <c>await</c> 处即向框架返回，异常会逃逸成 Dispatcher 未处理异常，退出路径的异步续体
/// 可能在进程结束前被截断。本类型把这两个已知陷阱封装为一次调用：
/// </para>
/// <list type="bullet">
/// <item>启动失败：记录 Critical 日志、尽力停止并释放宿主、按配置提示用户，然后以退出码 -1 关闭，不重抛；</item>
/// <item>启动完成前的退出请求（程序化退出、关闭最后一个窗口）：Exit 处理器先于任何异步等待订阅；
/// 宿主已创建时在后台完成停止与释放（不依赖 Dispatcher 继续派发），启动路径若能继续执行则由二者
/// 通过共享清理任务只执行一次；</item>
/// <item>协调停机：首次窗口关闭请求先取消，异步完成「业务收尾 → 宿主停止 → 释放」后再真正关闭；
/// 停机失败保持窗口打开并提示，下一次关闭请求强制退出；</item>
/// <item><see cref="Application.Exit"/> 兜底释放宿主，防止任何绕过协调停机的退出路径泄漏容器。</item>
/// </list>
/// 消费方在 <c>OnStartup</c> 中调用 <see cref="RunAsync"/> 即可，无需再覆写 <c>OnExit</c>。
/// <c>RunAsync</c> 承诺不抛出异常，因此从 <c>async void OnStartup</c> 调用是安全的。
/// </summary>
public static class WpfApplicationLifecycle
{
    // 启动阶段的异步链标记：启动回调内经 ShutdownAsync 等待门闩会与 RunAsync 互锁
    // （RunAsync 需要该回调返回才能注册协调器），必须在等待前显式拒绝。
    internal static readonly AsyncLocal<bool> StartupActive = new();

    // 协调器与启动门闩按 Application 弱关联：Application.Exit 之后 WPF 会清空
    // Application.Properties，停机结论（超时/释放失败）不能因此丢失——
    // 退出后的 ShutdownAsync 仍必须重放同一结论，而不是按「从未启动」静默成功。
    private static readonly ConditionalWeakTable<Application, ApplicationShutdownState> ShutdownStates = new();

    private sealed class ApplicationShutdownState(ApplicationStartupGate gate)
    {
        private CoordinatedShutdown? _coordinator;

        public ApplicationStartupGate Gate { get; } = gate;

        public CoordinatedShutdown? Coordinator
        {
            get => Volatile.Read(ref _coordinator);
            set => Volatile.Write(ref _coordinator, value);
        }
    }

    /// <summary>构建、启动宿主并显示 Shell；失败与停机路径均已按上述策略处理。</summary>
    public static async Task RunAsync(Application application, WpfApplicationLifecycleOptions options)
        => await RunAsyncCore(application, options, new StartupExitSignal());

    /// <summary>测试入口：允许注入启动退出信号，在不触发 <see cref="Application.Exit"/> 的前提下驱动退出请求。</summary>
    internal static async Task RunAsyncCore(
        Application application, WpfApplicationLifecycleOptions options, StartupExitSignal exitDuringStartup)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(exitDuringStartup);

        IHost? host = null;
        ApplicationStartupGate? startupGate = null;
        // 发布后的清理所有权归协调器：启动失败分支不得在协调器已注册时再次停止/释放宿主。
        CoordinatedShutdown? coordinator = null;
        ExitEventHandler? exitDuringStartupHandler = null;
        EventHandler? flushCleanupOnProcessExit = null;
        var previousStartup = StartupActive.Value;
        StartupActive.Value = true;
        try
        {
            // 登记先于首次异步等待：宿主启动后、协调器注册前的退出请求必须等待启动结果，
            // 不能因为查不到协调器就报告清理成功。
            // 同时替换上一次启动残留的状态（共享 Application 的测试宿主会保留它），
            // 避免启动期间的退出请求落到旧协调器上。
            startupGate = new ApplicationStartupGate();
            var shutdownState = new ApplicationShutdownState(startupGate);
            ShutdownStates.AddOrUpdate(application, shutdownState);

            // 退出兜底必须先于任何异步等待订阅：协调器要等宿主启动与 Shell 创建之后才能构造，
            // 这期间 Application.Exit（程序化退出、关闭最后一个窗口）没有任何处理器——
            // 宿主不会被清理，等待启动门闩的 ShutdownAsync 调用方也会永久挂起。
            // 协调器发布后由它的 Exit 处理器接管清理（见下方订阅顺序）。
            // 处理器不依赖启动续体：Dispatcher 结束后续体不会被推进，清理改为后台交接。
            var gate = startupGate;
            exitDuringStartupHandler = (_, _) => HandleExitDuringStartup(
                gate, exitDuringStartup, () => host, application.Dispatcher, options.ForceExitTimeout);
            application.Exit += exitDuringStartupHandler;
            // 最后兜底：退出路径的同步等待是有限的，而从启动调用栈内重入的退出无法等到
            // 被阻塞的 UI 续体。进程终止前 ProcessExit 同步执行，这里再等一次共享清理任务，
            // 保证 StopAsync/DisposeAsync 仍有执行机会，不会因进程先退出而被跳过。
            flushCleanupOnProcessExit = (_, _) =>
                exitDuringStartup.FlushCleanupOnProcessExit(options.ForceExitTimeout);
            AppDomain.CurrentDomain.ProcessExit += flushCleanupOnProcessExit;

            ValidateOptions(options);
            // 容器构建留在调用线程（通常是 UI 线程）；宿主启动移入线程池：
            // 启动若捕获 UI 上下文，续体要等 Dispatcher 派发；而真实应用退出会把 Exit 回调
            // 同步阻塞在 Dispatcher 线程上，启动任务可能永远不完成，清理便等不到它结束。
            host = options.HostFactory();
            // 工厂内可能运行嵌套消息循环（例如模态窗口）：期间到达的 Exit 看到的宿主仍为 null，
            // 只发布了未确认结论、没有登记清理。宿主现已创建，不能继续启动——退出发生后
            // 排回 Dispatcher 的启动续体会被丢弃，ProcessExit 也没有共享清理任务可等；
            // 立即按退出请求走启动失败清理（不启动宿主，由线程池上的共享任务停止与释放，
            // 从未启动的宿主停止是安全的）。
            ThrowIfExitRequestedDuringStartup(exitDuringStartup);
            // 启动令牌由退出兜底在放弃孤儿启动工作时取消：启动服务显式派发到 UI 并等待
            // 已丢失的续体时，协作取消是唯一能让启动真正结束的路径。
            var hostStart = Task.Run(() => host.StartModularHostAsync(exitDuringStartup.StartupCancellationToken));
            // 宿主启动登记为「不依赖 Dispatcher」：Dispatcher 存活时必须等它真正结束，
            // 才能停止与释放宿主（否则会与仍在启动的服务并发）；Dispatcher 结束后只在
            // 宽限期内继续等待（见 StartupExitSignal.WaitStartupIdleOrDispatcherShutdownAsync）。
            exitDuringStartup.TrackStartupWork(hostStart);
            await hostStart;
            // 启动期间已有退出请求：Dispatcher 可能随时结束，续体不再被推进。
            // 立即转入失败清理路径（停止并释放宿主），不再构造 Shell 与协调器。
            ThrowIfExitRequestedDuringStartup(exitDuringStartup);

            var shellWork = options.ShellFactory(host);
            // Shell 创建可能依赖 UI 续体（Dispatcher 结束即永远不会完成），
            // 与宿主启动任务分开登记：清理只在 Dispatcher 存活时等待它。
            exitDuringStartup.TrackUiStartupWork(shellWork);
            var shell = await shellWork;
            ThrowIfExitRequestedDuringStartup(exitDuringStartup);
            // 没有窗口就没有关窗处理器，协调器无法发布、清理所有权也无法移交：
            // 按启动失败处理，不能把它当作「已移交清理」而漏掉宿主清理。
            if (shell is null)
                throw new InvalidOperationException("ShellFactory 返回了 null：无法创建主营窗口与协调停机处理器。");
            application.MainWindow = shell;

            // 所有权移交以门闩认领为准，而不是对象构造：自定义日志工厂可能在解析/创建时
            // 泵消息并重入退出请求，因此日志与协调器构造放在最后一次退出检查之前；
            // 检查之后只做订阅与认领，不再运行自定义代码。
            // 自定义 IHost 的容器可能根本不提供 IEnumerable<T>；没有注册守卫时保持原行为。
            var guards = host.Services.GetService<IEnumerable<IApplicationCloseGuard>>()?.ToArray();
            var monitor = options.EnableGlobalExceptionHandling
                ? new WpfExceptionMonitor(application.Dispatcher,
                    host.Services.GetRequiredService<IApplicationExceptionReporter>())
                : null;
            var created = new CoordinatedShutdown(GetLogger(host), host, shell, options, guards, monitor);
            ThrowIfExitRequestedDuringStartup(exitDuringStartup);

            try
            {
                monitor?.Attach();
                shell.Closing += created.OnShellClosing;
                application.Exit += created.OnApplicationExit;
                // 认领失败说明退出兜底已接管清理：协调器不得发布，否则退出后的
                // ShutdownAsync 会绕开已发布的结论，与兜底并发停止同一宿主。
                if (!startupGate.TryRegister(created))
                    throw new OperationCanceledException(
                        "应用在协调器发布前收到退出请求，启动清理已由退出兜底接管。");
                shutdownState.Coordinator = created;
            }
            catch
            {
                monitor?.Dispose();
                shutdownState.Coordinator = null;
                application.Exit -= created.OnApplicationExit;
                shell.Closing -= created.OnShellClosing;
                throw;
            }

            application.Exit -= exitDuringStartupHandler;
            exitDuringStartupHandler = null;
            // 清理所有权已移交协调器：启动期兜底不再需要进程终止前的同步等待。
            AppDomain.CurrentDomain.ProcessExit -= flushCleanupOnProcessExit;
            flushCleanupOnProcessExit = null;
            coordinator = created;

            // 启动已完结（协调器持有清理所有权）：退出兜底的后台清理不再需要等待。
            exitDuringStartup.MarkStartupSettled();

            if (options.AfterShellShownAsync is not null)
                await RunPostStartupAsync(host, shell, options);
        }
        catch (Exception exception)
        {
            if (coordinator is not null)
            {
                // 协调器已发布：关窗、可控退出与 Exit 兜底已接管清理。
                // 若在此再停止并释放宿主，会与那些路径并发释放同一个宿主。
                LogSafe(GetLogger(host), LogLevel.Error, WpfHostingEventIds.ApplicationPostStartupFailed,
                    exception, "Shell 显示后发生未处理异常；清理交由协调停机路径。");
                return;
            }

            // 启动工作已因异常结束：放行退出兜底的后台清理（等它之后才停止/释放）。
            exitDuringStartup.MarkStartupSettled();

            Exception? cleanupFailure = null;
            var cleanupScheduled = false;
            try
            {
                var logger = GetLogger(host);
                // 退出请求是用户/宿主程序的意图，不是启动故障：按停机事件记录，
                // 不进入启动失败的 Critical 通道（消费方常把该事件接到错误上报）。
                if (exitDuringStartup.Requested)
                {
                    LogSafe(logger, LogLevel.Information, WpfHostingEventIds.ApplicationShutdownStarting, exception,
                        "应用在启动完成前收到退出请求，停止启动并清理宿主。");
                }
                else
                {
                    LogSafe(logger, LogLevel.Critical, WpfHostingEventIds.ApplicationStartupFailed, exception,
                        "WPF 应用宿主启动失败。");
                }

                // 清理任务为启动路径与退出兜底共享，并由任务自身发布门闩结论：
                // 本续体或 Dispatcher 结束时，等待方仍能拿到结论。
                if (host is not null)
                {
                    cleanupScheduled = true;
                    await exitDuringStartup.ScheduleCleanupAsync(startupGate!,
                        () => CleanupStartupHostAsync(
                            exitDuringStartup, host, application.Dispatcher, UiStartupGrace));
                }
            }
            catch (Exception cleanupException)
            {
                // 清理任务自身未能创建（异常已在任务内捕获并发布）；这里只防止异常逃逸启动路径。
                cleanupFailure = cleanupException;
            }
            finally
            {
                // 没有宿主可清理（或清理任务未能创建）时由这里兜底发布门闩结论：
                // 日志或清理异常都不得让等待的退出请求永远挂起；释放失败随结果发布，
                // 等待方必须能区分「已释放」与「释放失败」。
                if (!cleanupScheduled)
                    startupGate?.FailWithoutCoordinator(cleanupFailure);
            }

            // 启动完成前已收到退出请求：Exit 事件本身正在关闭应用，
            // 不再弹「启动失败」提示、也不重复发起一次退出调用。
            if (exitDuringStartup.Requested)
                return;

            if (options.ShowFailureDialogs)
                MessageBox.Show(options.StartupFailureMessage, options.FailureCaption,
                    MessageBoxButton.OK, MessageBoxImage.Error);

            (options.ShutdownAction ?? application.Shutdown)(-1);
        }
        finally
        {
            // 终结兜底：任何分支结束后启动工作都不再推进，后台清理不应继续等待。
            exitDuringStartup.MarkStartupSettled();
            // 协调器未完成注册时移除早退处理器：共享 Application（测试宿主）之后仍会被复用。
            if (exitDuringStartupHandler is not null)
                application.Exit -= exitDuringStartupHandler;
            if (flushCleanupOnProcessExit is not null)
                AppDomain.CurrentDomain.ProcessExit -= flushCleanupOnProcessExit;
            StartupActive.Value = previousStartup;
        }
    }

    /// <summary>
    /// 启动完成前的退出兜底。宿主已创建时在后台交接清理（不依赖启动续体与 Dispatcher）：
    /// Dispatcher 一旦结束，回到 UI 线程的续体被丢弃，启动路径的停止与释放就永远不会执行。
    /// 清理任务先等宿主启动任务结束（不与仍在启动的服务并发），因此启动回调内部触发的退出
    /// 也可以安全交接。
    /// 回调里看到的 <see cref="StartupActive"/> 是执行上下文来源，不代表仍在启动调用栈上：
    /// 排队派发的退出回调同样携带它。因此这里不再按该标记跳过同步等待——立即返回会让
    /// 进程在 StopAsync/DisposeAsync 之前退出；Exit 内的同步等待会泵消息，
    /// 启动与收尾都必须在额度内继续等待，只有 Dispatcher 开始/完成拆除后
    /// 启动工作（UI 分区与显式派发 UI 的「不依赖 Dispatcher」任务）才按孤儿放弃
    /// （见 <see cref="StartupExitSignal"/>）。
    /// 真正的同步重入（退出由启动失败路径的 <c>ShutdownAction</c> 在启动栈内触发）无法在
    /// 额度内完成清理：等待到期后进程退出前由 ProcessExit 兜底再推进一次。
    /// </summary>
    internal static void HandleExitDuringStartup(
        ApplicationStartupGate gate, StartupExitSignal signal, Func<IHost?> hostAccessor,
        Dispatcher dispatcher, TimeSpan budget)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        signal.MarkRequested();

        var host = hostAccessor();
        if (host is null)
        {
            // 宿主尚未创建：启动路径若继续推进会由它登记清理；
            // 这里只发布未确认结论兜底（首个结论生效，迟到的结论不会覆盖它）。
            gate.FailWithoutCoordinator(UnconfirmedCleanupTimeout());
            return;
        }

        // 后台清理等启动工作结束后才停止/释放：
        // 等待上限只约束 Exit 事件的阻塞时长，不取消启动任务，也不允许与启动逻辑并发清理；
        // Exit 期间由同步等待泵消息推进排队的 UI 续体，因此这里继续等 UI 启动分区。
        // 清理所有权只有一次认领机会：协调器已发布或另一次退出请求已认领时，
        // 清理与退出等待由所有者负责，不能再启动第二个清理。
        if (!gate.TryClaimExitFallback())
            return;

        var cleanup = signal.ScheduleCleanupAsync(gate,
            () => CleanupStartupHostAsync(signal, host, dispatcher, StartupOrphanGrace(budget)));

        var completed = false;
        try
        {
            // Task.Wait(TimeSpan) 只接受 int.MaxValue 毫秒；配置允许更大的 ForceExitTimeout，
            // 超出部分在此截断，绝不把配置值直接当作同步等待上限。
            // 等待期间泵消息：Exit 已阻塞 Dispatcher，宿主启动等排队到 Dispatcher 的续体
            // 只能靠嵌套消息泵推进，否则清理等到上限也不会开始。
            completed = DispatcherSynchronousWait.Wait(cleanup, ClampSynchronousWait(budget));
        }
        catch (AggregateException)
        {
            // 清理异常已随门闩结论发布（见 StartupExitSignal.RunCleanupAsync）。
            completed = true;
        }

        // 等待上限内没有结论（启动工作或释放耗时过长）：发布未确认结论，
        // 清理继续在后台进行，等待方不会永久挂起。
        if (!completed && !gate.Registration.IsCompleted)
            gate.FailWithoutCoordinator(UnconfirmedCleanupTimeout());
    }

    /// <summary>同步等待上限：夹在 <see cref="Task.Wait(TimeSpan)"/> 可表示的范围内。</summary>
    private static TimeSpan ClampSynchronousWait(TimeSpan budget)
    {
        if (budget > MaxSynchronousWait) return MaxSynchronousWait;
        return budget > TimeSpan.Zero ? budget : TimeSpan.Zero;
    }

    private static readonly TimeSpan MaxSynchronousWait = TimeSpan.FromMilliseconds(int.MaxValue);

    private static TimeoutException UnconfirmedCleanupTimeout()
        => new("应用在启动完成前退出，宿主的停止与释放未能确认。");

    /// <summary>
    /// 启动退出的后台清理：等启动工作真正结束后再停止与释放宿主。
    /// Dispatcher 存活时登记为不依赖 Dispatcher 的启动工作（宿主启动）必须等完；Dispatcher 结束后
    /// 全部在途启动工作（含显式等待 UI 续体的宿主启动）只再等宽限期，随后取消启动令牌
    /// 并按孤儿放弃，避免退出预算被耗尽后清理尚未开始。
    /// 清理任务由启动路径与退出兜底共享，任务自身发布门闩结论——任何一条路径的续体被丢弃，
    /// 等待方都能拿到结论。
    /// </summary>
    private static async Task<Exception?> CleanupStartupHostAsync(
        StartupExitSignal signal, IHost host, Dispatcher dispatcher, TimeSpan uiStartupGrace)
    {
        await signal.WaitStartupIdleOrDispatcherShutdownAsync(dispatcher, uiStartupGrace).ConfigureAwait(false);
        return await StopAndDisposeAfterStartupFailureAsync(host, GetLogger(host)).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatcher 结束后等待 UI 启动任务（Shell 创建）后台阶段的宽限期：
    /// 工厂可能在返回前用后台线程访问宿主，立即释放容器会与其并发；
    /// 宽限期只做有界等待，孤儿任务（UI 续体被丢弃）到点后照样放弃，不挂住清理。
    /// </summary>
    private static readonly TimeSpan UiStartupGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 退出触发的启动清理所用的孤儿宽限：宽限不得吃掉退出预算。
    /// <c>ProcessExit</c> 兜底只再等一个 <see cref="WpfApplicationLifecycleOptions.ForceExitTimeout"/>，
    /// 宽限若与之等长（或更长），宿主可能在 <c>StopAsync</c>/<c>DisposeAsync</c> 开始前
    /// 就随进程退出。宽限始终最多占预算的一半（并受默认宽限封顶），
    /// 预算恰好等于默认宽限时同样给停止与释放留出时间。
    /// </summary>
    private static TimeSpan StartupOrphanGrace(TimeSpan exitBudget)
    {
        if (exitBudget <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var half = TimeSpan.FromTicks(exitBudget.Ticks / 2);
        return half < UiStartupGrace ? half : UiStartupGrace;
    }

    /// <summary>启动尚未发布协调器时收到退出请求：按启动失败处理，由清理路径停止并释放宿主。</summary>
    private static void ThrowIfExitRequestedDuringStartup(StartupExitSignal signal)
    {
        if (!signal.Requested) return;

        throw new OperationCanceledException("应用在启动完成前收到退出请求，停止启动并清理宿主。");
    }

    /// <summary>启动期间的退出请求标记：Exit 处理器与启动续体可能在不同线程上观察它。</summary>
    internal sealed class StartupExitSignal
    {
        private int _requested;
        private readonly CancellationTokenSource _startupCancellation = new();
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _cleanupGate = new();
        private readonly List<Task> _startupWork = [];
        private readonly List<Task> _uiStartupWork = [];
        private Task<Exception?>? _cleanup;

        public bool Requested => Volatile.Read(ref _requested) != 0;

        /// <summary>
        /// 启动令牌：退出兜底放弃孤儿启动工作（Dispatcher 已拆除且宽限已过）时取消，
        /// 启动服务显式派发到 UI 的协作等待可以据此结束。
        /// </summary>
        public CancellationToken StartupCancellationToken => _startupCancellation.Token;

        /// <summary>
        /// 启动工作（宿主启动、Shell 创建与协调器注册/失败判定）已全部结束。
        /// 退出兜底的后台清理必须等它之后才停止或释放宿主：等待上限不取消启动任务，
        /// 与仍在启动的宿主并发清理会访问半启动的服务。
        /// 续体被 Dispatcher 丢弃时该信号不会完成；后台清理改以 Dispatcher 已结束作为
        /// 「启动不再推进」的证据继续清理，门闩结论也会由退出兜底按等待上限发布。
        /// </summary>
        public Task StartupSettled => _settled.Task;

        /// <summary>后台清理的结束信号：测试与诊断用，不参与停机结论。</summary>
        public TaskCompletionSource CleanupCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MarkRequested() => Interlocked.Exchange(ref _requested, 1);

        /// <summary>启动路径在全部启动工作结束后调用（成功、失败与终结路径都会走到）。</summary>
        public void MarkStartupSettled() => _settled.TrySetResult();

        /// <summary>
        /// 登记声明为不依赖 Dispatcher 的启动任务（宿主启动）：Dispatcher 存活时清理必须等它结束
        /// 才停止与释放宿主，不能与仍在启动的服务并发操作；Dispatcher 拆除后它也可能实际等待
        /// 已丢失的 UI 续体，只再等一个宽限期，随后取消启动令牌并按孤儿放弃。
        /// </summary>
        public void TrackStartupWork(Task work)
        {
            ArgumentNullException.ThrowIfNull(work);
            lock (_cleanupGate)
                _startupWork.Add(work);
        }

        /// <summary>
        /// 登记可能依赖 Dispatcher 的启动任务（Shell 创建）：Dispatcher 结束后其 UI 续体被丢弃，
        /// 任务可能永远不会完成。清理在宽限期内继续等它（工厂可能仍有后台阶段在访问宿主），
        /// 宽限期过后才按孤儿放弃。
        /// </summary>
        public void TrackUiStartupWork(Task work)
        {
            ArgumentNullException.ThrowIfNull(work);
            lock (_cleanupGate)
                _uiStartupWork.Add(work);
        }

        /// <summary>
        /// 等启动真正结束：Dispatcher 存活时不依赖 Dispatcher 的启动任务（宿主启动）必须全部完成，
        /// 且（DI 或 UI 启动任务）全部完成并发布了 <see cref="StartupSettled"/>。
        /// Dispatcher 已结束时 UI 续体不会再执行，但启动工作可能仍有后台阶段在访问宿主：
        /// 宽限期内继续等待（自然结束即安全交接），过后按孤儿放弃。
        /// 登记为「不依赖 Dispatcher」的启动任务也可能实际等待排回 UI 的续体：
        /// Dispatcher 结束后它在宽限期内仍不结束，就只能与 UI 分区一并放弃并取消启动令牌——
        /// 继续等待会让退出预算耗尽，<c>StopAsync</c>/<c>DisposeAsync</c> 连开始的机会都没有。
        /// Exit 只是同步阻塞 Dispatcher 线程，同步等待会泵消息推进 UI 续体：
        /// 此时与普通启动一样等待 UI 分区，不因退出而放宽。
        /// 循环重读任务列表：等待期间启动路径可能登记新任务（例如宿主启动后才创建 Shell）。
        /// </summary>
        public async Task WaitStartupIdleOrDispatcherShutdownAsync(Dispatcher dispatcher, TimeSpan uiStartupGrace)
        {
            ArgumentNullException.ThrowIfNull(dispatcher);

            long? shutdownObservedAt = null;
            while (true)
            {
                Task[] mandatory;
                Task[] uiBound;
                bool settled;
                lock (_cleanupGate)
                {
                    mandatory = _startupWork.Where(task => !task.IsCompleted).ToArray();
                    uiBound = _uiStartupWork.Where(task => !task.IsCompleted).ToArray();
                    settled = _settled.Task.IsCompleted;
                }

                var dispatcherFinished = dispatcher.HasShutdownFinished;
                if (!dispatcherFinished)
                {
                    shutdownObservedAt = null;
                }
                else
                {
                    // Dispatcher 结束后 UI 续体不再推进；但启动工作可能还有后台阶段
                    // 在访问宿主。宽限期内继续等它自然结束，超时后才按孤儿放弃。
                    shutdownObservedAt ??= Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(shutdownObservedAt.Value) >= uiStartupGrace)
                    {
                        AbandonOrphanedStartupWork(mandatory, uiBound);
                        uiBound = [];
                        mandatory = [];
                    }
                }

                // Dispatcher 已结束时启动路径的续体不会再发布 StartupSettled：
                // 以「不依赖 Dispatcher 的任务已完成」为清理依据。
                if (mandatory.Length == 0
                    && uiBound.Length == 0
                    && (settled || dispatcherFinished))
                    return;

                // 轮询结束标志而不是挂续体：任务可能永不完成，反复 Task.WhenAll
                // 会在挂起任务上积累等待续体。
                await Task.Delay(25).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Dispatcher 已拆除且宽限期已过：仍在途的启动工作按孤儿放弃。
        /// 先取消启动令牌（协作结束），再观察已失败任务的异常，避免它们成为未观察异常；
        /// 清理随后继续停止与释放宿主——放弃与半启动服务并发是这里的已知代价，
        /// 但比耗尽退出预算、什么都不清理更接近有界停机。
        /// </summary>
        private void AbandonOrphanedStartupWork(Task[] mandatory, Task[] uiBound)
        {
            // 取消回调由启动服务登记，可能同步阻塞（例如等待只有 StopAsync 才会发出的信号）：
            // 在清理任务里直接调用 Cancel() 会把停止与释放挡在回调后面。CancelAsync 把回调
            // 投递到线程池并立即返回；回调抛错经返回任务观察，不影响后续清理。
            var callbackCompletion = _startupCancellation.CancelAsync();
            _ = callbackCompletion.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            ObserveFaults(mandatory);
            ObserveFaults(uiBound);

            static void ObserveFaults(Task[] tasks)
            {
                foreach (var task in tasks)
                {
                    if (task.IsFaulted)
                        _ = task.Exception;
                }
            }
        }

        /// <summary>
        /// 进程终止前的最后兜底（<see cref="AppDomain.ProcessExit"/>）：退出回调的有界同步等待
        /// 到期后清理可能仍在线程池等待 Dispatcher 拆除（例如退出由启动栈内同步触发）。
        /// 这里在进程结束前再等一次共享清理任务，让 StopAsync/DisposeAsync 有机会真正执行；
        /// 清理任务自身不抛出（结论已发布到门闩），等待超时或异常都只让进程继续退出。
        /// </summary>
        public void FlushCleanupOnProcessExit(TimeSpan budget)
        {
            Task<Exception?>? cleanup;
            lock (_cleanupGate)
                cleanup = _cleanup;
            if (cleanup is null || cleanup.IsCompleted)
                return;

            try
            {
                cleanup.Wait(ClampSynchronousWait(budget));
            }
            catch (Exception)
            {
                // 等待超时或任务自身异常：清理结论已由任务发布，进程继续退出。
            }
        }

        /// <summary>
        /// 启动清理的唯一执行入口：启动路径与退出兜底共享同一任务，
        /// 由任务自身发布门闩结论——任何一条路径的续体或 Dispatcher 结束，等待方都能拿到结论。
        /// </summary>
        public Task<Exception?> ScheduleCleanupAsync(ApplicationStartupGate gate, Func<Task<Exception?>> cleanup)
        {
            lock (_cleanupGate)
                return _cleanup ??= RunCleanupAsync(gate, cleanup);
        }

        private async Task<Exception?> RunCleanupAsync(ApplicationStartupGate gate, Func<Task<Exception?>> cleanup)
        {
            Exception? failure;
            try
            {
                failure = await cleanup().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            try
            {
                gate.FailWithoutCoordinator(failure);
            }
            finally
            {
                CleanupCompleted.TrySetResult();
            }

            return failure;
        }
    }

    /// <summary>
    /// 由调用方在自行发起退出（如菜单“退出”或程序化关闭）时请求协调停机：
    /// 完成业务收尾、停止宿主并异步释放后才返回，调用方随后再执行 <see cref="Application.Shutdown()"/>。
    /// 这条路径能安全等待依赖 Dispatcher 的释放实现；<see cref="Application.Exit"/> 兜底只能有界等待。
    /// 后台线程调用会先调度到 UI Dispatcher；业务收尾、宿主停止与释放在线程池执行
    /// （见选项的线程契约：均不得依赖 UI 线程亲和）。
    /// 释放在线程池执行（见 <see cref="WpfApplicationLifecycleOptions"/> 的线程契约）。
    /// 强制关窗的期限先到时以 <see cref="TimeoutException"/> 返回，不会永久等待；
    /// 在停机/释放回调内重入调用会抛出 <see cref="InvalidOperationException"/>。
    /// 启动尚未完成时（协调器未注册）等待启动结果后再停机：启动失败则等待启动路径完成清理后返回，
    /// 启动路径的宿主释放失败则把该异常抛给等待方（清理未完成）；启动完成前收到退出请求时，
    /// 抛出启动门闩发布的超时异常（清理未确认）。
    /// 从启动回调内部等待会自锁，此时抛出 <see cref="InvalidOperationException"/>。
    /// 与关窗共享 UI 线程上的关闭守卫。拒绝、取消或守卫异常会取消本次停机，
    /// 调用方收到 <see cref="OperationCanceledException"/> 后不得继续执行 Application.Shutdown。
    /// 若应用未通过 <see cref="RunAsync"/> 启动，则直接返回。
    /// </summary>
    public static async Task ShutdownAsync(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        var state = ShutdownStates.TryGetValue(application, out var existing) ? existing : null;
        var coordinator = state?.Coordinator;
        if (coordinator is null)
        {
            if (state?.Gate is not ApplicationStartupGate gate)
                return;

            if (StartupActive.Value)
                throw new InvalidOperationException(
                    "应用启动尚未完成：不能在启动回调内调用 ShutdownAsync 等待启动本身。");

            var (startedCoordinator, cleanupFailure) = await gate.Registration.ConfigureAwait(false);
            if (cleanupFailure is not null)
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            if (startedCoordinator is null)
                return;

            coordinator = startedCoordinator;
        }

        // 同样不捕获 Dispatcher：调用方可能就在 UI 线程上，Dispatcher 结束后续体不可依赖。
        await RunOnUiDispatcherOrReplayAsync(application.Dispatcher, coordinator.ShutdownAsync)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 在 UI Dispatcher 上推进停机；Dispatcher 已经结束时直接在调用线程读取或重放停机结论。
    /// 已发布的结论（超时、释放失败或完成）不依赖 UI 线程：调度被取消时，
    /// 后台调用方仍应得到同一次停机的结论，不能只看到取消。
    /// </summary>
    internal static async Task RunOnUiDispatcherOrReplayAsync(Dispatcher dispatcher, Func<Task> shutdown)
    {
        if (dispatcher.CheckAccess())
        {
            // 不捕获 Dispatcher 上下文：停机完成前 Dispatcher 结束，回到 UI 的续体会被丢弃，
            // 协调器即使已在线程池发布结论，调用方手里的这个任务也不会完成。
            await shutdown().ConfigureAwait(false);
            return;
        }

        try
        {
            await dispatcher.InvokeAsync(shutdown).Task.Unwrap().ConfigureAwait(false);
        }
        catch (Exception exception) when (
            dispatcher.HasShutdownStarted
            && exception is TaskCanceledException or InvalidOperationException)
        {
            await shutdown().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 测试与诊断用：读取与 <paramref name="application"/> 关联的当前协调器。
    /// 状态存在弱引用表而非 <see cref="Application.Properties"/>：退出后 WPF 清空 Properties，
    /// 停机结论仍可读取。
    /// </summary>
    internal static CoordinatedShutdown? TryGetActiveCoordinator(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        return ShutdownStates.TryGetValue(application, out var state) ? state.Coordinator : null;
    }

    private static void ValidateOptions(WpfApplicationLifecycleOptions options)
    {
        // 上限对齐 Task.Delay 的可接受范围，避免强制退出时才因计时器参数非法而提前报告完成。
        var maxDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (options.ForceExitTimeout <= TimeSpan.Zero || options.ForceExitTimeout > maxDelay)
            throw new ArgumentOutOfRangeException(nameof(options.ForceExitTimeout), options.ForceExitTimeout,
                $"强制退出等待上限必须大于零且不超过 {maxDelay}。");
    }

    private static async Task RunPostStartupAsync(IHost host, Window shell, WpfApplicationLifecycleOptions options)
    {
        try
        {
            await options.AfterShellShownAsync!(host, shell);
        }
        catch (Exception exception)
        {
            // 日志提供程序可能同样不可用：日志失败不得把异常抛回启动路径，
            // 否则外层会把已发布协调器的应用误判为启动失败并再次清理宿主。
            LogSafe(GetLogger(host), LogLevel.Error, WpfHostingEventIds.ApplicationPostStartupFailed,
                exception, "Shell 显示后的后续初始化失败；应用继续运行。");
            if (options.ShowFailureDialogs)
                MessageBox.Show(options.StartupFailureMessage, options.FailureCaption,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 启动失败后停止并释放宿主；返回宿主释放失败的异常（停止失败或释放成功返回 null）。
    /// 停止与释放一并移出 UI 线程：模块 StopAsync 可能在首个挂起点前同步阻塞，
    /// 留在 UI 线程会冻结 Dispatcher，连失败提示与退出都无法进行。
    /// </summary>
    private static Task<Exception?> StopAndDisposeAfterStartupFailureAsync(IHost host, ILogger logger)
    {
        return Task.Run(async () =>
        {
            try
            {
                await host.StopModularHostAsync();
            }
            catch (Exception stopException)
            {
                LogSafe(logger, LogLevel.Error, WpfHostingEventIds.ApplicationStartupCleanupFailed, stopException,
                    "启动失败后的宿主停止清理失败。");
            }

            try
            {
                if (host is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync();
                else
                    host.Dispose();
                return (Exception?)null;
            }
            catch (Exception disposeException)
            {
                LogSafe(logger, LogLevel.Error, WpfHostingEventIds.ApplicationStartupCleanupFailed, disposeException,
                    "启动失败后的宿主释放失败。");
                return disposeException;
            }
        });
    }

    /// <summary>启动失败路径的日志提供程序可能已不可用：日志失败不得跳过清理或让启动门闩悬挂。</summary>
    private static void LogSafe(ILogger logger, LogLevel level, EventId eventId, Exception exception, string message)
    {
        try
        {
            logger.Log(level, eventId, exception, message);
        }
        catch (Exception)
        {
        }
    }

    private static ILogger GetLogger(IHost? host)
    {
        try
        {
            return host?.Services.GetService<ILoggerFactory>()
                       ?.CreateLogger(typeof(WpfApplicationLifecycle).FullName!)
                   ?? NullLogger.Instance;
        }
        catch (Exception)
        {
            // 宿主已部分释放或自定义日志工厂在解析/创建时抛错：回退到 NullLogger，
            // 启动失败清理不得因为取日志失败而跳过。
            return NullLogger.Instance;
        }
    }
}
