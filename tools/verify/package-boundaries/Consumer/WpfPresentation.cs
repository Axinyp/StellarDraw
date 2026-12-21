#if WPF_ADAPTER
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Wpf;
using Axinyp.AppFramework.Wpf.Extensions;
using Microsoft.Extensions.DependencyInjection;

internal sealed class WpfPresentation : IReportPresentation, IDisposable
{
    private const string Region = "Reports";
    private readonly ProbeWindow _owner = new();
    private readonly ContentControl _content = new();
    private IDisposable? _registration;
    private INavigationService _navigation = null!;
    private IDialogService _dialogs = null!;

    public ExportFormat? Current => (_content.Content as FrameworkElement)?.DataContext switch
    {
        Editor => null,
        Preview preview => preview.Format,
        _ => throw new InvalidOperationException("The active view was lost.")
    };

    public static void Configure(IServiceCollection services)
    {
        services.AddWpfPresentation();
        services.AddTransient<Editor>().AddTransient<Preview>().AddTransient<FormatDialog>();
        services.AddView<Editor, ContentControl>();
        services.AddView<Preview, ContentControl>();
        services.AddView<FormatDialog, ProbeWindow>();
    }

    public async Task InitializeAsync(IServiceProvider services)
    {
        _navigation = services.GetRequiredService<INavigationService>();
        _dialogs = services.GetRequiredService<IDialogService>();
        _registration = services.GetRequiredService<IRegionManager>().RegisterRegion(Region, _content);
        _owner.Content = _content;
        _owner.Show();
        if (!(await _navigation.NavigateAsync<Editor>(Region)).Succeeded)
            throw new InvalidOperationException("Editor navigation failed.");
    }

    public async Task<ExportFormat?> ChooseFormatAsync(CancellationToken token)
    {
        var result = await _dialogs.ShowDialogAsync<FormatDialog>(_owner,
            new DialogParameters { ["default"] = ExportFormat.Pdf }, token);
        if (result.Result != true) return null;
        return result.Payload is ExportFormat format ? format : throw new InvalidOperationException("Invalid payload.");
    }

    public async Task<bool> OpenPreviewAsync(ExportFormat format, CancellationToken token)
    {
        var result = await _navigation.NavigateAsync<Preview>(Region, format, token);
        if (result.Succeeded) return true;
        if (result.Cancelled && result.FailureKind == NavigationFailureKind.Cancelled &&
            result.DiagnosticCode == "navigation.cancelled" && result.EventId == 1101) return false;
        if (result.FailureKind == NavigationFailureKind.EnteringLifecycle &&
            result.ExceptionType == typeof(PreviewFailedException).FullName) throw new PreviewFailedException();
        throw new InvalidOperationException($"Unexpected navigation failure: {result}");
    }

    public void Dispose()
    {
        _registration?.Dispose();
        _owner.Close();
    }

    private sealed class Editor(Scenario scenario) : IConfirmNavigation
    {
        public ValueTask<bool> ConfirmNavigationAsync(NavigationContext context, CancellationToken cancellationToken)
        {
            scenario.NavigationAttempts++;
            return ValueTask.FromResult(scenario.AllowNavigation);
        }
    }

    private sealed class Preview(Scenario scenario) : INavigationAware
    {
        public ExportFormat Format { get; private set; }
        public Task OnNavigatedToAsync(NavigationContext context, CancellationToken cancellationToken)
        {
            if (scenario.FailPreview) throw new PreviewFailedException();
            Format = (ExportFormat)context.Parameter!;
            return Task.CompletedTask;
        }
        public Task OnNavigatedFromAsync(NavigationContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FormatDialog(Scenario scenario) : IDialogAware
    {
        public event EventHandler<IDialogResult>? RequestClose;
        public void OnDialogOpened(DialogParameters parameters)
        {
            if (parameters["default"] is not ExportFormat.Pdf) throw new InvalidOperationException("Missing default.");
            scenario.DialogsOpened++;
            scenario.DuringChoice?.Invoke();
            RequestClose?.Invoke(this, scenario.Choice is { } format ? DialogResult.Ok(format) : DialogResult.Cancel());
        }
        public bool CanCloseDialog() => true;
        public void OnDialogClosed() => scenario.DialogsClosed++;
    }

    private sealed class ProbeWindow : Window
    {
        public ProbeWindow()
        {
            ShowInTaskbar = ShowActivated = false;
            Opacity = 0;
            Width = Height = 1;
        }
    }

    public static Task RunOnDispatcherAsync(Func<Task> run)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var operation = dispatcher.InvokeAsync(async () =>
                {
                    try { await run(); }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                });
                Dispatcher.Run();
                operation.Task.Unwrap().GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
#endif
