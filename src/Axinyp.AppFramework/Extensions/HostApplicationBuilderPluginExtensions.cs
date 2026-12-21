using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Internal.Plugins;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Plugins;

namespace Axinyp.AppFramework.Extensions;

/// <summary>HostApplicationBuilder 的启动期插件发现扩展。</summary>
public static class HostApplicationBuilderPluginExtensions
{
    /// <summary>
    /// 扫描指定根目录中的插件子目录。发现和模块注册均发生在 Host.Build 前。
    /// <para>
    /// 失败隔离边界：清单校验、依赖解析与程序集装载阶段的失败只记录到
    /// <see cref="IPluginCatalog"/>，不阻断其他插件或宿主启动。
    /// 已成功装载模块的 <c>ConfigureServices</c> 与运行时生命周期（Initialize/Start/Stop）
    /// 与宿主内置模块同等对待：其失败会使宿主构建或启动失败——启动期插件是受信代码，
    /// 装配阶段的异常意味着部署本身已损坏，静默跳过只会把故障推迟到更难诊断的运行期。
    /// </para>
    /// <para>
    /// 服务隔离：插件模块的注册写入插件专属容器，宿主根容器不解析插件服务，
    /// 插件之间也互不可见；宿主只按白名单转发日志、配置、宿主环境与宿主生命周期。
    /// </para>
    /// </summary>
    public static HostApplicationBuilder AddStartupPluginsFromDirectory(this HostApplicationBuilder builder,
        string pluginDirectory, Action<PluginDiscoveryOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginDirectory);
        return builder.AddStartupPlugins(options =>
        {
            options.PluginDirectories.Add(pluginDirectory);
            configure?.Invoke(options);
        });
    }

    /// <summary>
    /// 发现启动期插件并把其模块暂存到现有 ModuleRegistry。
    /// 插件模块的 <c>ConfigureServices</c> 写入各自的插件服务容器，宿主根容器只能解析白名单共享服务；
    /// 插件之间默认互不可见。
    /// </summary>
    public static HostApplicationBuilder AddStartupPlugins(this HostApplicationBuilder builder,
        Action<PluginDiscoveryOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.AddModularHosting();
        // 终结性装配失败的 builder 已丢弃暂存模块并释放插件句柄：必须在发现/装载前拒绝，
        // 否则新插件会登记在一个无法再构建的 builder 上，且没有释放路径。
        EnsureBuilderAcceptsRegistrations(builder);

        var configured = new PluginDiscoveryOptions();
        configure(configured);
        // 配置回调可能重入并终结或装配该 builder，发现前必须重新校验，
        // 避免新运行时写入失效状态或登记到无人负责释放的普通 Host 上。
        EnsureBuilderAcceptsRegistrations(builder);
        // 在执行插件代码前固定相对根目录，运行期不能受工作目录变化影响。
        var options = new PluginDiscoveryOptions();
        foreach (var path in configured.PluginDirectories)
        {
            var root = PluginPaths.Normalize(path);
            if (!options.PluginDirectories.Any(existing => PluginPaths.SameDirectory(existing, root)))
                options.PluginDirectories.Add(root);
        }
        foreach (var assembly in configured.AdditionalSharedAssemblies)
            options.AdditionalSharedAssemblies.Add(assembly);
        var (catalog, runtime, diagnostics) = StartupPluginDiscoverer.Discover(options);
        // 发现过程会执行插件构造函数；构造函数经共享宿主回调重入并构建同一 builder 时，
        // 返回的宿主并不拥有本轮发现的运行时。转移所有权前复查：已失效/已装配的 builder
        // 不得登记本轮运行时（否则句柄没有宿主负责释放），并立即释放本轮运行时。
        try
        {
            EnsureBuilderAcceptsRegistrations(builder);
        }
        catch (Exception exception)
        {
            try
            {
                runtime.Dispose();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "插件发现期间 builder 已失效，释放本轮插件运行时失败。", exception, cleanupFailure);
            }

            throw;
        }

        var state = StartupPluginStateStore.GetOrCreate(builder);
        state.MergeDiscoveryOptions(options);
        var acceptedHandles = state.Add(catalog, runtime, diagnostics);
        foreach (var handle in acceptedHandles)
        {
            var container = new PluginModuleContainer(handle.Descriptor.Id);
            handle.AttachModuleContainer(container);
            var target = new PluginModuleTarget(handle, container);
            foreach (var module in handle.Modules)
                builder.AddModuleWithServiceTarget(module, target);
        }
        return builder;
    }

    /// <summary>
    /// 模块注册表失效/已装配，或服务集合已被普通 <c>Build()</c> 冻结时，
    /// 后续插件句柄没有宿主负责释放，必须在发现前拒绝。
    /// </summary>
    private static void EnsureBuilderAcceptsRegistrations(HostApplicationBuilder builder)
    {
        HostApplicationBuilderExtensions.GetOrCreateModuleRegistry(builder).EnsureUsable();
        if (builder.Services.IsReadOnly)
            throw new InvalidOperationException("宿主服务集合已冻结（已调用 Build），不能再装载插件。");
    }
}
