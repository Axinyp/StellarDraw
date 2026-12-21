#if WITH_HOST
// Inputs and observations belong to the host, not to the portable business module.
internal sealed class Scenario
{
    public ExportFormat? Choice { get; set; }
    public Action? DuringChoice { get; set; }
    public bool AllowNavigation { get; set; }
    public bool FailPreview { get; set; }
    public int DialogsOpened { get; set; }
    public int DialogsClosed { get; set; }
    public int NavigationAttempts { get; set; }
}

internal sealed class PreviewFailedException() : Exception("Preview entry failed");

#if !WPF_ADAPTER
internal sealed class HeadlessPresentation(Scenario scenario) : IReportPresentation
{
    public ExportFormat? Current { get; private set; }

    public Task<ExportFormat?> ChooseFormatAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        scenario.DialogsOpened++;
        try
        {
            scenario.DuringChoice?.Invoke();
            return Task.FromResult(scenario.Choice);
        }
        finally { scenario.DialogsClosed++; }
    }

    public Task<bool> OpenPreviewAsync(ExportFormat format, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        scenario.NavigationAttempts++;
        if (!scenario.AllowNavigation) return Task.FromResult(false);
        if (scenario.FailPreview) throw new PreviewFailedException();
        Current = format;
        return Task.FromResult(true);
    }
}
#endif
#endif
