using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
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
    private IServiceScope? _pluginScope;
    private Exception? _scopeReleaseFailure;
    private ILogger? _logger;
    private IResourceProvider? _resources;
    private int _resourcesAccessible = 1;

    public PluginDescriptor Descriptor { get; } = descriptor;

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
    /// 插件专属 scope 的服务入口；scope 未创建或已释放时为 null。
    /// 该 scope 由句柄独占，不注册进宿主根容器。
    /// </summary>
    internal IServiceProvider? PluginServices => Volatile.Read(ref _pluginScope)?.ServiceProvider;

    /// <summary>
    /// 发现阶段没有日志实例，宿主构建完成后由包装器补挂，供清理事件使用。
    /// </summary>
    internal void AttachLogger(ILogger logger) => Volatile.Write(ref _logger, logger);

    /// <summary>
    /// 绑定宿主构建完成后创建的插件 scope；每个被接受句柄最多持有一个。
    /// </summary>
    internal void AttachPluginScope(IServiceScope scope) => Volatile.Write(ref _pluginScope, scope);

    /// <summary>
    /// 释放插件 scope，返回失败而不抛出：scope 释放失败不得阻止后续 ALC 卸载。
    /// 可重复调用，只有第一次真正释放；失败会留存在句柄上，供后续 Disposed 迁移升级为 Failed。
    /// </summary>
    internal Exception? ReleasePluginScope()
    {
        var scope = Interlocked.Exchange(ref _pluginScope, null);
        if (scope is null) return null;

        try { scope.Dispose(); return null; }
        catch (Exception exception) { RecordScopeReleaseFailure(exception); return exception; }
    }

    /// <summary>
    /// 异步释放插件 scope，供 <c>DisposeAsync</c> 路径正确处理仅实现 <see cref="IAsyncDisposable"/> 的服务。
    /// </summary>
    internal async ValueTask<Exception?> ReleasePluginScopeAsync()
    {
        var scope = Interlocked.Exchange(ref _pluginScope, null);
        if (scope is null) return null;

        try
        {
            if (scope is IAsyncDisposable asyncScope)
                await asyncScope.DisposeAsync().ConfigureAwait(false);
            else
                scope.Dispose();
            return null;
        }
        catch (Exception exception) { RecordScopeReleaseFailure(exception); return exception; }
    }

    private void RecordScopeReleaseFailure(Exception exception)
        => Interlocked.CompareExchange(ref _scopeReleaseFailure, exception, null);

    public void Dispose() => Dispose(PluginCleanupOutcome.Success);

    public void Dispose(PluginCleanupOutcome outcome)
    {
        // 清理一旦开始就不再提供新的资源访问；调用方已打开的流由其自行释放。
        Interlocked.Exchange(ref _resourcesAccessible, 0);

        // scope 必须先于 Disposed 阶段释放；失败升级为 Failed 但继续卸载 ALC。
        var scopeFailure = ReleasePluginScope();
        // 装配回滚阶段已释放并记录过的失败：不重复上抛，只让 Disposed 结果保持 Failed。
        var priorScopeFailure = Interlocked.Exchange(ref _scopeReleaseFailure, null);
        if (scopeFailure is not null || priorScopeFailure is not null)
        {
            outcome = PluginCleanupOutcome.Failed;
            if (scopeFailure is not null)
                PluginRuntimeLog.ScopeDisposeFailed(Volatile.Read(ref _logger), Descriptor, scopeFailure.GetType().FullName);
        }

        if (!Lifecycle.TryMarkDisposed(outcome))
        {
            if (scopeFailure is not null) ExceptionDispatchInfo.Capture(scopeFailure).Throw();
            return;
        }
        PluginRuntimeLog.Disposed(Volatile.Read(ref _logger), Descriptor, outcome);

        _modules = null;
        var context = Interlocked.Exchange(ref _loadContext, null);
        Exception? unloadFailure = null;
        if (context is not null)
        {
            // 卸载异常不得吞掉 scope 释放异常：两个阶段的失败都保留后统一上抛。
            try { ReleasePluginResources(context); }
            catch (Exception exception) { unloadFailure = exception; }
        }
        if (unloadFailure is null && Lifecycle.TryMarkUnloaded())
            PluginRuntimeLog.Unloaded(Volatile.Read(ref _logger), Descriptor);

        if (scopeFailure is null && unloadFailure is null) return;
        if (scopeFailure is null) ExceptionDispatchInfo.Capture(unloadFailure!).Throw();
        if (unloadFailure is null) ExceptionDispatchInfo.Capture(scopeFailure).Throw();
        throw new AggregateException("插件句柄清理失败（scope 释放与 ALC 卸载均失败）。", scopeFailure, unloadFailure);
    }

    /// <summary>测试可覆写以模拟卸载失败；生产实现始终调用 <see cref="System.Runtime.Loader.AssemblyLoadContext.Unload"/>。</summary>
    internal virtual void ReleasePluginResources(StartupPluginLoadContext context) => context.Unload();
}
