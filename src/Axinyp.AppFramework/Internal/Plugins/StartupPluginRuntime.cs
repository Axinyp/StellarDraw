using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>仅在 Host 存活期间保存插件 ALC 与模块实例；Host Dispose 后统一卸载。</summary>
internal sealed class StartupPluginRuntime(IReadOnlyList<StartupPluginLoadHandle> handles) : IDisposable
{
    public IReadOnlyList<StartupPluginLoadHandle> Handles => handles;

    public IReadOnlyList<IModule> Modules
        => handles.SelectMany(handle => handle.Modules).ToList();

    public void Dispose() => Dispose(PluginCleanupOutcome.Success);

    public void Dispose(PluginCleanupOutcome outcome)
    {
        List<Exception>? failures = null;
        foreach (var handle in handles.Reverse())
        {
            // 单个句柄卸载失败不得中断其余句柄：全部尝试后再上抛聚合异常。
            try { handle.Dispose(outcome); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }

        if (failures is not null)
            throw new AggregateException("一个或多个插件资源卸载失败。", failures);
    }
}

internal class StartupPluginLoadHandle(
    PluginDescriptor descriptor,
    StartupPluginLoadContext loadContext,
    IReadOnlyList<IModule> modules,
    PluginLifecycleStateMachine lifecycle) : IDisposable
{
    private StartupPluginLoadContext? _loadContext = loadContext;
    private IReadOnlyList<IModule>? _modules = modules;
    private IPluginModuleContainer? _moduleContainer;
    private IPluginServiceContainer? _pluginServices;
    private Exception? _servicesReleaseFailure;
    private ILogger? _logger;
    private IResourceProvider? _resources;
    private int _resourcesAccessible = 1;

    public PluginDescriptor Descriptor { get; } = descriptor;

    /// <summary>清单是否声明为必需；决定装配阶段失败是否阻断宿主构建。</summary>
    public bool Required => Descriptor.Required;

    public PluginLifecycleStateMachine Lifecycle { get; } = lifecycle;

    public IReadOnlyList<IModule> Modules => _modules ?? [];

    /// <summary>
    /// 发现阶段按清单构建的资源入口；清单未声明资源时为 null。
    /// 入口本身不持有长驻流，清理开始后只拒绝新的访问。
    /// </summary>
    internal IResourceProvider? ResourceProvider => Volatile.Read(ref _resources);

    /// <summary>句柄开始清理后为 false，资源目录据此停止对外提供入口。</summary>
    internal bool ResourcesAccessible => Volatile.Read(ref _resourcesAccessible) != 0;

    internal void AttachResourceProvider(IResourceProvider resources)
        => Volatile.Write(ref _resources, resources);

    /// <summary>
    /// 插件专属服务容器的服务入口；容器未构建或已释放时为 null。
    /// 该容器由句柄独占，不注册进宿主根容器。
    /// </summary>
    internal IServiceProvider? PluginServices => Volatile.Read(ref _pluginServices);

    /// <summary>
    /// 句柄持有的加载上下文；Dispose 后为 null。运行期卸载在释放前取它做弱引用回收验证。
    /// </summary>
    internal StartupPluginLoadContext? LoadContext => Volatile.Read(ref _loadContext);

    /// <summary>插件服务注册收集器；未构建前插件模块的 ConfigureServices 写入它。</summary>
    internal IPluginModuleContainer? ModuleContainer => Volatile.Read(ref _moduleContainer);

    /// <summary>
    /// 发现阶段没有日志实例，宿主构建完成后由包装器补挂，供清理事件使用。
    /// </summary>
    internal void AttachLogger(ILogger logger) => Volatile.Write(ref _logger, logger);

    /// <summary>
    /// 绑定插件服务注册收集器；被接受句柄在发现阶段各持有一个，重复 ID 副本没有。
    /// </summary>
    internal void AttachModuleContainer(IPluginModuleContainer container)
        => Volatile.Write(ref _moduleContainer, container);

    /// <summary>
    /// 绑定宿主构建完成后创建的插件服务容器；每个被接受句柄最多持有一个。
    /// </summary>
    internal void AttachPluginServices(IPluginServiceContainer services)
        => Volatile.Write(ref _pluginServices, services);

    /// <summary>
    /// 释放插件服务容器，返回失败而不抛出：容器释放失败不得阻止后续 ALC 卸载。
    /// 可重复调用，只有第一次真正释放；失败会留存在句柄上，供后续 Disposed 迁移升级为 Failed。
    /// </summary>
    internal Exception? ReleasePluginServices()
    {
        var services = Interlocked.Exchange(ref _pluginServices, null);
        if (services is null) return null;

        try { services.Dispose(); return null; }
        catch (Exception exception) { RecordServicesReleaseFailure(exception); return exception; }
    }

    /// <summary>
    /// 异步释放插件服务容器，供 <c>DisposeAsync</c> 路径正确处理仅实现 <see cref="IAsyncDisposable"/> 的服务。
    /// </summary>
    internal async ValueTask<Exception?> ReleasePluginServicesAsync()
    {
        var services = Interlocked.Exchange(ref _pluginServices, null);
        if (services is null) return null;

        try
        {
            await services.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) { RecordServicesReleaseFailure(exception); return exception; }
    }

    private void RecordServicesReleaseFailure(Exception exception)
        => Interlocked.CompareExchange(ref _servicesReleaseFailure, exception, null);

    public void Dispose() => Dispose(PluginCleanupOutcome.Success);

    public void Dispose(PluginCleanupOutcome outcome)
    {
        // 清理一旦开始就不再提供新的资源访问；调用方已打开的流由其自行释放。
        Interlocked.Exchange(ref _resourcesAccessible, 0);

        // 插件服务容器必须先于 Disposed 阶段释放；失败升级为 Failed 但继续卸载 ALC。
        var servicesFailure = ReleasePluginServices();
        // 装配回滚阶段已释放并记录过的失败：不重复上抛，只让 Disposed 结果保持 Failed。
        var priorServicesFailure = Interlocked.Exchange(ref _servicesReleaseFailure, null);
        if (servicesFailure is not null || priorServicesFailure is not null)
        {
            outcome = PluginCleanupOutcome.Failed;
            if (servicesFailure is not null)
                PluginRuntimeLog.ServicesDisposeFailed(Volatile.Read(ref _logger), Descriptor, servicesFailure.GetType().FullName);
        }

        if (!Lifecycle.TryMarkDisposed(outcome))
        {
            if (servicesFailure is not null) ExceptionDispatchInfo.Capture(servicesFailure).Throw();
            return;
        }
        PluginRuntimeLog.Disposed(Volatile.Read(ref _logger), Descriptor, outcome);

        _modules = null;
        _moduleContainer = null;
        var context = Interlocked.Exchange(ref _loadContext, null);
        Exception? unloadFailure = null;
        if (context is not null)
        {
            // 卸载异常不得吞掉容器释放异常：两个阶段的失败都保留后统一上抛。
            try { ReleasePluginResources(context); }
            catch (Exception exception) { unloadFailure = exception; }
        }
        if (unloadFailure is null && Lifecycle.TryMarkUnloaded())
            PluginRuntimeLog.Unloaded(Volatile.Read(ref _logger), Descriptor);

        if (servicesFailure is null && unloadFailure is null) return;
        if (servicesFailure is null) ExceptionDispatchInfo.Capture(unloadFailure!).Throw();
        if (unloadFailure is null) ExceptionDispatchInfo.Capture(servicesFailure).Throw();
        throw new AggregateException("插件句柄清理失败（插件服务容器释放与 ALC 卸载均失败）。", servicesFailure, unloadFailure);
    }

    /// <summary>测试可覆写以模拟卸载失败；生产实现始终调用 <see cref="System.Runtime.Loader.AssemblyLoadContext.Unload"/>。</summary>
    internal virtual void ReleasePluginResources(StartupPluginLoadContext context) => context.Unload();
}
