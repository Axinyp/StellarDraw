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
    private ILogger? _logger;

    public PluginDescriptor Descriptor { get; } = descriptor;

    public PluginLifecycleStateMachine Lifecycle { get; } = lifecycle;

    public IReadOnlyList<IModule> Modules => _modules ?? [];

    /// <summary>
    /// 发现阶段没有日志实例，宿主构建完成后由包装器补挂，供清理事件使用。
    /// </summary>
    internal void AttachLogger(ILogger logger) => Volatile.Write(ref _logger, logger);

    public void Dispose() => Dispose(PluginCleanupOutcome.Success);

    public void Dispose(PluginCleanupOutcome outcome)
    {
        if (!Lifecycle.TryMarkDisposed(outcome)) return;
        PluginRuntimeLog.Disposed(Volatile.Read(ref _logger), Descriptor, outcome);

        _modules = null;
        var context = Interlocked.Exchange(ref _loadContext, null);
        if (context is not null) ReleasePluginResources(context);
        if (Lifecycle.TryMarkUnloaded())
            PluginRuntimeLog.Unloaded(Volatile.Read(ref _logger), Descriptor);
    }

    /// <summary>测试可覆写以模拟卸载失败；生产实现始终调用 <see cref="System.Runtime.Loader.AssemblyLoadContext.Unload"/>。</summary>
    internal virtual void ReleasePluginResources(StartupPluginLoadContext context) => context.Unload();
}
