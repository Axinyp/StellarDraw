using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件专属服务容器（内部契约）。
/// 与宿主根容器相互隔离，仅白名单宿主服务被转发；句柄按宿主清理路径选择同步或异步释放。
/// </summary>
internal interface IPluginServiceContainer : IServiceProvider, IDisposable, IAsyncDisposable;

/// <summary>
/// 插件服务注册收集器契约；测试可替换为记录型实现以验证回滚顺序。
/// </summary>
internal interface IPluginModuleContainer
{
    IServiceCollection Services { get; }

    IPluginServiceContainer Build(IServiceProvider hostServices);
}

/// <summary>
/// 单个插件的服务注册收集与容器构建。
/// 插件模块的 <c>ConfigureServices</c> 写入本容器的独立集合而不是宿主根集合，
/// 因此插件服务无法从 <c>host.Services</c> 解析，插件之间也互不可见。
/// </summary>
internal sealed class PluginModuleContainer : IPluginModuleContainer
{
    private readonly ServiceCollection _services = new();
    private int _built;

    public IServiceCollection Services => _services;

    /// <summary>
    /// 构建插件 ServiceProvider。
    /// 白名单契约由宿主独占：插件对同名服务的注册（含封闭 <see cref="ILogger{T}"/>）在构建前剔除，
    /// 因此无论插件如何注册，解析结果都是宿主实例或宿主工厂创建的日志器；
    /// <see cref="ServiceProviderOptions.ValidateOnBuild"/> 让缺失依赖在宿主构建阶段失败，
    /// 而不是推迟到首次解析时才暴露。
    /// </summary>
    public IPluginServiceContainer Build(IServiceProvider hostServices)
    {
        ArgumentNullException.ThrowIfNull(hostServices);
        if (Interlocked.Exchange(ref _built, 1) != 0)
            throw new InvalidOperationException("插件服务容器只能构建一次。");

        for (var index = _services.Count - 1; index >= 0; index--)
        {
            if (IsHostOwnedContract(_services[index].ServiceType))
                _services.RemoveAt(index);
        }

        _services.AddSingleton(hostServices.GetRequiredService<ILoggerFactory>());
        _services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        _services.AddSingleton(hostServices.GetRequiredService<IConfiguration>());
        _services.AddSingleton(hostServices.GetRequiredService<IHostEnvironment>());
        _services.AddSingleton(hostServices.GetRequiredService<IHostApplicationLifetime>());

        return new PluginServiceContainer(_services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true }));
    }

    private static bool IsHostOwnedContract(Type serviceType)
        => serviceType == typeof(ILoggerFactory)
            || serviceType == typeof(IConfiguration)
            || serviceType == typeof(IHostEnvironment)
            || serviceType == typeof(IHostApplicationLifetime)
            || (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>));
}

internal sealed class PluginServiceContainer(ServiceProvider provider) : IPluginServiceContainer
{
    public object? GetService(Type serviceType) => provider.GetService(serviceType);

    public void Dispose() => provider.Dispose();

    public ValueTask DisposeAsync() => provider.DisposeAsync();
}
