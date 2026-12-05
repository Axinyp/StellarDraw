using System.IO;
using System.Windows;
using System.Windows.Controls;
using WhiteBoard.Contracts.Plugin;
using WhiteBoard.Contracts.Wpf;

namespace WhiteBoard.Legacy.Compatibility.Tests;

/// <summary>
/// 由 Compatibility test assembly 作为 collectible artifact 加载的受控 plugin。
/// 它通过进程级测试环境仅记录生命周期事件和注入单一失败点，绝不模拟 legacy 领域行为。
/// </summary>
public sealed class LifecycleFixturePlugin : IWhiteboardWpfPlugin
{
    internal const string FailureStageEnvironmentVariable = "STELLARDRAW_COMPATIBILITY_FIXTURE_FAILURE";
    internal const string EventLogEnvironmentVariable = "STELLARDRAW_COMPATIBILITY_FIXTURE_EVENTS";
    internal const string PendingStopStage = "StopPending";
    internal const string PendingInitializeStage = "InitializePending";
    internal const string PendingStartStage = "StartPending";
    internal const string GatedStopStage = "StopGated";
    // StopBlocking：返回 Task 前同步阻塞，用于验证清理的五秒上限覆盖插件调用的同步阶段。
    internal const string BlockingStopStage = "StopBlocking";
    // StartFailureGatedStop：启动失败进入回滚，回滚停在可控门闩的停止上，
    // 用于验证回滚在途时拆除 Dispatcher 并并发释放不会重复清理同一批资源。
    internal const string StartFailureGatedStopStage = "StartFailureGatedStop";
    // 门闩信号走文件而不是进程内静态：host 会把测试程序集作为 collectible 副本重新加载，
    // 插件实例看到的是另一份静态状态，只有文件/环境变量能跨加载上下文共享。
    internal const string GatedStopSignalSuffix = ".stop-gate";
    // 视图创建失败后的回滚仍要尝试停止与释放：两个阶段同时注入，验证停止失败
    // （同步抛错或返回故障任务）不会让回滚跳过插件释放。
    internal const string CreateFailureSyncStopStage = "CreateFailureSyncStop";
    internal const string CreateFailureFaultedStopStage = "CreateFailureFaultedStop";
    internal static readonly TimeSpan PendingStartDelay = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan GatedStopReleaseTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan BlockingStopDelay = TimeSpan.FromSeconds(8);
    // 取消回调停留片刻：并发接管的窗口靠这段延迟稳定复现，第二个调用必须等同一结论。
    internal static readonly TimeSpan CancelCallbackDelay = TimeSpan.FromMilliseconds(200);

    public string PluginId => "test.compatibility.lifecycle-fixture";

    public string Version => "1.0.0";

    public Task InitializeAsync(IPluginMessageBus bus, IHostCapabilities host, CancellationToken ct)
    {
        Record("initialize");
        // InitializePending：初始化永不完成，用于模拟加载中 Dispatcher 拆除、续体被丢弃；
        // 登记取消回调以便验证释放路径确实接管了被中断加载的令牌。
        if (IsPendingStage(PendingInitializeStage))
        {
            ct.Register(static () =>
            {
                Thread.Sleep(CancelCallbackDelay);
                TryRecord("initialize-cancelled");
            });
            return PendingInitializeTask;
        }

        ThrowIfConfigured("Initialize");
        return Task.CompletedTask;
    }

    public IPluginViewHandle CreateView()
    {
        Record("create");
        // 视图创建失败触发回滚，回滚中的停止由下方组合阶段注入失败。
        if (IsPendingStage(CreateFailureSyncStopStage) || IsPendingStage(CreateFailureFaultedStopStage))
            throw new InvalidOperationException("Lifecycle fixture failed at Create.");
        ThrowIfConfigured("Create");
        return new LifecycleFixtureViewHandle();
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Record("start");
        // StartPending：启动异步挂起固定时长，让卸载在门闩上等待、续体离开 UI 线程。
        if (IsPendingStage(PendingStartStage))
        {
            await Task.Delay(PendingStartDelay, ct).ConfigureAwait(false);
            return;
        }

        if (IsPendingStage(StartFailureGatedStopStage))
            throw new InvalidOperationException("Lifecycle fixture failed at Start while stop stays gated.");

        ThrowIfConfigured("Start");
    }

