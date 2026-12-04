using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>绑定到 HostApplicationBuilder 的启动期插件状态；Host Dispose 后负责释放所有插件 ALC。</summary>
internal sealed class StartupPluginState : IDisposable
{
    private readonly List<StartupPluginRuntime> _runtimes = [];
    private readonly List<StartupPluginLoadHandle> _handles = [];
    private readonly List<StartupPluginLoadHandle> _acceptedHandles = [];
    private readonly List<PluginDescriptor> _plugins = [];
    private readonly List<PluginLoadFailure> _failures = [];
    private readonly List<StartupPluginDiagnostic> _diagnostics = [];
    private readonly HashSet<string> _pluginIds = new(StringComparer.OrdinalIgnoreCase);
    private PluginServiceRegistry? _serviceRegistry;

    public IEnumerable<IModule> Modules => _runtimes.SelectMany(runtime => runtime.Modules);

    /// <summary>被接受进入宿主生命周期的句柄；重复 ID 副本不在其中。</summary>
    public IReadOnlyList<StartupPluginLoadHandle> AcceptedHandles => _acceptedHandles;

    /// <summary>全部已装载句柄（含未接受的重复副本），供诊断与测试读取；卸载后仍保留引用。</summary>
    public IReadOnlyList<StartupPluginLoadHandle> AllHandles => _handles;

    /// <summary>
    /// 并入一次发现结果，并返回本次被接受插件的句柄集合。
    /// 多次 AddStartupPlugins 指向重叠目录时，同一插件 Id 只接受首个：
    /// 后到者记为 <see cref="PluginLoadFailureKind.DuplicatePluginId"/> 失败、模块不注册
    /// （其 ALC 仍由本状态在 Host Dispose 时统一卸载），避免服务被静默注册两遍。
    /// </summary>
    public IReadOnlyList<StartupPluginLoadHandle> Add(
        PluginCatalog catalog,
        StartupPluginRuntime runtime,
        IEnumerable<StartupPluginDiagnostic> diagnostics)
    {
        var duplicateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in catalog.Plugins)
        {
            if (_pluginIds.Add(plugin.Id))
            {
                _plugins.Add(plugin);
                continue;
            }

            duplicateIds.Add(plugin.Id);
            _failures.Add(new PluginLoadFailure(plugin.Directory, plugin.Id,
                PluginLoadFailureKind.DuplicatePluginId,
                "插件 Id 已由先前的 AddStartupPlugins 调用注册，本次发现的副本被跳过。"));
        }

        _failures.AddRange(catalog.Failures);
        _runtimes.Add(runtime);
        _handles.AddRange(runtime.Handles);
        _diagnostics.AddRange(diagnostics);

        var accepted = runtime.Handles
            .Where(handle => !duplicateIds.Contains(handle.Descriptor.Id))
            .ToList();
        _acceptedHandles.AddRange(accepted);
        return accepted;
    }

    /// <summary>
    /// 宿主 Build 完成后为每个被接受句柄构建独立服务容器，并登记模块到容器的映射。
    /// 任一容器构建失败时逆序释放已构建容器并上抛：此时宿主尚未启动，
    /// 由外层装配失败路径负责释放 Host 与剩余插件资源。
    /// </summary>
    public void BuildServiceContainers(IServiceProvider hostServices, PluginServiceRegistry registry)
    {
        _serviceRegistry = registry;
        var built = new List<StartupPluginLoadHandle>(_acceptedHandles.Count);
        try
        {
            foreach (var handle in _acceptedHandles)
            {
                var container = handle.ModuleContainer
                    ?? throw new InvalidOperationException($"插件 {handle.Descriptor.Id} 缺少服务注册收集器。");
                handle.AttachPluginServices(container.Build(hostServices));
                built.Add(handle);
            }

            registry.Populate(_acceptedHandles);
        }
        catch (Exception exception)
        {
            List<Exception>? failures = null;
            foreach (var handle in built.AsEnumerable().Reverse())
            {
                var failure = handle.ReleasePluginServices();
                if (failure is not null) (failures ??= []).Add(failure);
            }

            if (failures is not null)
                throw new AggregateException("插件服务容器构建失败后的清理未完成。", [exception, .. failures]);
            throw;
        }
    }

    public IPluginCatalog CreateCatalog() => new PluginCatalog(_plugins, _failures);

    public IPluginResourceCatalog CreateResourceCatalog() => new PluginResourceCatalog(_acceptedHandles);

    public void LogFailures(ILogger logger)
    {
        try
        {
            foreach (var failure in _failures)
            {
                var metadata = failure.Metadata;
                var diagnostic = _diagnostics.FirstOrDefault(candidate => ReferenceEquals(candidate.Failure, failure));
                logger.LogWarning(
                    PluginDiscoveryEventIds.DiscoveryFailure,
                    diagnostic?.Exception,
                    "启动期插件发现跳过目录 {PluginDirectory} 的插件 {PluginId}：{FailureKind} ({DiagnosticCode})。EntryAssembly={EntryAssembly}; DependencyId={DependencyId}; ExceptionType={ExceptionType}",
                    failure.Directory,
                    failure.Id,
                    failure.Kind,
                    metadata?.DiagnosticCode,
                    metadata?.EntryAssembly,
                    metadata?.DependencyId,
                    metadata?.ExceptionType);
            }
        }
        finally
        {
            _diagnostics.Clear();
        }
    }

    public void Dispose() => Dispose(PluginCleanupOutcome.Success);

    public void Dispose(PluginCleanupOutcome outcome)
    {
        _diagnostics.Clear();
        List<Exception>? failures = null;
        // 反向遍历保证后加载先释放；单个运行时失败不得中断其余运行时的释放。
        foreach (var runtime in _runtimes.AsEnumerable().Reverse())
        {
            try { runtime.Dispose(outcome); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }
        _runtimes.Clear();
        _serviceRegistry?.Clear();
        _serviceRegistry = null;

        if (failures is not null)
            throw new AggregateException("一个或多个插件运行时清理失败。", failures);
    }
}
