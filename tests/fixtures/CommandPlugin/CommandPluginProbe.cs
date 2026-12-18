using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CommandPlugin;

/// <summary>通过共享契约发布命令，不向宿主暴露插件类型。</summary>
public sealed class CommandPluginProbe : IModule, IAsyncModuleLifecycle
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var messages = context.Services.GetRequiredService<IMessageBus>();
        context.Services.GetRequiredService<ICommandRegistry>().Register(
            new("probe.open", "Open", CommandPlacement.Menu | CommandPlacement.Navigation,
                IconKey: "icon", Shortcut: new("P")), token => messages.PublishAsync("opened", token));
        return Task.CompletedTask;
    }
}
