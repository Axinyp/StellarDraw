namespace WhiteBoard.Client.Application.Document;

internal sealed record FileSelection(string Path, string DisplayName);

internal interface IWhiteboardFilePicker
{
    Task<FileSelection?> PickOpenFileAsync(
        CancellationToken cancellationToken = default);

    Task<FileSelection?> PickSaveFileAsync(
        string? suggestedFileName,
        CancellationToken cancellationToken = default);

    Task<FileSelection?> PickImageFileAsync(
        CancellationToken cancellationToken = default);
}
