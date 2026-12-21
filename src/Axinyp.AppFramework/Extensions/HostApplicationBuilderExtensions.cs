using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Internal;
using Axinyp.AppFramework.Internal.Plugins;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Extensions;

/// <summary>
/// <see cref="HostApplicationBuilder"/> 上的模块化宿主装配扩展。
/// 这一层只负责“构建前收集信息”：
/// <list type="number">
/// <item><description>缓存待注册模块；</description></item>
/// <item><description>在最终 Build 前统一做依赖排序与重复校验；</description></item>
/// <item><description>把排序后的模块按稳定顺序写回 DI 容器；</description></item>
/// <item><description>必要时把启动期插件发现结果一起并入最终宿主。</description></item>
/// </list>
/// 这样可以避免调用方在多个位置分散注册模块时，顺序受调用时机影响而变得不可预测。
/// </summary>
public static class HostApplicationBuilderExtensions
{
    // HostApplicationBuilder 没有公开 Properties；这里用弱表保存暂存模块，
    // 既避免额外包装 builder，也避免因为静态字典强引用而延长 builder 生命周期。
    private static readonly ConditionalWeakTable<HostApplicationBuilder, ModuleRegistry> ModuleRegistries = new();

    /// <summary>
    /// 注册模块化宿主核心服务并初始化模块注册表。
    /// 该方法本身不会立即执行模块的 <c>ConfigureServices</c>，
    /// 只是在 builder 上建立“稍后统一装配”的前置条件。
    /// </summary>
    public static HostApplicationBuilder AddModularHosting(this HostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddModularHosting();
        _ = GetOrCreateModuleRegistry(builder);
        return builder;
    }

    /// <summary>
    /// 暂存一个无参构造模块。
    /// 这里只记录“有哪些模块”，不立刻调用模块代码；
    /// 真正的依赖排序、重复校验和服务注册会在 <see cref="BuildModularHost"/> 时统一完成。
    /// </summary>
    public static HostApplicationBuilder AddModule<TModule>(this HostApplicationBuilder builder)
        where TModule : IModule, new()
        => builder.AddModule(new TModule());

