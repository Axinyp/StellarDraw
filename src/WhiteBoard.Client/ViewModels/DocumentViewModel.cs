using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.Application.Operations;

namespace WhiteBoard.Client.ViewModels;

/// <summary>
/// Shell 可绑定的产品文档命令和文件状态，不暴露 legacy 文档模型。
/// </summary>
public sealed partial class DocumentViewModel : ObservableObject
{
    private readonly IWhiteboardApplicationFacade _facade;
    private readonly IWhiteboardDocumentStore _store;
    private readonly IWhiteboardFilePicker _picker;
    private readonly IProductOperationCoordinator _coordinator;
    private string? _contentCheckpoint;
    private int _activeOperations;

    [ObservableProperty]
    private string? _currentPath;

    [ObservableProperty]
    private string _displayName = "未命名白板";

    [ObservableProperty]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _documentMessage = "尚未打开文档。";

    internal DocumentViewModel(
        IWhiteboardApplicationFacade facade,
        IWhiteboardDocumentStore store,
        IWhiteboardFilePicker picker,
        IProductOperationCoordinator? coordinator = null)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _picker = picker ?? throw new ArgumentNullException(nameof(picker));
        _coordinator = coordinator ?? new ProductOperationCoordinator();
    }

    internal event EventHandler<WorkspaceOperationResultDto>? DocumentReplaced;

    [RelayCommand]
    private Task OpenAsync() => RunExclusiveAsync(OpenCoreAsync);

    [RelayCommand]
    private Task SaveAsync() => RunExclusiveAsync(SaveCoreAsync);

    [RelayCommand]
    private Task SaveAsAsync() => RunExclusiveAsync(SaveAsCoreAsync);

    internal async Task EnsureInitialCheckpointAsync(CancellationToken cancellationToken = default)
    {
        if (_contentCheckpoint is not null)
            return;

        var coordinated = await _coordinator.ExecuteAsync(
            () => _facade.CaptureContentStampAsync(cancellationToken),
            cancellationToken: cancellationToken).ConfigureAwait(true);
        var stamp = coordinated.Value;
        if (stamp.Succeeded && stamp.Value is not null)
            SetContentCheckpoint(stamp.Value);
    }

    internal void ObserveContentMutation(string contentStamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentStamp);
        HasUnsavedChanges = !string.Equals(
            _contentCheckpoint,
            contentStamp,
            StringComparison.Ordinal);
    }

    internal void ResetForNewDocument(string contentStamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentStamp);
        CurrentPath = null;
        DisplayName = "未命名白板";
        SetContentCheckpoint(contentStamp);
        DocumentMessage = "已创建新文档。";
    }

    private async Task OpenCoreAsync(CancellationToken cancellationToken)
    {
        var selection = await _picker.PickOpenFileAsync(cancellationToken)
            .ConfigureAwait(true);
        if (selection is null)
            return;

        var package = await _store.ReadAsync(selection.Path, cancellationToken)
            .ConfigureAwait(true);
        if (!package.Succeeded || package.Value is null)
        {
            SetFailureMessage(package.ErrorCode);
            return;
        }

        var replace = await _facade.ReplacePackageAsync(package.Value, cancellationToken)
            .ConfigureAwait(true);
        if (!replace.Succeeded || replace.Value is null)
        {
            SetFailureMessage(replace.ErrorCode);
            return;
        }

        SetDocumentPath(selection);
        SetContentCheckpoint(replace.Value.ContentStamp);
        _coordinator.AdvanceGeneration();
        DocumentMessage = $"已打开：{DisplayName}";
        DocumentReplaced?.Invoke(this, replace.Value);
    }

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(CurrentPath))
        {
            await SaveAsCoreAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        await SaveToPathAsync(CurrentPath, cancellationToken).ConfigureAwait(true);
    }

    private async Task SaveAsCoreAsync(CancellationToken cancellationToken)
    {
        var selection = await _picker.PickSaveFileAsync(DisplayName, cancellationToken)
            .ConfigureAwait(true);
        if (selection is null)
            return;

        if (await SaveToPathAsync(selection.Path, cancellationToken).ConfigureAwait(true)
            is not DocumentSaveStatus.Failed and not DocumentSaveStatus.WrittenForSupersededDocument)
            SetDocumentPath(selection);
    }

    private async Task<DocumentSaveStatus> SaveToPathAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var startingGeneration = _coordinator.CurrentGeneration;
        var capture = await _facade.CapturePackageSnapshotAsync(cancellationToken)
            .ConfigureAwait(true);
        if (!capture.Succeeded || capture.Value is null)
        {
            SetFailureMessage(capture.ErrorCode);
            return DocumentSaveStatus.Failed;
        }

        var write = await _store.WriteAtomicAsync(path, capture.Value.Package, cancellationToken)
            .ConfigureAwait(true);
        if (!write.Succeeded)
        {
            SetFailureMessage(write.ErrorCode);
            return DocumentSaveStatus.Failed;
        }

        if (_coordinator.CurrentGeneration != startingGeneration)
            return DocumentSaveStatus.WrittenForSupersededDocument;

        var currentStamp = await _facade.CaptureContentStampAsync(cancellationToken)
            .ConfigureAwait(true);
        if (!currentStamp.Succeeded || currentStamp.Value is null)
        {
            HasUnsavedChanges = true;
            DocumentMessage = "文档已写入，但未能确认当前保存状态。";
            return DocumentSaveStatus.WrittenButUnverified;
        }

        if (string.Equals(capture.Value.ContentStamp, currentStamp.Value, StringComparison.Ordinal))
        {
            SetContentCheckpoint(capture.Value.ContentStamp);
            DocumentMessage = $"已保存：{Path.GetFileName(path)}";
            return DocumentSaveStatus.SavedCurrent;
        }

        ObserveContentMutation(currentStamp.Value);
        DocumentMessage = "文档已写入，但保存期间内容发生变化。";
        return DocumentSaveStatus.WrittenButContentChanged;
    }

    private async Task RunExclusiveAsync(Func<CancellationToken, Task> operation)
    {
        _activeOperations++;
        IsBusy = true;
        try
        {
            await _coordinator.ExecuteAsync(
                async () =>
                {
                    await operation(CancellationToken.None).ConfigureAwait(false);
                    return true;
                },
                _ => false).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 用户取消不覆盖已有的 workspace/document 状态。
        }
        finally
        {
            _activeOperations--;
            IsBusy = _activeOperations != 0;
        }
    }

    private void SetContentCheckpoint(string contentStamp)
    {
        _contentCheckpoint = contentStamp;
        HasUnsavedChanges = false;
    }

    private void SetDocumentPath(FileSelection selection)
    {
        CurrentPath = selection.Path;
        DisplayName = selection.DisplayName;
    }

    private void SetFailureMessage(ProductErrorCode? errorCode)
    {
        if (errorCode is ProductErrorCode.OperationCancelled)
            return;

        DocumentMessage = errorCode switch
        {
            ProductErrorCode.DocumentInvalid => "文档无效或已损坏，当前文档未改变。",
            ProductErrorCode.StorageFailure => "文档文件无法访问，请检查权限或磁盘空间。",
            ProductErrorCode.RuntimeUnavailable => "白板运行时当前不可用。",
            ProductErrorCode.OperationTimedOut => "文档操作超时。",
            _ => "文档操作失败，请查看应用日志。",
        };
    }
}

internal enum DocumentSaveStatus
{
    Failed,
    SavedCurrent,
    WrittenButContentChanged,
    WrittenButUnverified,
    WrittenForSupersededDocument,
}
