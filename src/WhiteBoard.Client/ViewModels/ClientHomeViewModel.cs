using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;

namespace WhiteBoard.Client.ViewModels;

/// <summary>Shell 可展示的页面值状态，不暴露 legacy 页面模型。</summary>
public sealed record WorkspacePageViewState(
    string Id,
    string Title,
    string Background,
    int Index,
    long Revision);

/// <summary>
/// 展示产品工作区状态的首页 ViewModel。
/// 只持有产品 DTO，不保存 legacy Session、PageModel 或 plugin 句柄。
/// </summary>
public sealed partial class ClientHomeViewModel : ObservableObject
{
    private readonly IWhiteboardApplicationFacade _facade;
    private bool _isApplyingSnapshot;

    [ObservableProperty]
    private IReadOnlyList<WorkspacePageViewState> _pages = Array.Empty<WorkspacePageViewState>();

    [ObservableProperty]
    private WorkspacePageViewState? _currentPage;

    [ObservableProperty]
    private string? _selectedPageId;

    [ObservableProperty]
    private long _revision;

    [ObservableProperty]
    private bool _canUndo;

    [ObservableProperty]
    private bool _canRedo;

    [ObservableProperty]
    private string _undoStatus = "不可用";

    [ObservableProperty]
    private string _redoStatus = "不可用";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _workspaceMessage = "正在加载正式白板工作区…";

    [ObservableProperty]
    private DocumentViewModel? _document;

    /// <summary>创建产品工作区 ViewModel。</summary>
    internal ClientHomeViewModel(
        IWhiteboardApplicationFacade facade,
        IWhiteboardDocumentStore? documentStore = null,
        IWhiteboardFilePicker? filePicker = null)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        if (documentStore is not null && filePicker is not null)
        {
            Document = new DocumentViewModel(_facade, documentStore, filePicker);
            Document.DocumentReplaced += (_, _) => _ = RefreshAsync();
        }
    }

    /// <summary>从产品 facade 刷新当前工作区快照。</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading)
            return;

        IsLoading = true;
        try
        {
            var result = await _facade.CaptureWorkspaceAsync(cancellationToken)
                .ConfigureAwait(true);
            if (!result.Succeeded || result.Value is null)
            {
                WorkspaceMessage = GetFailureMessage(result.ErrorCode);
                return;
            }

            ApplySnapshot(result.Value);
            if (Document is not null)
                await Document.EnsureInitialCheckpointAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.OperationCancelled);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private Task RefreshWorkspaceAsync() => RefreshAsync();

    [RelayCommand]
    private Task CreateNewDocumentAsync() => RunWorkspaceOperationAsync(
        _facade.CreateNewDocumentAsync,
        result => Document?.ResetForNewDocument(result.ContentStamp));

    [RelayCommand]
    private Task AddPageAsync() => RunWorkspaceOperationAsync(_facade.AddPageAsync);

    [RelayCommand]
    private Task SelectPageAsync() =>
        string.IsNullOrWhiteSpace(SelectedPageId)
            ? Task.CompletedTask
            : RunWorkspaceOperationAsync(
                token => _facade.SelectPageAsync(SelectedPageId, token),
                restoreWorkspaceOnFailure: true);

    [RelayCommand]
    private Task UndoAsync() => RunWorkspaceOperationAsync(_facade.UndoAsync);

    [RelayCommand]
    private Task RedoAsync() => RunWorkspaceOperationAsync(_facade.RedoAsync);

    partial void OnSelectedPageIdChanged(string? value)
    {
        if (!_isApplyingSnapshot && !string.IsNullOrWhiteSpace(value))
            _ = SelectPageAsync();
    }

    private async Task RunWorkspaceOperationAsync(
        Func<CancellationToken, Task<ApplicationResult<WorkspaceOperationResultDto>>> operation,
        Action<WorkspaceOperationResultDto>? success = null,
        bool restoreWorkspaceOnFailure = false)
    {
        if (IsLoading)
            return;

        IsLoading = true;
        try
        {
            var result = await operation(CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded || result.Value is null)
            {
                WorkspaceMessage = GetFailureMessage(result.ErrorCode);
                if (restoreWorkspaceOnFailure)
                    await RestoreWorkspaceAsync().ConfigureAwait(true);
                return;
            }

            ApplySnapshot(result.Value.Workspace);
            if (result.Value.ContentChanged)
                Document?.ObserveContentMutation(result.Value.ContentStamp);
            success?.Invoke(result.Value);
        }
        catch (OperationCanceledException)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.OperationCancelled);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task RestoreWorkspaceAsync()
    {
        var snapshot = await _facade.CaptureWorkspaceAsync().ConfigureAwait(true);
        if (snapshot.Succeeded && snapshot.Value is not null)
        {
            var failureMessage = WorkspaceMessage;
            ApplySnapshot(snapshot.Value);
            WorkspaceMessage = failureMessage;
        }
    }

    private void ApplySnapshot(WorkspaceSnapshotDto workspace)
    {
        _isApplyingSnapshot = true;
        try
        {
            Pages = workspace.Pages
                .Select(page => new WorkspacePageViewState(
                    page.Id,
                    page.Title,
                    page.Background,
                    page.Index,
                    page.Revision))
                .ToArray();
            CurrentPage = Pages.FirstOrDefault(page => page.Id == workspace.CurrentPageId);
            SelectedPageId = workspace.CurrentPageId;
            Revision = workspace.Revision;
            CanUndo = workspace.History.CanUndo;
            CanRedo = workspace.History.CanRedo;
            UndoStatus = CanUndo ? "可用" : "不可用";
            RedoStatus = CanRedo ? "可用" : "不可用";
            WorkspaceMessage = $"工作区已更新 · {workspace.Pages.Count} 个页面";
        }
        finally
        {
            _isApplyingSnapshot = false;
        }
    }

    private static string GetFailureMessage(ProductErrorCode? errorCode) =>
        errorCode switch
        {
            ProductErrorCode.OperationCancelled => "工作区操作已取消。",
            ProductErrorCode.PageNotFound => "页面已不存在，已恢复当前工作区状态。",
            ProductErrorCode.RuntimeUnavailable => "白板运行时当前不可用。",
            ProductErrorCode.OperationTimedOut => "工作区操作超时。",
            _ => "工作区暂时无法更新，请查看应用日志。",
        };
}
