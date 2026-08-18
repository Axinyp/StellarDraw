using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;

namespace WhiteBoard.Client.ViewModels;

/// <summary>
/// Shell 可展示的页面值状态，不暴露 legacy 页面模型。
/// </summary>
public sealed record WorkspacePageViewState(
    string Id,
    string Title,
    string Background,
    int Index,
    long Revision);

/// <summary>
/// 展示产品工作区只读状态的首页 ViewModel。
/// 只持有产品 DTO，不保存 legacy Session、PageModel 或 plugin 句柄。
/// </summary>
public sealed partial class ClientHomeViewModel : ObservableObject
{
    private readonly IWhiteboardApplicationFacade _facade;

    [ObservableProperty]
    private IReadOnlyList<WorkspacePageViewState> _pages = Array.Empty<WorkspacePageViewState>();

    [ObservableProperty]
    private WorkspacePageViewState? _currentPage;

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

    /// <summary>
    /// 创建产品工作区 ViewModel。
    /// </summary>
    /// <param name="facade">只返回产品 DTO 的应用 facade。</param>
    /// <param name="documentStore">可选的产品文档存储。</param>
    /// <param name="filePicker">可选的产品文件选择器。</param>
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

    /// <summary>
    /// 从产品 facade 刷新当前工作区快照。
    /// </summary>
    /// <param name="cancellationToken">取消当前刷新操作的令牌。</param>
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

    /// <summary>
    /// 绑定到刷新按钮的最小产品命令。
    /// </summary>
    [RelayCommand]
    private Task RefreshWorkspaceAsync() => RefreshAsync();

    private void ApplySnapshot(WorkspaceSnapshotDto workspace)
    {
        Pages = workspace.Pages
            .Select(page => new WorkspacePageViewState(
                page.Id,
                page.Title,
                page.Background,
                page.Index,
                page.Revision))
            .ToArray();
        CurrentPage = Pages.FirstOrDefault(page =>
            page.Id == workspace.CurrentPageId);
        Revision = workspace.Revision;
        CanUndo = workspace.History.CanUndo;
        CanRedo = workspace.History.CanRedo;
        UndoStatus = CanUndo ? "可用" : "不可用";
        RedoStatus = CanRedo ? "可用" : "不可用";
        WorkspaceMessage = $"工作区已更新 · {workspace.Pages.Count} 个页面";
    }

    private static string GetFailureMessage(ProductErrorCode? errorCode) =>
        errorCode switch
        {
            ProductErrorCode.OperationCancelled => "工作区刷新已取消。",
            ProductErrorCode.RuntimeUnavailable => "白板运行时当前不可用。",
            ProductErrorCode.OperationTimedOut => "工作区刷新超时。",
            _ => "工作区暂时无法加载，请查看应用日志。",
        };
}
