using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
#if WPF_ADAPTER
using Axinyp.AppFramework.Abstractions.Wpf;
using Presentation = WpfPresentation;
#else
using Presentation = HeadlessPresentation;
#endif

internal static class HostProbe
{
    public static async Task RunAsync()
    {
        var builder = Host.CreateApplicationBuilder().AddModularHosting().AddModule<ReportModule>();
        var scenario = new Scenario();
        builder.Services.AddSingleton(scenario);
        builder.Services.AddSingleton<IReportPresentation, Presentation>();
#if WPF_ADAPTER
        WpfPresentation.Configure(builder.Services);
#endif
        using var host = builder.BuildModularHost();
        var presentation = (Presentation)host.Services.GetRequiredService<IReportPresentation>();
#if WPF_ADAPTER
        await presentation.InitializeAsync(host.Services);
#endif
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        var interactions = host.Services.GetRequiredService<IInteractionService>();
        var notices = new List<string>();
        using var subscription = host.Services.GetRequiredService<IMessageBus>().Subscribe<AppNotification>((n, _) =>
        {
            notices.Add(n.Message);
            return Task.CompletedTask;
        });
        await host.StartModularHostAsync();
        try
        {
#if WPF_ADAPTER
            var surface = host.Services.GetRequiredService<IWpfCommandSurface>();
            if (!surface.CreateCommand(ReportModule.CommandId).CanExecute(null))
                throw new InvalidOperationException("WPF could not bind the shared command.");
#endif
            await ExecuteAsync();
            CheckUnchanged("default denial", 0, 0);
            using var answer = interactions.RegisterConfirmation((_, _) => Task.FromResult(true));
            await ExecuteAsync();
            CheckUnchanged("dismissed dialog", 1, 0);

            scenario.Choice = ExportFormat.Svg;
            using var cancellation = new CancellationTokenSource();
            scenario.DuringChoice = cancellation.Cancel;
            try
            {
                await ExecuteAsync(cancellation.Token);
                throw new InvalidOperationException("Expected cancellation during selection.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally { scenario.DuringChoice = null; }
            CheckUnchanged("cancelled operation", 2, 0);

            await ExecuteAsync();
            CheckUnchanged("navigation veto", 3, 1);
            scenario.AllowNavigation = true;
            scenario.FailPreview = true;
            try
            {
                await ExecuteAsync();
                throw new InvalidOperationException("A technical failure must not be silently dismissed.");
            }
            catch (PreviewFailedException) { }
            CheckUnchanged("failed preview", 4, 2);

            scenario.FailPreview = false;
            await ExecuteAsync();
            if (presentation.Current != ExportFormat.Svg || !notices.SequenceEqual(["Preview: Svg"]) ||
                scenario.DialogsOpened != 5 || scenario.DialogsClosed != 5 || scenario.NavigationAttempts != 3)
                throw new InvalidOperationException("Retry must commit the selected format and notify exactly once.");
        }
        finally
        {
            await host.StopModularHostAsync();
        }
        if (commands.CanExecute(ReportModule.CommandId))
            throw new InvalidOperationException("Command still active after stop.");
        Console.WriteLine($"{presentation.GetType().Name}: deny, dismiss, cancel, veto, fail, retry, stop passed");

        async Task ExecuteAsync(CancellationToken token = default)
        {
            if (!await commands.ExecuteAsync(ReportModule.CommandId, token))
                throw new InvalidOperationException("Command unavailable.");
        }

        void CheckUnchanged(string stage, int dialogs, int attempts)
        {
            if (presentation.Current != null || notices.Count != 0 || scenario.DialogsOpened != dialogs ||
                scenario.DialogsClosed != dialogs || scenario.NavigationAttempts != attempts ||
                !commands.CanExecute(ReportModule.CommandId))
                throw new InvalidOperationException($"Unexpected state after {stage}.");
        }
    }
}
