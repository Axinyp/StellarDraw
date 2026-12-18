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
internal sealed class PluginModuleContainer(string pluginId) : IPluginModuleContainer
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

        var scope = hostServices.GetRequiredService<CollaborationHub>().Create(pluginId);
        try
        {
            // 向每个容器注入专属门面而非宿主实例；由包装器先排空回调再释放 DI。
            _services.AddSingleton<IMessageBus>(scope);
            _services.AddSingleton<ICommandRegistry>(scope);
            _services.AddSingleton<IInteractionService>(scope);
            _services.AddSingleton<IBackgroundTasks>(scope);
            return new PluginServiceContainer(_services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true }), scope);
        }
        catch
        {
            scope.CloseAsync().GetAwaiter().GetResult();
            throw;
        }
    }

    private static bool IsHostOwnedContract(Type serviceType)
        => serviceType == typeof(ILoggerFactory)
            || serviceType == typeof(IMessageBus)
            || serviceType == typeof(ICommandRegistry)
            || serviceType == typeof(IInteractionService)
            || serviceType == typeof(IBackgroundTasks)
            || serviceType == typeof(IConfiguration)
            || serviceType == typeof(IHostEnvironment)
            || serviceType == typeof(IHostApplicationLifetime)
            || (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>));
}

internal sealed class PluginServiceContainer(ServiceProvider provider, CollaborationScope scope) : IPluginServiceContainer, IKeyedServiceProvider
{
    internal void Activate() => scope.Activate();
    internal Task DeactivateAsync() => scope.CloseAsync();

    public object? GetService(Type serviceType) => provider.GetService(serviceType);

    public object? GetKeyedService(Type serviceType, object? serviceKey)
        => provider.GetKeyedService(serviceType, serviceKey);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
        => provider.GetRequiredKeyedService(serviceType, serviceKey);

    /// <summary>
    /// 同步入口转异步释放：与 Generic Host 的 <c>Dispose</c> 语义一致。
    /// 默认 DI 的同步 <c>Dispose</c> 遇到仅实现 <see cref="IAsyncDisposable"/> 的已解析服务会抛出
    /// 并中断该容器内剩余释放，而句柄此时已清空容器引用，后续异步路径无法补做。
    /// <para>
    /// 线程契约：本入口阻塞当前线程等待异步释放。不得在 WPF UI 线程上同步调用——
    /// 依赖 <c>Dispatcher</c> 的释放续体需要该线程继续泵消息，会与阻塞等待互相卡死。
    /// WPF 宿主的停机路径统一使用 <see cref="DisposeAsync"/>，或在线程池上有界等待；
    /// 本入口只服务非 UI 线程上的同步释放调用。
    /// </para>
    /// </summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await DeactivateAsync().ConfigureAwait(false);
        await provider.DisposeAsync().ConfigureAwait(false);
    }
}