    public Task StopAsync(CancellationToken ct)
    {
        Record("stop");
        // 回滚中的停止失败：同步抛错与返回故障任务必须都按「已结束」处理，
        // 后续插件释放仍要执行。
        if (IsPendingStage(CreateFailureSyncStopStage))
            throw new InvalidOperationException("Lifecycle fixture failed synchronously at Stop.");
        if (IsPendingStage(CreateFailureFaultedStopStage))
            return Task.FromException(new InvalidOperationException("Lifecycle fixture failed asynchronously at Stop."));
        // StopPending：停止永不完成，用于模拟 UI 亲和服务在 Dispatcher 拆除时被丢弃的续体。
        if (IsPendingStage(PendingStopStage))
            return PendingStopTask;
        // StopGated：停止挂在可控门闩上，让门闩保持占用足够久以观察后续加载的续体线程。
        if (IsPendingStage(GatedStopStage) || IsPendingStage(StartFailureGatedStopStage))
            return WaitForGatedStopReleaseAsync();
        // StopBlocking：返回 Task 前同步阻塞，同步阶段也必须被宿主的有界等待覆盖。
        if (IsPendingStage(BlockingStopStage))
        {
            Thread.Sleep(BlockingStopDelay);
            return Task.CompletedTask;
        }

        ThrowIfConfigured("Stop");
        return Task.CompletedTask;
    }

    private static Task WaitForGatedStopReleaseAsync()
    {
        var eventLogPath = Environment.GetEnvironmentVariable(EventLogEnvironmentVariable)
            ?? throw new InvalidOperationException("Lifecycle fixture event log has not been configured.");
        var signalPath = eventLogPath + GatedStopSignalSuffix;
        return Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow + GatedStopReleaseTimeout;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(signalPath))
                    return;

                await Task.Delay(25).ConfigureAwait(false);
            }

            // 测试未放行时失败而不是让宿主永久挂起：挂起的停止会拖死整套回归。
            throw new TimeoutException("Gated stop was not released within the fixture timeout.");
        });
    }

    private static readonly Task PendingStopTask =
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;

    private static readonly Task PendingInitializeTask =
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;

    private static bool IsPendingStage(string stage)
        => string.Equals(
            Environment.GetEnvironmentVariable(FailureStageEnvironmentVariable),
            stage,
            StringComparison.Ordinal);

    public ValueTask DisposeAsync()
    {
        Record("plugin-dispose");
        ThrowIfConfigured("PluginDispose");
        return ValueTask.CompletedTask;
    }

    private static void Record(string lifecycleEvent)
    {
        var eventLogPath = Environment.GetEnvironmentVariable(EventLogEnvironmentVariable)
            ?? throw new InvalidOperationException("Lifecycle fixture event log has not been configured.");
        File.AppendAllText(eventLogPath, $"{lifecycleEvent}{Environment.NewLine}");
    }

    // 取消回调可能在测试已清理事件文件后触发：记录失败只影响诊断，不得让回调抛异常。
    private static void TryRecord(string lifecycleEvent)
    {
        try
        {
            if (Environment.GetEnvironmentVariable(EventLogEnvironmentVariable) is { Length: > 0 } path)
                File.AppendAllText(path, $"{lifecycleEvent}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 事件文件已被清理：忽略。
        }
    }

    private static void ThrowIfConfigured(string stage)
    {
        if (string.Equals(
            Environment.GetEnvironmentVariable(FailureStageEnvironmentVariable),
            stage,
            StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Lifecycle fixture failed at {stage}.");
        }
    }

    private sealed class LifecycleFixtureViewHandle : IPluginViewHandle
    {
        public string PluginId => "test.compatibility.lifecycle-fixture";

        public FrameworkElement View { get; } = new Border();

        public Task DetachAsync(CancellationToken ct)
        {
            RecordOnOwningThread("detach");
            ThrowIfConfigured("Detach");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            RecordOnOwningThread("view-dispose");
            ThrowIfConfigured("ViewDispose");
            return ValueTask.CompletedTask;
        }

        // 附加 -off-ui 后缀能让跨线程清理直接暴露为不同的生命周期序列：
        // 真实 legacy 句柄会在这里修改 WPF 控件。
        private void RecordOnOwningThread(string lifecycleEvent)
            => Record(View.Dispatcher.CheckAccess() ? lifecycleEvent : $"{lifecycleEvent}-off-ui");
    }
}
