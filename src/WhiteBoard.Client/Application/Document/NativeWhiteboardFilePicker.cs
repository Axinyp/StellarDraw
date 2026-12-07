using System.IO;
using Microsoft.Win32;

namespace WhiteBoard.Client.Application.Document;

internal sealed class NativeWhiteboardFilePicker : IWhiteboardFilePicker
{
    private const string Filter = "星绘白板文档 (*.whiteboard)|*.whiteboard|所有文件 (*.*)|*.*";

    private const string ImageFilter =
        "图片 (*.png;*.jpg;*.jpeg;*.gif;*.bmp)|*.png;*.jpg;*.jpeg;*.gif;*.bmp|所有文件 (*.*)|*.*";

    public Task<FileSelection?> PickOpenFileAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new OpenFileDialog
        {
            AddExtension = true,
            CheckFileExists = true,
            Filter = Filter,
            DefaultExt = ".whiteboard",
            Multiselect = false,
            Title = "打开白板文档",
        };
        var result = dialog.ShowDialog(System.Windows.Application.Current?.MainWindow);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(result == true
            ? new FileSelection(dialog.FileName, Path.GetFileName(dialog.FileName))
            : null);
    }

    public Task<FileSelection?> PickSaveFileAsync(
        string? suggestedFileName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new SaveFileDialog
        {
            AddExtension = true,
            Filter = Filter,
            DefaultExt = ".whiteboard",
            OverwritePrompt = true,
            FileName = NormalizeSuggestedFileName(suggestedFileName),
            Title = "保存白板文档",
        };
        var result = dialog.ShowDialog(System.Windows.Application.Current?.MainWindow);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(result == true
            ? new FileSelection(dialog.FileName, Path.GetFileName(dialog.FileName))
            : null);
    }

    public Task<FileSelection?> PickImageFileAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new OpenFileDialog
        {
            CheckFileExists = true,
            Filter = ImageFilter,
            Multiselect = false,
            Title = "插入图片",
        };
        var result = dialog.ShowDialog(System.Windows.Application.Current?.MainWindow);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(result == true
            ? new FileSelection(dialog.FileName, Path.GetFileName(dialog.FileName))
            : null);
    }

    private static string NormalizeSuggestedFileName(string? suggestedFileName)
    {
        if (string.IsNullOrWhiteSpace(suggestedFileName))
            return "未命名.whiteboard";
        return Path.GetExtension(suggestedFileName).Length == 0
            ? suggestedFileName + ".whiteboard"
            : suggestedFileName;
    }
}