    /// <summary>
    /// 暂存一个模块实例。
    /// 模块必须在 Host.Build 前加入，不能在运行时再修改容器，
    /// 否则会破坏 Generic Host 已构建完成后的服务一致性与生命周期假设。
    /// </summary>
    public static HostApplicationBuilder AddModule(this HostApplicationBuilder builder, IModule module)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(module);
        GetOrCreateModuleRegistry(builder).Add(module);
        GetOrCreateStagingMarker(builder.Services).StagedCount++;
        return builder;
    }

    /// <summary>
    /// 暂存一个模块，并把其 <c>ConfigureServices</c> 定向到插件专属服务集合。
    /// 插件模块与宿主模块共享同一次依赖排序，但注册不会写入宿主根容器。
    /// </summary>
    internal static HostApplicationBuilder AddModuleWithServiceTarget(this HostApplicationBuilder builder,
        IModule module, PluginModuleTarget target)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(target);
        GetOrCreateModuleRegistry(builder).Add(module, target);
        GetOrCreateStagingMarker(builder.Services).StagedCount++;
        return builder;
    }

    /// <summary>
    /// 完成模块装配并构建 Generic Host。
    /// 调用流程固定为：
    /// <list type="number">
    /// <item><description>补齐模块化宿主核心服务；</description></item>
    /// <item><description>取出此前暂存的模块集合；</description></item>
    /// <item><description>执行依赖校验、稳定拓扑排序，并按顺序调用每个模块的 <c>ConfigureServices</c>；</description></item>
    /// <item><description>把冻结后的 <see cref="IModuleCatalog"/> 写入容器，供运行时生命周期与诊断层读取；</description></item>
    /// <item><description>若存在启动期插件状态，则把插件目录结果并入最终宿主并返回可感知插件生命周期的 Host 包装器。</description></item>
    /// </list>
    /// 返回的宿主会拒绝从自身在途协作回调内停止或释放；请在回调返回后由外层协调退出。
    /// 该方法是“模块世界”进入“运行时世界”的唯一入口，调用后不应再继续追加模块或插件。
    /// </summary>
    public static IHost BuildModularHost(this HostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddModularHosting();

        // 模块回调内重入构建不属于「可重试的装配失败」：内层构建可能先成功，
        // 外层失败后的清理会释放内层宿主正在使用的插件状态，因此必须在拥有清理责任的 try 之前拒绝。
        var registry = GetOrCreateModuleRegistry(builder);
        registry.EnsureNotMaterializing();
        // 已装配的 builder 再次构建同样不得进入清理区：失败分支会释放首个宿主正在使用的插件状态。
        registry.EnsureNotMaterialized();

        var hasPluginState = StartupPluginStateStore.TryGet(builder, out var pluginState) && pluginState is not null;
        IHost? host = null;
        ModuleCatalog? moduleCatalog = null;
        PluginCatalog? pluginCatalog = null;
        PluginResourceCatalog? pluginResourceCatalog = null;
        try
        {
            // 发现阶段存在必需插件失败时在装配任何模块前阻断宿主构建，聚合异常列明插件 ID、阶段与异常类型。
            if (hasPluginState) pluginState!.ThrowIfRequiredFailures();

            var (modules, moduleFailures) = GetOrCreateModuleRegistry(builder)
                .Materialize(builder.Services, builder.Configuration);
            moduleCatalog = new ModuleCatalog(modules);
            builder.Services.Replace(ServiceDescriptor.Singleton<IModuleCatalog>(moduleCatalog));
            GetOrCreateStagingMarker(builder.Services).Materialized = true;

            if (hasPluginState)
            {
                pluginCatalog = pluginState!.CreateCatalog();
                pluginResourceCatalog = pluginState.CreateResourceCatalog();
                foreach (var failure in moduleFailures)
                {
                    // 可选插件 ConfigureServices 失败：记入 Faulted 并摘除目录入口，宿主继续构建。
                    pluginState.RecordOptionalFailure(failure.Handle, failure.Stage, failure.Exception);
                    pluginCatalog.RemoveRuntime(failure.Handle.Descriptor.Id);
                    pluginResourceCatalog.RemoveRuntime(failure.Handle);
                }

                var catalog = pluginCatalog;
                var resources = pluginResourceCatalog;
                builder.Services.Replace(ServiceDescriptor.Singleton<IPluginCatalog>(catalog));
                builder.Services.Replace(ServiceDescriptor.Singleton<IPluginResourceCatalog>(resources));
                // 运行期插件服务按需创建：未解析时不产生实例，也不参与宿主释放顺序。
                builder.Services.Replace(ServiceDescriptor.Singleton<IPluginLifecycleService>(serviceProvider =>
                    new PluginLifecycleService(
                        pluginState,
                        moduleCatalog!,
                        catalog,
                        resources,
                        serviceProvider,
                        builder.Configuration,
                        serviceProvider.GetRequiredService<Abstractions.Lifecycle.IApplicationLifetime>(),
                        serviceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping,
                        serviceProvider.GetRequiredService<LifetimeSubscriptionRegistry>(),
                        serviceProvider.GetRequiredService<ILoggerFactory>()
                            .CreateLogger("Axinyp.AppFramework.PluginLifecycle"))));
            }

            host = builder.Build();
            var collaboration = host.Services.GetRequiredService<CollaborationHub>();

            if (hasPluginState)
            {
                var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
                pluginState!.LogFailures(loggerFactory.CreateLogger("Axinyp.AppFramework.PluginDiscovery"));
                // 插件服务容器必须在 Host 存活时构建：白名单服务取自宿主根容器，
                // 必需插件构建失败会在内部逆序释放已建容器后上抛，落入外层装配失败清理；
                // 可选插件构建失败只摘除该插件入口，宿主继续启动。
                var dropped = pluginState.BuildServiceContainers(
                    host.Services, GetPluginServiceRegistry(builder.Services));
                foreach (var handle in dropped)
                {
                    foreach (var module in handle.Modules)
                    {
                        var registration = moduleCatalog!.Modules
                            .FirstOrDefault(candidate => ReferenceEquals(candidate.Module, module));
                        if (registration is not null) moduleCatalog.RemoveRuntime(registration);
                    }
                    pluginCatalog!.RemoveRuntime(handle.Descriptor.Id);
                    pluginResourceCatalog!.RemoveRuntime(handle);
                }
                pluginState.LogAssemblyFailures(loggerFactory.CreateLogger("Axinyp.AppFramework.PluginDiscovery"));
                host = new PluginAwareHost(host, pluginState);
            }

            var built = new CollaborationHost(host, collaboration);
            host = null;
            return built;
        }
        catch (Exception exception)
        {
            // 装配已终止：先切断目录对模块实例的引用（宿主可能尚未创建，DI 无法代劳），
            // 再释放已创建的 Host 与插件资源，最后上抛原始异常。
            moduleCatalog?.ReleaseModules();

            // 装配或 Build 中途失败时，已加载的插件 ALC 不能依赖 GC 兜底：
            // 先释放已创建的 Host（DI 拥有其服务），再确定性卸载插件资源，最后上抛原始异常。
            List<Exception>? cleanupFailures = null;
            try { host?.Dispose(); }
            catch (Exception cleanup) { (cleanupFailures ??= []).Add(cleanup); }

            if (hasPluginState)
            {
                // 依赖排序失败发生在目录创建之前，暂存表仍持有插件模块；
                // 插件句柄已随本次失败释放，必须丢弃暂存记录并禁止复用该 builder。
                GetOrCreateModuleRegistry(builder).Discard();

                var outcome = cleanupFailures is null ? PluginCleanupOutcome.Success : PluginCleanupOutcome.Failed;
                try { pluginState!.Dispose(outcome); }
                catch (Exception cleanup) { (cleanupFailures ??= []).Add(cleanup); }
            }

            if (cleanupFailures is not null)
                throw new AggregateException("模块化宿主装配失败后的清理未完成。", [exception, .. cleanupFailures]);

            throw;
        }
    }

    internal static ModuleRegistry GetOrCreateModuleRegistry(HostApplicationBuilder builder)
        => ModuleRegistries.GetValue(builder, _ => new ModuleRegistry());

    private static ModuleStagingMarker GetOrCreateStagingMarker(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(ModuleStagingMarker) &&
                descriptor.ImplementationInstance is ModuleStagingMarker existing)
                return existing;
        }

        var marker = new ModuleStagingMarker();
        services.AddSingleton(marker);
        return marker;
    }

    private static PluginServiceRegistry GetPluginServiceRegistry(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(PluginServiceRegistry) &&
                descriptor.ImplementationInstance is PluginServiceRegistry existing)
                return existing;
        }

        // AddModularHosting 总会注册该单例；走到这里说明服务集合被外部改写，直接 fail-fast。
        throw new InvalidOperationException("插件服务注册表尚未注册，无法完成宿主构建。");
    }
}
