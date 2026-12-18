using Axinyp.AppFramework.Abstractions.Diagnostics;
using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Internal;
using Axinyp.AppFramework.Internal.Plugins;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Abstractions.Modules;

namespace Axinyp.AppFramework.Extensions;

/// <summary>
/// <see cref="IServiceCollection"/> 上的模块化宿主注册扩展。
/// </summary>
public static class HostingServiceCollectionExtensions
{
    /// <summary>
    /// 注册模块化宿主核心服务。该方法幂等，可安全多次调用。
    /// 模块目录会在 <c>BuildModularHost</c> 前被替换，因此即使没有模块，宿主也能正常运行。
    /// </summary>
    public static IServiceCollection AddModularHosting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IApplicationExceptionReporter, ApplicationExceptionReporter>();
        services.TryAddSingleton<CollaborationHub>();
        services.TryAddSingleton<IMessageBus>(sp => sp.GetRequiredService<CollaborationHub>().Host);
        services.TryAddSingleton<ICommandRegistry>(sp => sp.GetRequiredService<CollaborationHub>().Host);
        services.TryAddSingleton<IInteractionService>(sp => sp.GetRequiredService<CollaborationHub>().Host);
        services.TryAddSingleton<IBackgroundTasks>(sp => sp.GetRequiredService<CollaborationHub>().Host);
        services.TryAddSingleton<ApplicationLifetime>();
        services.TryAddSingleton<Axinyp.AppFramework.Abstractions.Lifecycle.IApplicationLifetime>(
            sp => sp.GetRequiredService<ApplicationLifetime>());
        services.TryAddSingleton<IModuleCatalog>(new ModuleCatalog([]));
        services.TryAddSingleton<FrameworkStartupResult>();
        services.TryAddSingleton<IFrameworkDiagnostics, FrameworkDiagnostics>();
        services.TryAddSingleton(new PluginServiceRegistry());
        // 订阅注册表登记为具体类型：PluginAwareHost 清理时直接取它退订，
        // 避免为了找到框架协调器而枚举全部 IHostedService（会触发宿主/用户注册的工厂）。
        services.TryAddSingleton<LifetimeSubscriptionRegistry>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, FrameworkHostedLifecycleService>());
        return services;
    }

    /// <summary>
    /// 立即执行模块服务注册的低层入口。
    /// 它不参与全局依赖排序，也不自动接入模块运行时生命周期；
    /// 常规宿主应优先使用 <c>HostApplicationBuilder.AddModule</c> + <c>BuildModularHost</c>。
    /// </summary>
    public static IServiceCollection AddModule(this IServiceCollection services,
        IConfiguration configuration, IModule module)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(module);
        module.ConfigureServices(services, configuration);
        return services;
    }

    /// <summary>
    /// 检查单例是否俘获了作用域服务（captive dependency）。
    /// 返回问题描述列表；空集合表示未发现问题。
    /// </summary>
    public static IReadOnlyList<string> ValidateServiceLifetimes(this IServiceCollection services)
        => ServiceLifetimeValidator.Validate(services).Select(i => i.ToString()).ToList();
}
