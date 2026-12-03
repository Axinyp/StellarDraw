using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Startup;

namespace Axinyp.AppFramework.Tests;

/// <summary>
/// 「可成功加载的启动期插件」fixture：插件相关测试会把本测试程序集复制进插件目录
/// 作为入口程序集，本类型即其中唯一公开的 <see cref="IModule"/> 实现。
/// 生命周期行为由插件目录中的标记文件驱动，避免为每种失败场景引入新的模块类型。
/// </summary>
public sealed class SampleStartupPluginModule : IModule, IAsyncModuleLifecycle
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        if (File.Exists(Marker("fail-configure-services.on")))
            throw new InvalidOperationException("插件模块 ConfigureServices 失败（测试注入）。");

        if (File.Exists(Marker("fail-startup-task.on")))
            services.AddSingleton<IStartupTask>(new ThrowingStartupTask());
    }

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-initialize.on")))
            throw new InvalidOperationException("插件模块 Initialize 失败（测试注入）。");
        return Task.CompletedTask;
    }

    public Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-start.on")))
            throw new InvalidOperationException("插件模块 Start 失败（测试注入）。");
        return Task.CompletedTask;
    }

    public Task StopAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-stop.on")))
            throw new InvalidOperationException("插件模块 Stop 失败（测试注入）。");
        return Task.CompletedTask;
    }

    internal static string Marker(string name)
        => Path.Combine(Path.GetDirectoryName(typeof(SampleStartupPluginModule).Assembly.Location)!, name);

    internal static void WriteMarker(string directory, string name)
        => File.WriteAllText(Path.Combine(directory, name), "1");

    private sealed class ThrowingStartupTask : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("插件 StartupTask 失败（测试注入）。");
    }
}
