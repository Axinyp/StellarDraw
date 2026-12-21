using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Plugins;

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
    private readonly List<(PluginDescriptor Descriptor, string Stage, string ExceptionType)> _optionalFailures = [];
    private readonly HashSet<string> _pluginIds = new(StringComparer.OrdinalIgnoreCase);
    // 运行期装载复用启动期配置的根目录与共享程序集；多次 AddStartupPlugins 的配置合并。
    private readonly PluginDiscoveryOptions _discoveryOptions = new();
    private PluginServiceRegistry? _serviceRegistry;

    internal RuntimePluginAccess RuntimeAccess { get; } = new();

    public IEnumerable<IModule> Modules => _runtimes.SelectMany(runtime => runtime.Modules);

    /// <summary>启动期发现使用的根目录与共享程序集，运行期装载沿用同一组约束。</summary>
    public PluginDiscoveryOptions DiscoveryOptions => _discoveryOptions;

    public void MergeDiscoveryOptions(PluginDiscoveryOptions options)
    {
        foreach (var directory in options.PluginDirectories)
        {
            if (!_discoveryOptions.PluginDirectories.Any(root => PluginPaths.SameDirectory(root, directory)))
                _discoveryOptions.PluginDirectories.Add(directory);
        }

        foreach (var assembly in options.AdditionalSharedAssemblies)
        {
            if (!_discoveryOptions.AdditionalSharedAssemblies.Contains(assembly))
                _discoveryOptions.AdditionalSharedAssemblies.Add(assembly);
        }
    }

    /// <summary>插件 ID 是否已被任何已装载句柄占用（含未接受的重复副本）。</summary>
    public bool ContainsPluginId(string pluginId)
        => _handles.Any(handle => string.Equals(handle.Descriptor.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>被接受进入宿主生命周期的句柄；重复 ID 副本不在其中。</summary>
    public IReadOnlyList<StartupPluginLoadHandle> AcceptedHandles => _acceptedHandles;

    /// <summary>全部已装载句柄（含未接受的重复副本），供诊断与测试读取；卸载后仍保留引用。</summary>
    public IReadOnlyList<StartupPluginLoadHandle> AllHandles => _handles;

    /// <summary>发现阶段失败诊断（含必需与可选插件）。</summary>
    public IReadOnlyList<PluginLoadFailure> Failures => _failures;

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
                "插件 Id 已由先前的 AddStartupPlugins 调用注册，本次发现的副本被跳过。")
            {
                Required = plugin.Required,
            });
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
    /// 发现阶段存在必需插件失败时阻断宿主构建：聚合异常列出每个失败的插件 ID、阶段与异常类型。
    /// </summary>
    public void ThrowIfRequiredFailures()
    {
        var required = _failures.Where(failure => failure.Required).ToList();
        if (required.Count > 0)
            throw PluginAssemblyFailures.Required(required);
    }

    /// <summary>
    /// 记录可选插件在装配阶段（ConfigureServices / 服务容器构建）的失败：
    /// 句柄迁移到 Faulted 并移出被接受集合，宿主继续启动。
    /// </summary>
    public void RecordOptionalFailure(StartupPluginLoadHandle handle, string stage, Exception exception)
    {
        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        handle.Lifecycle.MarkFrameworkStartupFailed(stage, exceptionType);
        _acceptedHandles.Remove(handle);
        _optionalFailures.Add((handle.Descriptor, stage, exceptionType));
    }

    /// <summary>输出已记录的可选插件装配失败事件（1047），不携带异常对象。</summary>
    public void LogAssemblyFailures(ILogger logger)
    {
        try
        {
            foreach (var failure in _optionalFailures)
                PluginRuntimeLog.AssemblySkipped(logger, failure.Descriptor, failure.Stage, failure.ExceptionType);
        }
        finally
        {
            _optionalFailures.Clear();
        }
    }

    /// <summary>
    /// 宿主 Build 完成后为每个被接受句柄构建独立服务容器，并登记模块到容器的映射。
    /// 必需插件容器构建失败时逆序释放已建容器并上抛：此时宿主尚未启动，
    /// 由外层装配失败路径负责释放 Host 与剩余插件资源；
    /// 可选插件失败时移出被接受集合并返回，由调用方摘除目录入口后宿主继续启动。
    /// </summary>
    public IReadOnlyList<StartupPluginLoadHandle> BuildServiceContainers(IServiceProvider hostServices,
        PluginServiceRegistry registry)
    {
        _serviceRegistry = registry;
        var built = new List<StartupPluginLoadHandle>(_acceptedHandles.Count);
        var dropped = new List<StartupPluginLoadHandle>();
        try
        {
            foreach (var handle in _acceptedHandles.ToArray())
            {
                try
                {
                    var container = handle.ModuleContainer
                        ?? throw new InvalidOperationException($"插件 {handle.Descriptor.Id} 缺少服务注册收集器。");
                    handle.AttachPluginServices(container.Build(hostServices));
                    built.Add(handle);
                }
                catch (Exception exception)
                {
                    if (handle.Required)
                        throw PluginAssemblyFailures.Required(
                            PluginAssemblyFailures.ContainerStage, handle.Descriptor, exception);

                    RecordOptionalFailure(handle, PluginAssemblyFailures.ContainerStage, exception);
                    dropped.Add(handle);
                }
            }

            registry.Populate(_acceptedHandles);
            return dropped;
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

    public PluginCatalog CreateCatalog() => new(_plugins, _failures);

    /// <summary>全部已装载句柄的状态快照；发现失败仍由 <see cref="IPluginCatalog.Failures"/> 提供。</summary>
    public IReadOnlyList<PluginStateSnapshot> CreateSnapshots()
        => _handles.Select(handle => new PluginStateSnapshot(
            handle.Descriptor.Id,
            handle.Descriptor.Version,
            handle.Lifecycle.Phase,
            _acceptedHandles.Contains(handle),
            handle.Lifecycle.StartupResult,
            handle.Lifecycle.HostStartFailure,
            handle.Lifecycle.StopOutcome,
            handle.Lifecycle.CleanupOutcome)).ToList();

    public PluginResourceCatalog CreateResourceCatalog() => new(_acceptedHandles);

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
