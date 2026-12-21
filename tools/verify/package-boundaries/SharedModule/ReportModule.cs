using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// Compile once against the portable contracts. Neither host recompiles this module.
public sealed class ReportModule : IModule, IAsyncModuleLifecycle
{
    public const string CommandId = "reports.export";
    private IDisposable? _command;

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        var commands = context.Services.GetRequiredService<ICommandRegistry>();
        var presentation = context.Services.GetRequiredService<IReportPresentation>();
        var interactions = context.Services.GetRequiredService<IInteractionService>();
        _command = commands.Register(new(CommandId, "Export"), async token =>
        {
            if (!await interactions.ConfirmAsync(new("Report", "Export?"), token)) return;
            var format = await presentation.ChooseFormatAsync(token);
            if (format is null) return;
            token.ThrowIfCancellationRequested();
            if (await presentation.OpenPreviewAsync(format.Value, token))
                await interactions.NotifyAsync(new($"Preview: {format}"), token);
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        _command?.Dispose();
        return Task.CompletedTask;
    }
}
