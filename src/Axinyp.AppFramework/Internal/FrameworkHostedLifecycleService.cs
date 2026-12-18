using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Startup;
using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 接入 Generic Host 的框架生命周期协调器。
/// 按模块依赖顺序初始化和启动，并在停止或启动失败时按相反顺序释放已初始化模块。
/// </summary>
internal sealed class FrameworkHostedLifecycleService(
    ApplicationLifetime lifetime,
    IModuleCatalog moduleCatalog,
    IConfiguration configuration,
    IServiceProvider services,
    ILogger<FrameworkHostedLifecycleService> logger,
    FrameworkStartupResult startupResult,
    CollaborationHub collaboration,
    PluginServiceRegistry pluginServiceRegistry,
    LifetimeSubscriptionRegistry lifetimeSubscriptions) : IHostedLifecycleService, IDisposable
{
    private static readonly EventId FrameworkStarting = new(1000, nameof(FrameworkStarting));
    private static readonly EventId FrameworkStarted = new(1001, nameof(FrameworkStarted));
    private static readonly EventId FrameworkStopping = new(1002, nameof(FrameworkStopping));
    private static readonly EventId FrameworkStopped = new(1003, nameof(FrameworkStopped));
    private static readonly EventId ModuleInitializing = new(1010, nameof(ModuleInitializing));
    private static readonly EventId ModuleStarting = new(1011, nameof(ModuleStarting));
    private static readonly EventId ModuleStopping = new(1012, nameof(ModuleStopping));
    private static readonly EventId StartupTaskExecuting = new(1020, nameof(StartupTaskExecuting));
    private static readonly EventId StartupFailed = new(1030, nameof(StartupFailed));
    private static readonly EventId ModuleRollbackFailed = new(1031, nameof(ModuleRollbackFailed));
    private static readonly EventId ModuleStopFailed = new(1032, nameof(ModuleStopFailed));

    private readonly List<IAsyncModuleLifecycle> _initialized = [];
    private readonly List<IAsyncModuleLifecycle> _started = [];
    private bool _lifetimeAwareAttached;

    public Task StartingAsync(CancellationToken cancellationToken)
        => StartFrameworkAsync(cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        lifetime.MoveTo(ApplicationState.Started);
        logger.LogInformation(FrameworkStarted, "模块化宿主已进入 {ApplicationState} 状态。", ApplicationState.Started);
        return Task.CompletedTask;
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        lifetime.MoveTo(ApplicationState.Stopping);
        logger.LogInformation(FrameworkStopping, "模块化宿主正在进入 {ApplicationState} 状态。", ApplicationState.Stopping);
        await collaboration.StopAsync().ConfigureAwait(false);
        await StopModulesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        try
        {
            lifetime.MoveTo(ApplicationState.Stopped);
            logger.LogInformation(FrameworkStopped, "模块化宿主已进入 {ApplicationState} 状态。", ApplicationState.Stopped);
        }
        finally
        {
            // 停止路径无条件退订：状态广播或日志失败都不得让 lifetime 继续持有插件对象。
            DetachLifetimeAwareServices();
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        DetachLifetimeAwareServices();
        // 未走 Stop 的释放路径不会清空模块列表：终止时一并切断对模块实例的引用。
        _initialized.Clear();
        _started.Clear();
        // 宿主终结路径切断目录对插件模块实例的强引用：调用方保留 builder 时，
        // builder 的服务描述符仍持有本目录，仅清空句柄不足以让插件 ALC 可回收。
        (moduleCatalog as ModuleCatalog)?.ReleaseModules();
    }

    private async Task StartFrameworkAsync(CancellationToken cancellationToken)
    {
        startupResult.Begin();
        try
        {
            ThrowIfModulesWereStagedButNeverMaterialized();

            // 挂接与首次广播同属启动步骤：任一环节失败都必须进入回滚并退订，
            // 否则部分挂接的 handler 会随 lifetime 存活到插件容器释放之后。
            AttachLifetimeAwareServices();
            lifetime.MoveTo(ApplicationState.Starting);
            logger.LogInformation(FrameworkStarting, "模块化宿主正在进入 {ApplicationState} 状态。", ApplicationState.Starting);

            foreach (var registration in moduleCatalog.Modules)
            {
                if (registration.Module is not IAsyncModuleLifecycle lifecycle) continue;
                logger.LogInformation(ModuleInitializing, "正在初始化模块 {ModuleType}。", GetModuleType(registration));
                await lifecycle.InitializeAsync(CreateContext(registration), cancellationToken)
                    .ConfigureAwait(false);
                _initialized.Add(lifecycle);
            }

            startupResult.Enter("StartupTask");
            foreach (var task in EnumerateStartupTasks())
            {
                logger.LogInformation(StartupTaskExecuting, "正在执行启动任务 {StartupTaskType}。", task.GetType().FullName);
                await task.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                startupResult.TaskCompleted();
            }

            startupResult.Enter("Start");
            foreach (var registration in moduleCatalog.Modules)
            {
                if (registration.Module is not IAsyncModuleLifecycle lifecycle) continue;
                logger.LogInformation(ModuleStarting, "正在启动模块 {ModuleType}。", GetModuleType(registration));
                await lifecycle.StartAsync(CreateContext(registration), cancellationToken)
                    .ConfigureAwait(false);
                _started.Add(lifecycle);
            }
            startupResult.Enter("Completed");
        }
        catch (Exception ex)
        {
            // 失败日志与回滚都不得覆盖原始启动异常；只有回滚尝试结束后才发布失败阶段，
            // 供 PluginAwareHost 判定 Faulted（即「已回滚」），避免日志异常导致「未回滚却标记 Faulted」。
            try { logger.LogError(StartupFailed, ex, "模块化宿主启动失败，正在回滚已初始化模块。"); }
            catch { /* 日志提供程序异常不得阻断回滚 */ }

            await collaboration.StopAsync().ConfigureAwait(false);
            await StopInitializedModulesAfterFailedStartAsync().ConfigureAwait(false);
            // 失败路径不会再进入 Stopped：在宿主释放插件容器前解除订阅，避免 lifetime 保留插件引用。
            DetachLifetimeAwareServices();
            startupResult.RecordFailure(ex.GetType().FullName ?? ex.GetType().Name);
            throw;
        }
    }

    private ModuleContext CreateContext(ModuleRegistration registration)
        => new(registration, configuration,
            pluginServiceRegistry.ProviderFor(registration.Module) ?? services);

    /// <summary>
    /// 宿主注册的启动任务先执行，随后按插件登记顺序执行插件容器内的启动任务。
    /// 插件任务失败与宿主任务同等处理：中断启动并进入回滚。
    /// </summary>
    private IEnumerable<IStartupTask> EnumerateStartupTasks()
    {
        foreach (var task in services.GetServices<IStartupTask>())
            yield return task;

        foreach (var container in pluginServiceRegistry.Containers)
            foreach (var task in container.GetServices<IStartupTask>())
                yield return task;
    }

    /// <summary>
    /// 检测「模块经 AddModule/AddStartupPlugins 暂存、宿主却由 builder.Build() 直接构建」的误用：
    /// 此时模块的 ConfigureServices 从未执行，宿主看似正常启动但功能静默缺失，必须 fail-fast。
    /// </summary>
    private void ThrowIfModulesWereStagedButNeverMaterialized()
    {
        if (services.GetService<ModuleStagingMarker>() is { Materialized: false, StagedCount: > 0 } marker)
            throw new InvalidOperationException(
                $"检测到 {marker.StagedCount} 个经 AddModule/AddStartupPlugins 暂存的模块，" +
                "但宿主不是由 BuildModularHost 构建的，它们的 ConfigureServices 从未执行。" +
                "请改用 builder.BuildModularHost() 构建宿主。");
    }

    /// <summary>
    /// 挂接宿主与插件容器中的生命周期感知组件。插件模块注册被迁入独立容器后，
    /// 只枚举宿主根提供程序会让插件侧 <see cref="IApplicationLifetimeAware"/> 静默失去回调。
    /// </summary>
    private void AttachLifetimeAwareServices()
    {
        if (_lifetimeAwareAttached) return;

        try
        {
            lifetimeSubscriptions.AttachAll(EnumerateLifetimeAwareServices());
        }
        catch
        {
            // 服务工厂中途抛异常时回滚已挂接的订阅，再让启动流程进入失败路径。
            lifetimeSubscriptions.DetachAll();
            throw;
        }

        _lifetimeAwareAttached = true;
    }

    /// <summary>
    /// 退订全部生命周期感知组件，解除 <see cref="ApplicationLifetime"/> 对插件对象的强引用。
    /// 外部保留 lifetime 时，未退订的匿名委托会继续持有已释放容器的插件实例；
    /// 正常停止、启动失败回滚、宿主释放与包装器清理前都会调用，且可重复调用。
    /// </summary>
    internal void DetachLifetimeAwareServices()
    {
        lifetimeSubscriptions.DetachAll();
        _lifetimeAwareAttached = false;
    }

    private IEnumerable<IApplicationLifetimeAware> EnumerateLifetimeAwareServices()
    {
        foreach (var aware in services.GetServices<IApplicationLifetimeAware>())
            yield return aware;

        foreach (var container in pluginServiceRegistry.Containers)
            foreach (var aware in container.GetServices<IApplicationLifetimeAware>())
                yield return aware;
    }

    private async Task StopInitializedModulesAfterFailedStartAsync()
    {
        foreach (var lifecycle in _initialized.AsEnumerable().Reverse())
        {
            var registration = GetRegistration(lifecycle);
            try
            {
                LogSafely(() => logger.LogInformation(ModuleStopping, "正在回滚模块 {ModuleType}。", GetModuleType(registration)));
                await lifecycle.StopAsync(CreateContext(registration), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 日志失败不得中断回滚：单个模块失败只记录，继续释放其余模块。
                LogSafely(() => logger.LogWarning(ModuleRollbackFailed, ex, "回滚模块 {ModuleType} 时失败。", GetModuleType(registration)));
            }
        }
        _initialized.Clear();
        _started.Clear();
    }

    private async Task StopModulesAsync(CancellationToken cancellationToken)
    {
        List<Exception>? failures = null;
        foreach (var lifecycle in _started.AsEnumerable().Reverse())
        {
            var registration = GetRegistration(lifecycle);
            try
            {
                LogSafely(() => logger.LogInformation(ModuleStopping, "正在停止模块 {ModuleType}。", GetModuleType(registration)));
                await lifecycle.StopAsync(CreateContext(registration), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogSafely(() => logger.LogError(ModuleStopFailed, ex, "停止模块 {ModuleType} 时失败。", GetModuleType(registration)));
                failures ??= [];
                failures.Add(ex);
            }
        }
        _started.Clear();
        _initialized.Clear();

        if (failures is not null)
            throw new AggregateException("一个或多个模块停止失败。", failures);
    }

    private static void LogSafely(Action log)
    {
        try { log(); }
        catch { /* 日志提供程序异常不得改变生命周期结果 */ }
    }

    private ModuleRegistration GetRegistration(IAsyncModuleLifecycle lifecycle)
        => moduleCatalog.Modules.Single(registration => ReferenceEquals(registration.Module, lifecycle));

    private static string GetModuleType(ModuleRegistration registration)
        => registration.Module.GetType().FullName ?? registration.Module.GetType().Name;
}
