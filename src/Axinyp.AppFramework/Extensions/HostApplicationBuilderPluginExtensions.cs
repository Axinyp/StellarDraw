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

        var options = new PluginDiscoveryOptions();
        configure(options);
        var (catalog, runtime, diagnostics) = StartupPluginDiscoverer.Discover(options);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var acceptedHandles = state.Add(catalog, runtime, diagnostics);
        foreach (var handle in acceptedHandles)
        {
            var container = new PluginModuleContainer();
            handle.AttachModuleContainer(container);
            foreach (var module in handle.Modules)
                builder.AddModuleWithServiceTarget(module, container.Services);
        }
        return builder;
    }
}
