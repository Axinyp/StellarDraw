using System.Diagnostics;
using System.Runtime.CompilerServices;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Abstractions.Startup;
using Axinyp.AppFramework.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Internal.Plugins;

using PublicPluginStateSnapshot = Axinyp.AppFramework.Abstractions.Plugins.PluginStateSnapshot;

/// <summary>
/// 运行期插件管理实现：装载、激活、停止、释放服务容器、卸载加载上下文并验证回收。
/// 写操作经同一信号量串行；插件状态读取不阻塞。
/// </summary>
internal sealed class PluginLifecycleService(
    StartupPluginState startupState,
    ModuleCatalog moduleCatalog,
    PluginCatalog pluginCatalog,
    PluginResourceCatalog resourceCatalog,
    IServiceProvider hostServices,
    IConfiguration configuration,
    IApplicationLifetime lifetime,
    CancellationToken hostStopping,
    LifetimeSubscriptionRegistry lifetimeSubscriptions,
    ILogger logger) : IPluginLifecycleService, IDisposable
{
    private const string HostStateStage = "host-state";
    private const string HostStateMessage = "宿主尚未完成启动或已请求停止，不能执行运行期插件操作。";
    private const string RestartStage = "restart-required";
    private const string RestartMessage = "上次卸载未确认回收，必须重启宿主后才能再次装载。";
    private const string PathStage = "path";
    private const string ManifestStage = "manifest";
    private const string DependencyStage = "dependency";
    private const string DuplicateStage = "duplicate-id";
    private const string ConfigureServicesStage = "configure-services";
    private const string ContainerStage = "container";
    private const string InitializeStage = "initialize";
    private const string StartupTaskStage = "startup-task";
    private const string StartStage = "start";
    private const string LifetimeStage = "lifetime";
    private const string StopStage = "stop";
    private const string ServicesDisposeStage = "services-dispose";
    private const string UnloadStage = "unload";
    private const string NotLoadedStage = "not-loaded";
    private const string StartupManagedStage = "startup-managed";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<string, RuntimePlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);
    // 仅在写门闩内访问。未确认或失败的卸载同时封锁 ID 和原目录，不能改走 LoadAsync。
    private readonly Dictionary<string, (string Directory, PluginUnloadConclusion Conclusion)> _unloads =
        new(StringComparer.OrdinalIgnoreCase);
    // 同一时间只有一名写入者；仅在已准入的卸载期间发布，供同 ID 的外部调用方加入等待。
    private (string Id, Task<PluginUnloadResult> Completion)? _unloading;
    private long _activationOrder;
    private volatile bool _disposed;

    public IReadOnlyList<PublicPluginStateSnapshot> GetPlugins() => GetPlugins(includeDiscoveryFailures: true);

    // 框架诊断单独提供发现失败摘要，不能将目录路径作为插件 ID 输出。
    internal IReadOnlyList<PublicPluginStateSnapshot> GetPlugins(bool includeDiscoveryFailures)
    {
        ThrowIfDisposed();

        var result = startupState.CreateSnapshots()
            .Select(snapshot => new PublicPluginStateSnapshot(
                snapshot.PluginId,
                snapshot.Version,
                MapState(snapshot.Phase),
                RuntimeLoaded: false,
                FailureStage: snapshot.StartupResult.Stage ?? (snapshot.HostStartFailure is null ? null : "host-start"),
                ExceptionType: snapshot.StartupResult.ExceptionType ?? snapshot.HostStartFailure))
            .ToList();

        // 发现阶段失败（未生成句柄）同样以 Failed 快照暴露：插件 ID 取清单 ID，缺失时退回目录。
        foreach (var failure in includeDiscoveryFailures ? startupState.Failures : [])
        {
            result.Add(new PublicPluginStateSnapshot(
                failure.Id ?? failure.Directory,
                string.Empty,
                PluginRuntimeState.Faulted,
                RuntimeLoaded: false,
                FailureStage: PluginAssemblyFailures.StageFor(failure.Kind),
                ExceptionType: failure.Metadata?.ExceptionType));
        }

        lock (_sync)
        {
            foreach (var plugin in _loaded.Values)
            {
                var lifecycle = plugin.Handle.Lifecycle;
                result.Add(new PublicPluginStateSnapshot(
                    plugin.Handle.Descriptor.Id,
                    plugin.Handle.Descriptor.Version,
                    MapState(lifecycle.Phase),
                    RuntimeLoaded: true,
                    FailureStage: lifecycle.StartupResult.Stage,
                    ExceptionType: lifecycle.StartupResult.ExceptionType));
            }
        }

        return result;
    }

    public async Task<PluginOperationResult> LoadAsync(string pluginDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginDirectory);
        if (!await TryEnterWriteAsync(cancellationToken).ConfigureAwait(false))
            return Failure(null, HostStateStage, null, HostStateMessage);
        try
        {
            return await LoadCoreAsync(pluginDirectory, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<PluginUnloadResult> UnloadAsync(string pluginId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        // 必须先于写门闩检查：并发卸载可能已持有门闩，正在等待此回调返回。
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!startupState.RuntimeAccess.IsOpen || hostStopping.IsCancellationRequested)
            return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, HostStateStage, null, HostStateMessage);
        if (hostServices.GetRequiredService<CollaborationHub>().IsExecuting(pluginId))
            return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, "self-wait", null,
                "当前协作回调仍在使用该插件，请在回调返回后再卸载。");
        Task<PluginUnloadResult>? completion = null;
        lock (_sync)
        {
            if (_unloading is { } current && string.Equals(current.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                completion = current.Completion;
        }
        if (completion is null)
        {
            if (!await TryEnterWriteAsync(cancellationToken).ConfigureAwait(false))
                return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, HostStateStage, null, HostStateMessage);

            // 准入后只有卸载事务能释放写门闩。等待者取消不影响其他等待者、重装检查或宿主排空。
            lock (_sync)
            {
                completion = RunOwnedUnloadAsync(pluginId);
                _unloading = (pluginId, completion);
            }
        }
        return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginUnloadResult> RunOwnedUnloadAsync(string pluginId)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            // 先交还调用线程，避免同步阻塞的插件回调使调用方拿不到可取消的等待任务。
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return await UnloadCoreAsync(pluginId, started).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 等待者可能已全部离开；异常也必须由事务观察，不能留下未观察任务或授予重装许可。
            var failure = new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, UnloadStage,
                ex.GetType().FullName, "卸载事务异常中断，建议重启宿主。");
            PluginRuntimeLog.UnloadCompleted(logger, failure, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return failure;
        }
        finally
        {
            lock (_sync) _unloading = null;
            _gate.Release();
        }
    }

    public async Task<PluginOperationResult> ReloadAsync(string pluginId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (!await TryEnterWriteAsync(cancellationToken).ConfigureAwait(false))
            return Failure(pluginId, HostStateStage, null, HostStateMessage);
        try
        {
            if (_loaded.ContainsKey(pluginId))
                return Failure(pluginId, DuplicateStage, null, "插件仍在装载中，请先卸载再重装。");
            if (!_unloads.TryGetValue(pluginId, out var previous))
                return Failure(pluginId, NotLoadedStage, null, "插件没有可供重装的卸载记录。");
            if (previous.Conclusion != PluginUnloadConclusion.Released)
                return Failure(pluginId, RestartStage, null, RestartMessage);

            return await LoadCoreAsync(previous.Directory, cancellationToken, pluginId).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> TryEnterWriteAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        // 先快速拒绝停机后的请求，再于取得写门闩时复核，避免排队操作越过停机边界。
        if (!startupState.RuntimeAccess.IsOpen || hostStopping.IsCancellationRequested) return false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!_disposed && !hostStopping.IsCancellationRequested && lifetime.State == ApplicationState.Started
            && startupState.RuntimeAccess.TryRegisterWriter(this))
            return true;

        _gate.Release();
        ThrowIfDisposed();
        return false;
    }

    /// <summary>
    /// 由宿主在关闭写入口后调用。依赖必须先于依赖方激活，因此逆激活顺序即为安全停止顺序；
    /// 不依赖 Dictionary 删除后复用槽位的枚举顺序。退出时不做强制 GC，也不产生重装许可。
    /// </summary>
    internal async Task DrainAsync(List<Exception> failures)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var plugins = _loaded.Values.OrderByDescending(plugin => plugin.ActivationOrder).ToArray();
            foreach (var plugin in plugins)
            {
                var id = plugin.Handle.Descriptor.Id;
                try
                {
                    var (errors, _) = await ExecuteUnloadAsync(plugin).ConfigureAwait(false);
                    if (errors is not null) failures.AddRange(errors);
                }
                catch (Exception exception) { failures.Add(exception); }
                finally
                {
                    lock (_sync) _loaded.Remove(id);
                }
            }
            _unloads.Clear();
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 关门后清理由宿主独占；根 DI 释放（包括停机回调重入）不能再次等待同一写门闩。
        if (!startupState.RuntimeAccess.IsOpen) return;
        // 仅在运行中单独释放服务时兜底。
        var failures = new List<Exception>();
        DrainAsync(failures).GetAwaiter().GetResult();
        if (failures.Count > 0) throw new AggregateException("运行期插件清理失败。", failures);
    }

    private async Task<PluginOperationResult> LoadCoreAsync(string pluginDirectory,
        CancellationToken cancellationToken, string? expectedId = null)
    {
        if (!TryNormalizeDirectory(pluginDirectory, out var directory, out var pathMessage))
            return Failure(null, PathStage, null, pathMessage ?? "插件目录路径无效。");

        if (FindLoaded(directory) is { } loaded)
            return Failure(loaded.Handle.Descriptor.Id, DuplicateStage, null,
                $"插件目录 {directory} 已装载，不能重复装载。");

        if (_unloads.Values.Any(record => record.Conclusion != PluginUnloadConclusion.Released
                && PluginPaths.SameDirectory(record.Directory, directory)))
            return Failure(expectedId, RestartStage, null, RestartMessage);

        StartupPluginLoadHandle handle;
        try
        {
            var (loadedHandle, failure) = StartupPluginDiscoverer.LoadSingle(
                directory, startupState.DiscoveryOptions, manifest => ValidateLoad(manifest, expectedId));
            if (failure is not null) return failure;

            handle = loadedHandle!;
            handle.AttachLogger(logger);
        }
        catch (Exception exception)
        {
            return Failure(null, ManifestStage, exception.GetType().FullName, "插件装载失败。");
        }

        var descriptor = handle.Descriptor;

        IPluginServiceContainer services;
        var configureStage = ConfigureServicesStage;
        try
        {
            var container = new PluginModuleContainer(descriptor.Id);
            handle.AttachModuleContainer(container);
            foreach (var module in handle.Modules)
                module.ConfigureServices(container.Services, configuration);

            configureStage = ContainerStage;
            services = container.Build(hostServices);
            handle.AttachPluginServices(services);
        }
        catch (Exception exception)
        {
            try { handle.Dispose(); }
            catch { /* 配置或构建异常优先返回。 */ }
            return Failure(descriptor.Id, configureStage, exception.GetType().FullName,
                configureStage == ContainerStage ? "插件服务容器构建失败。" : "插件服务注册失败。");
        }

        var registrations = new List<ModuleRegistration>(handle.Modules.Count);
        var initialized = new List<IAsyncModuleLifecycle>();
        var started = new List<IAsyncModuleLifecycle>();
        var awareComponents = new List<IApplicationLifetimeAware>();
        var stage = InitializeStage;
        try
        {
            var index = moduleCatalog.Modules.Count;
            foreach (var module in handle.Modules)
            {
                var registration = new ModuleRegistration(module, GetDescriptor(module), index++);
                registrations.Add(registration);
            }

            foreach (var registration in registrations)
            {
                if (registration.Module is not IAsyncModuleLifecycle moduleLifecycle) continue;
                await moduleLifecycle.InitializeAsync(CreateContext(registration, services), cancellationToken)
                    .ConfigureAwait(false);
                initialized.Add(moduleLifecycle);
            }

            stage = StartupTaskStage;
            foreach (var task in services.GetServices<IStartupTask>())
                await task.ExecuteAsync(cancellationToken).ConfigureAwait(false);

            stage = StartStage;
            foreach (var registration in registrations)
            {
                if (registration.Module is not IAsyncModuleLifecycle moduleLifecycle) continue;
                await moduleLifecycle.StartAsync(CreateContext(registration, services), cancellationToken)
                    .ConfigureAwait(false);
                started.Add(moduleLifecycle);
            }

            // 运行期插件在宿主已进入 Started 后加入：挂接后立即补发当前状态，
            // 订阅方不会错过唯一的 Started 广播。
            stage = LifetimeStage;
            foreach (var aware in services.GetServices<IApplicationLifetimeAware>())
            {
                lifetimeSubscriptions.Attach(aware);
                awareComponents.Add(aware);
            }
            foreach (var aware in awareComponents)
                NotifyState(aware, lifetime.State);

            // 初始化和启动可能异步挂起或失败，外部目录不得提前暴露尚不可用的模块和资源。
            foreach (var registration in registrations) moduleCatalog.AddRuntime(registration);
            resourceCatalog.AddRuntime(handle);
            pluginCatalog.AddRuntime(descriptor);
            handle.Lifecycle.MarkActive();
            lock (_sync)
            {
                _loaded[descriptor.Id] = new RuntimePlugin(
                    ++_activationOrder, handle, registrations, initialized, started, awareComponents);
                _unloads.Remove(descriptor.Id);
            }

            (services as PluginServiceContainer)?.Activate();
            PluginRuntimeLog.Activated(logger, descriptor);
            return new PluginOperationResult(descriptor.Id, true, PluginRuntimeState.Active);
        }
        catch (Exception exception)
        {
            var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
            // 先记录失败阶段再回滚：Dispose 会把句柄迁出 Loaded，之后无法再标记 Faulted。
            handle.Lifecycle.MarkFrameworkStartupFailed(stage, exceptionType);
            await RollbackAsync(handle, registrations, initialized, started, awareComponents)
                .ConfigureAwait(false);
            PluginRuntimeLog.Faulted(logger, descriptor, stage, exceptionType);
            return Failure(descriptor.Id, stage, exception.GetType().FullName, "插件激活失败，已回滚。");
        }
    }

    private async Task<PluginUnloadResult> UnloadCoreAsync(string pluginId, long started)
    {
        if (!_loaded.TryGetValue(pluginId, out var plugin))
        {
            if (startupState.ContainsPluginId(pluginId))
                return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, StartupManagedStage, null,
                    "启动期插件由宿主统一管理，不能单独卸载。");

            return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, NotLoadedStage, null,
                "未找到已装载的运行期插件。");
        }

        var dependent = _loaded.Values.FirstOrDefault(other =>
            other.Handle.Descriptor.Dependencies.Contains(pluginId, StringComparer.OrdinalIgnoreCase));
        if (dependent is not null)
            return new PluginUnloadResult(pluginId, PluginUnloadConclusion.Failed, DependencyStage, null,
                $"插件 '{dependent.Handle.Descriptor.Id}' 仍依赖此插件，请先卸载依赖方。");

        var descriptor = plugin.Handle.Descriptor;
        // 在撤销入口之前封锁 ID 和目录；即使验证意外中断，也不能沿用上轮 Released 许可。
        _unloads[descriptor.Id] = (descriptor.Directory, PluginUnloadConclusion.Failed);
        var references = CaptureReferences(plugin.Handle);
        var (failures, firstFailureStage) = await ExecuteUnloadAsync(plugin).ConfigureAwait(false);
        lock (_sync) _loaded.Remove(descriptor.Id);

        // 异步排空后，await 的续体可能内联在插件停止/释放栈上。切离该栈再做弱引用检查，
        // 避免框架自己的临时引用干扰回收结论；不增加 GC 轮数，也不放宽 Released 条件。
        if (failures is null) await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        // 清理无异常不代表 ALC 已回收。只有最终验证结论能授予重装许可。
        var result = failures is null
            ? VerifyCollected(descriptor, references)
            : new PluginUnloadResult(descriptor.Id, PluginUnloadConclusion.Failed, firstFailureStage,
                failures[0].GetType().FullName, "插件卸载过程中出现失败，加载上下文可能未完全回收；建议重启宿主。");
        _unloads[descriptor.Id] = (descriptor.Directory, result.Conclusion);
        PluginRuntimeLog.UnloadCompleted(logger, result, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result;
    }

    private async Task<(List<Exception>? Failures, string FirstFailureStage)> ExecuteUnloadAsync(RuntimePlugin plugin)
    {
        var handle = plugin.Handle;
        var descriptor = handle.Descriptor;

        if (handle.Lifecycle.Phase == PluginLifecyclePhase.Active)
        {
            handle.Lifecycle.MarkStopRequested();
            PluginRuntimeLog.StopRequested(logger, descriptor);
        }

        var services = handle.PluginServices;
        if (services is PluginServiceContainer container)
            await container.DeactivateAsync().ConfigureAwait(false);
        List<Exception>? failures = null;
        var firstFailureStage = StopStage;
        foreach (var lifecycle in plugin.Started.AsEnumerable().Reverse())
        {
            var registration = FindRegistration(plugin, lifecycle);
            try
            {
                await lifecycle.StopAsync(CreateContext(registration, services), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
                PluginRuntimeLog.Safe(logger, () => logger.LogWarning(
                    PluginRuntimeEventIds.PluginStopped, exception, "停止运行期插件模块 {PluginId} 失败。", descriptor.Id));
            }
        }

        if (handle.Lifecycle.Phase == PluginLifecyclePhase.StopRequested)
        {
            handle.Lifecycle.MarkStopped(failures is null ? PluginStopOutcome.Completed : PluginStopOutcome.Failed);
            PluginRuntimeLog.Stopped(logger, descriptor,
                failures is null ? PluginStopOutcome.Completed : PluginStopOutcome.Failed);
        }

        foreach (var aware in plugin.AwareComponents)
            lifetimeSubscriptions.Detach(aware);

        foreach (var registration in plugin.Registrations)
            moduleCatalog.RemoveRuntime(registration);
        pluginCatalog.RemoveRuntime(descriptor.Id);
        resourceCatalog.RemoveRuntime(handle);

        plugin.Started.Clear();
        plugin.Initialized.Clear();
        plugin.AwareComponents.Clear();
        plugin.Registrations.Clear();

        var servicesFailure = await handle.ReleasePluginServicesAsync().ConfigureAwait(false);
        if (servicesFailure is not null)
        {
            if (failures is null) firstFailureStage = ServicesDisposeStage;
            (failures ??= []).Add(servicesFailure);
        }

        try
        {
            handle.Dispose(failures is null ? PluginCleanupOutcome.Success : PluginCleanupOutcome.Failed);
        }
        catch (Exception exception)
        {
            if (failures is null) firstFailureStage = UnloadStage;
            (failures ??= []).Add(exception);
        }

        return (failures, firstFailureStage);
    }

    /// <summary>
    /// 在独立方法中执行受控 GC 与弱引用检查：卸载事务的局部变量必须全部离开作用域后，
    /// 回收结论才可信。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginUnloadResult VerifyCollected(PluginDescriptor descriptor, WeakReference[] references)
    {
        for (var round = 0; round < 3; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        foreach (var reference in references)
        {
            if (!reference.IsAlive) continue;
            PluginRuntimeLog.ResidualReference(logger, descriptor);
            return new PluginUnloadResult(descriptor.Id, PluginUnloadConclusion.Unconfirmed, null, null,
                "卸载已完成，但受控 GC 后仍检测到插件引用；不能立即重装，建议重启宿主。");
        }

        return new PluginUnloadResult(descriptor.Id, PluginUnloadConclusion.Released);
    }

    private sealed class RuntimePlugin(
        long activationOrder,
        StartupPluginLoadHandle handle,
        List<ModuleRegistration> registrations,
        List<IAsyncModuleLifecycle> initialized,
        List<IAsyncModuleLifecycle> started,
        List<IApplicationLifetimeAware> awareComponents)
    {
        public long ActivationOrder { get; } = activationOrder;
        public StartupPluginLoadHandle Handle { get; } = handle;

        public List<ModuleRegistration> Registrations { get; } = registrations;

        public List<IAsyncModuleLifecycle> Initialized { get; } = initialized;

        public List<IAsyncModuleLifecycle> Started { get; } = started;

        public List<IApplicationLifetimeAware> AwareComponents { get; } = awareComponents;
    }

    private async Task RollbackAsync(
        StartupPluginLoadHandle handle,
        List<ModuleRegistration> registrations,
        List<IAsyncModuleLifecycle> initialized,
        List<IAsyncModuleLifecycle> started,
        List<IApplicationLifetimeAware> awareComponents)
    {
        var services = handle.PluginServices;
        if (services is PluginServiceContainer container)
            await container.DeactivateAsync().ConfigureAwait(false);
        var startedSet = new HashSet<IAsyncModuleLifecycle>(started, ReferenceEqualityComparer.Instance);
        foreach (var lifecycle in started.AsEnumerable().Reverse())
            await StopDuringRollbackAsync(registrations, lifecycle, services).ConfigureAwait(false);
        foreach (var lifecycle in initialized.AsEnumerable().Reverse())
        {
            if (startedSet.Contains(lifecycle)) continue;
            await StopDuringRollbackAsync(registrations, lifecycle, services).ConfigureAwait(false);
        }

        foreach (var aware in awareComponents)
            lifetimeSubscriptions.Detach(aware);

        foreach (var registration in registrations)
            moduleCatalog.RemoveRuntime(registration);
        pluginCatalog.RemoveRuntime(handle.Descriptor.Id);
        resourceCatalog.RemoveRuntime(handle);

        await handle.ReleasePluginServicesAsync().ConfigureAwait(false);
        try { handle.Dispose(PluginCleanupOutcome.Failed); }
        catch { /* 回滚尽力而为：加载上下文残留由宿主释放兜底 */ }
    }

    private async Task StopDuringRollbackAsync(
        List<ModuleRegistration> registrations,
        IAsyncModuleLifecycle lifecycle,
        IServiceProvider? services)
    {
        var registration = registrations.FirstOrDefault(candidate => ReferenceEquals(candidate.Module, lifecycle));
        if (registration is null) return;
        try
        {
            await lifecycle.StopAsync(CreateContext(registration, services), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { /* 回滚尽力而为：原始激活异常优先返回 */ }
    }

    private ModuleContext CreateContext(ModuleRegistration registration, IServiceProvider? services)
        => new(registration, configuration, services ?? hostServices);

    private static ModuleDescriptor GetDescriptor(IModule module)
    {
        if (module is IModuleDescriptorProvider provider)
            return provider.GetDescriptor();

        var type = module.GetType();
        return new ModuleDescriptor(type.FullName ?? type.Name);
    }

    private static ModuleRegistration FindRegistration(RuntimePlugin plugin, IAsyncModuleLifecycle lifecycle)
        => plugin.Registrations.First(registration => ReferenceEquals(registration.Module, lifecycle));

    private PluginOperationResult? ValidateLoad(PluginManifest manifest, string? expectedId)
    {
        if (expectedId is not null && !string.Equals(expectedId, manifest.Id, StringComparison.OrdinalIgnoreCase))
            return Failure(expectedId, ManifestStage, null, "插件目录中的清单 ID 已变化，不能按原 ID 重装。");
        if (_unloads.TryGetValue(manifest.Id, out var previous) && previous.Conclusion != PluginUnloadConclusion.Released)
            return Failure(manifest.Id, RestartStage, null, RestartMessage);
        if (startupState.ContainsPluginId(manifest.Id) || _loaded.ContainsKey(manifest.Id))
            return Failure(manifest.Id, DuplicateStage, null, $"插件 Id '{manifest.Id}' 已被装载，不能重复装载。");

        // 失败的可选插件仍占用启动期 ID，但不能作为可用依赖。
        foreach (var id in manifest.Dependencies)
        {
            if (_loaded.ContainsKey(id) || startupState.AcceptedHandles.Any(handle =>
                    handle.Lifecycle.Phase == PluginLifecyclePhase.Active &&
                    string.Equals(handle.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase))) continue;
            return Failure(manifest.Id, DependencyStage, null, $"缺少活动插件依赖 '{id}'。");
        }
        return null;
    }

    private RuntimePlugin? FindLoaded(string directory)
    {
        foreach (var plugin in _loaded.Values)
        {
            if (PluginPaths.SameDirectory(plugin.Handle.Descriptor.Directory, directory))
                return plugin;
        }
        return null;
    }

    private bool TryNormalizeDirectory(string path, out string directory, out string? message)
    {
        directory = string.Empty;
        message = null;
        try
        {
            var full = PluginPaths.Normalize(path);
            if (!Directory.Exists(full))
            {
                message = $"插件目录不存在：{full}";
                return false;
            }

            var parent = Path.GetDirectoryName(full);
            if (parent is null || !startupState.DiscoveryOptions.PluginDirectories.Any(root =>
                    PluginPaths.SameDirectory(root, parent)))
            {
                message = "插件目录必须位于已配置的插件根目录下。";
                return false;
            }

            if (!PluginPaths.IsPluginDirectory(full))
            {
                message = "插件根目录和插件目录不能是链接或无法验证的目录。";
                return false;
            }

            directory = full;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            message = "插件目录路径无效。";
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CaptureReferences(StartupPluginLoadHandle handle)
    {
        var references = new List<WeakReference>();
        foreach (var module in handle.Modules)
        {
            references.Add(new WeakReference(module));
            references.Add(new WeakReference(module.GetType().Assembly));
        }
        if (handle.LoadContext is { } context) references.Add(new WeakReference(context));
        return references.ToArray();
    }

    private void NotifyState(IApplicationLifetimeAware aware, ApplicationState state)
    {
        try { aware.OnStateChanged(state); }
        catch (Exception exception)
        {
            PluginRuntimeLog.Safe(logger, () => logger.LogWarning(
                PluginRuntimeEventIds.PluginFaulted, exception,
                "运行期插件生命周期订阅者处理 {ApplicationState} 时抛出异常。", state));
        }
    }

    private static PluginOperationResult Failure(string? pluginId, string stage, string? exceptionType, string message)
        => new(pluginId, false, null, stage, exceptionType, message);

    private static PluginRuntimeState MapState(PluginLifecyclePhase phase) => phase switch
    {
        PluginLifecyclePhase.Loaded => PluginRuntimeState.Loaded,
        PluginLifecyclePhase.Active => PluginRuntimeState.Active,
        PluginLifecyclePhase.StopRequested => PluginRuntimeState.StopRequested,
        PluginLifecyclePhase.Stopped => PluginRuntimeState.Stopped,
        PluginLifecyclePhase.Disposed => PluginRuntimeState.Disposed,
        PluginLifecyclePhase.Unloaded => PluginRuntimeState.Unloaded,
        PluginLifecyclePhase.Faulted => PluginRuntimeState.Faulted,
        _ => PluginRuntimeState.Faulted,
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
