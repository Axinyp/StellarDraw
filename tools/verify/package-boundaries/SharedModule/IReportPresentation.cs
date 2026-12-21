// Consumer-owned contract for this experiment, not a new framework API.
public enum ExportFormat { Pdf, Svg }

public interface IReportPresentation
{
    // Null means the user dismissed the dialog. Token cancellation remains exceptional.
    Task<ExportFormat?> ChooseFormatAsync(CancellationToken token);

    // False means navigation was vetoed. Technical failures must not look like a veto.
    Task<bool> OpenPreviewAsync(ExportFormat format, CancellationToken token);
}
