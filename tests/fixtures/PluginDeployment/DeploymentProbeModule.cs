using Axinyp.AppFramework.Abstractions.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PluginDeployment.Private;

namespace PluginDeployment;

/// <summary>
/// 部署形态探针：以发布包（含 deps.json 与本地依赖副本）加载，
/// 输出各共享程序集与私有依赖的实际解析位置，供宿主探针比对。
/// </summary>
public sealed class DeploymentProbeModule : IModule, IAsyncModuleLifecycle
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
    }

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var outputPath = Environment.GetEnvironmentVariable("AXINYP_DEPLOYMENT_PROBE_OUTPUT")
            ?? throw new InvalidOperationException("AXINYP_DEPLOYMENT_PROBE_OUTPUT is not set.");

        var lines = new[]
        {
            $"module={typeof(IModule).Assembly.Location}",
            $"logging={typeof(ILogger).Assembly.Location}",
            $"hosting={typeof(IHostEnvironment).Assembly.Location}",
            $"di={typeof(IServiceCollection).Assembly.Location}",
            $"configuration={typeof(IConfiguration).Assembly.Location}",
            $"private={typeof(DeploymentPrivateProbe).Assembly.Location}",
            $"private-value={DeploymentPrivateProbe.Value}",
            $"entry={typeof(DeploymentProbeModule).Assembly.Location}"
        };

        File.WriteAllLines(outputPath, lines);
        return Task.CompletedTask;
    }

    public Task StartAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
