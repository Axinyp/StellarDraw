using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.IO;
using System.Windows.Media;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.Application.Input;
using WhiteBoard.Client.Application.Operations;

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
    private readonly IProductOperationCoordinator _coordinator;
    private readonly IWhiteboardFilePicker? _filePicker;
    private readonly object _selectionSync = new();
    private bool _isApplyingSnapshot;
    private string? _pendingPageId;
    private string? _activePageId;
    private Task? _selectionWorker;
    private long _selectionIntent;
    private long _appliedSequence;
    private int _activeOperations;

    [ObservableProperty]
    private IReadOnlyList<WorkspacePageViewState> _pages = Array.Empty<WorkspacePageViewState>();

    [ObservableProperty]
    private WorkspacePageViewState? _currentPage;

    [ObservableProperty]
    private object? _currentCanvas;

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

    /// <summary>可选笔型。</summary>
    public IReadOnlyList<PenKindOption> PenKindOptions { get; } =
    [
        new(ProductPenKind.Pen, "画笔"),
        new(ProductPenKind.Highlighter, "荧光笔"),
        new(ProductPenKind.Marker, "马克笔"),
    ];

    /// <summary>固定八色板。</summary>
    public IReadOnlyList<PenColorOption> PenColors { get; } =
    [
        new("黑色", Color.FromArgb(0xFF, 0x00, 0x00, 0x00)),
        new("红色", Color.FromArgb(0xFF, 0xE5, 0x39, 0x35)),
        new("橙色", Color.FromArgb(0xFF, 0xFB, 0x8C, 0x00)),
        new("黄色", Color.FromArgb(0xFF, 0xFD, 0xD8, 0x35)),
        new("绿色", Color.FromArgb(0xFF, 0x43, 0xA0, 0x47)),
        new("蓝色", Color.FromArgb(0xFF, 0x1E, 0x88, 0xE5)),
        new("紫色", Color.FromArgb(0xFF, 0x8E, 0x24, 0xAA)),
        new("棕色", Color.FromArgb(0xFF, 0x6D, 0x4C, 0x41)),
    ];

    /// <summary>当前笔型，作用于之后提交的新笔迹。</summary>
    [ObservableProperty]
    private ProductPenKind _selectedPenKind = ProductPenKind.Pen;

    /// <summary>当前笔色，作用于之后提交的新笔迹。</summary>
    [ObservableProperty]
    private PenColorOption _selectedPenColor;

    /// <summary>当前笔宽（文档像素），作用于之后提交的新笔迹。</summary>
    [ObservableProperty]
    private double _strokeThickness = 3;

    /// <summary>文本插入浮层是否打开。</summary>
    [ObservableProperty]
    private bool _isTextInputOpen;

    /// <summary>文本插入浮层中的待提交内容。</summary>
    [ObservableProperty]
    private string _textInputContent = string.Empty;

    /// <summary>创建产品工作区 ViewModel。</summary>
    internal ClientHomeViewModel(
        IWhiteboardApplicationFacade facade,
        IWhiteboardDocumentStore? documentStore = null,
        IWhiteboardFilePicker? filePicker = null,
        IProductOperationCoordinator? coordinator = null)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _coordinator = coordinator ?? new ProductOperationCoordinator();
        _filePicker = filePicker;
        _selectedPenColor = PenColors[0];
        if (documentStore is not null && filePicker is not null)
        {
            Document = new DocumentViewModel(_facade, documentStore, filePicker, _coordinator);
            Document.DocumentReplaced += OnDocumentReplaced;
        }
    }

    /// <summary>从产品 facade 刷新当前工作区快照。</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        BeginOperation();
        try
        {
            var coordinated = await _coordinator.ExecuteAsync(
                () => _facade.CaptureWorkspaceAsync(cancellationToken),
                cancellationToken: cancellationToken).ConfigureAwait(true);
            var result = coordinated.Value;
            if (!result.Succeeded || result.Value is null)
            {
                WorkspaceMessage = GetFailureMessage(result.ErrorCode);
                return;
            }

            if (coordinated.Sequence >= _appliedSequence)
            {
                _appliedSequence = coordinated.Sequence;
                ApplySnapshot(result.Value);
            }

            if (Document is not null)
                await Document.EnsureInitialCheckpointAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.OperationCancelled);
        }
        catch (Exception)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.InternalFailure);
        }
        finally
        {
            EndOperation();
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
    private Task SelectPageAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedPageId))
            return Task.CompletedTask;

        QueueSelection(SelectedPageId);
        lock (_selectionSync)
            return _selectionWorker ?? Task.CompletedTask;
    }

    [RelayCommand]
    private Task UndoAsync() => RunWorkspaceOperationAsync(_facade.UndoAsync);

    [RelayCommand]
    private Task RedoAsync() => RunWorkspaceOperationAsync(_facade.RedoAsync);

    /// <summary>提交一条完整笔迹；快照与脏标记由权威工作区结果驱动。</summary>
    internal Task CommitInkStrokeAsync(IReadOnlyList<ProductInkPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var style = new ProductStrokeStyleDto(
            ToCanvasPenKind(SelectedPenKind),
            ToArgb(SelectedPenColor.Color),
            (float)Math.Clamp(StrokeThickness, 1, ProductDocumentLimits.MaxStrokeThickness));
        var stroke = new ProductStrokeInputDto(
            points.Select(static point =>
                new ProductStrokePointDto(point.X, point.Y, point.Pressure)).ToArray(),
            style);
        return RunWorkspaceOperationAsync(token => _facade.CommitStrokeAsync(stroke, token));
    }

    /// <summary>擦除文档坐标处的对象；快照与脏标记由权威工作区结果驱动。</summary>
    internal Task EraseAtAsync(float x, float y) =>
        RunWorkspaceOperationAsync(token => _facade.EraseAtAsync(x, y, token));

    /// <summary>替换当前选择；选择变化不产生内容变更与脏标记。</summary>
    internal Task SetSelectionAsync(IReadOnlyList<string> objectIds) =>
        RunWorkspaceOperationAsync(token => _facade.SetSelectionAsync(objectIds, token));

    /// <summary>按文档坐标偏移移动当前选择。</summary>
    internal Task MoveSelectionAsync(float dx, float dy) =>
        RunWorkspaceOperationAsync(token => _facade.MoveSelectionAsync(dx, dy, token));

    /// <summary>把当前选择中的对象调整到目标边界。</summary>
    internal Task ResizeSelectionAsync(IReadOnlyList<ProductObjectBoundsDto> bounds) =>
        RunWorkspaceOperationAsync(token => _facade.ResizeSelectionAsync(bounds, token));

    /// <summary>绕文档坐标轴心旋转当前选择。</summary>
    internal Task RotateSelectionAsync(float angleDegrees, float pivotX, float pivotY) =>
        RunWorkspaceOperationAsync(
            token => _facade.RotateSelectionAsync(angleDegrees, pivotX, pivotY, token));

    [RelayCommand]
    private Task DeleteSelectionAsync() => RunWorkspaceOperationAsync(_facade.DeleteSelectionAsync);

    [RelayCommand]
    private void OpenTextInput()
    {
        TextInputContent = string.Empty;
        IsTextInputOpen = true;
    }

    [RelayCommand]
    private void CancelTextInput() => IsTextInputOpen = false;

    [RelayCommand]
    private Task ConfirmTextInputAsync()
    {
        var content = TextInputContent.Trim();
        if (string.IsNullOrWhiteSpace(content))
            return Task.CompletedTask;

        IsTextInputOpen = false;
        var canvasSize = (CurrentCanvas as CanvasSnapshotDto)?.CanvasSize;
        var centerX = canvasSize is null ? 0f : canvasSize.Width / 2;
        var centerY = canvasSize is null ? 0f : canvasSize.Height / 2;
        var style = new ProductTextStyleDto(
            "Microsoft YaHei",
            DefaultTextFontSize,
            Bold: false,
            Italic: false,
            ToArgb(SelectedPenColor.Color));
        var input = new ProductTextInputDto(content, centerX, centerY, style);
        return RunWorkspaceOperationAsync(
            token => _facade.InsertTextAsync(input, token));
    }

    [RelayCommand]
    private async Task InsertImageAsync()
    {
        if (_filePicker is null)
        {
            WorkspaceMessage = "当前环境不支持选择图片文件。";
            return;
        }

        FileSelection? selection;
        try
        {
            selection = await _filePicker.PickImageFileAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.InternalFailure);
            return;
        }

        if (selection is null)
            return;

        var fileInfo = new FileInfo(selection.Path);
        if (!fileInfo.Exists)
        {
            WorkspaceMessage = "所选图片文件不存在。";
            return;
        }

        if (fileInfo.Length is 0 or > ProductDocumentLimits.MaxCanvasImageBytes)
        {
            WorkspaceMessage = "图片文件为空或超过 20 MB 上限。";
            return;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(selection.Path).ConfigureAwait(true);
        }
        catch (Exception)
        {
            WorkspaceMessage = "无法读取所选图片文件。";
            return;
        }

        var canvasSize = (CurrentCanvas as CanvasSnapshotDto)?.CanvasSize;
        var centerX = canvasSize is null ? 0f : canvasSize.Width / 2;
        var centerY = canvasSize is null ? 0f : canvasSize.Height / 2;
        var input = new ProductImageInputDto(bytes, centerX, centerY);
        await RunWorkspaceOperationAsync(
            token => _facade.InsertImageAsync(input, token)).ConfigureAwait(true);
    }

    partial void OnSelectedPageIdChanged(string? value)
    {
        if (_isApplyingSnapshot && !string.IsNullOrWhiteSpace(value))
            return;

        if (string.IsNullOrWhiteSpace(value))
            return;

        QueueSelection(value);
    }

    private void QueueSelection(string pageId)
    {
        lock (_selectionSync)
        {
            if (string.Equals(_pendingPageId, pageId, StringComparison.Ordinal) ||
                (string.IsNullOrWhiteSpace(_pendingPageId) &&
                 string.Equals(_activePageId, pageId, StringComparison.Ordinal)) ||
                (_selectionWorker is null &&
                 string.Equals(CurrentPage?.Id, pageId, StringComparison.Ordinal)))
                return;

            _pendingPageId = pageId;
            _selectionIntent++;
            _selectionWorker ??= ConsumePendingSelectionAsync();
        }
    }

    private async Task ConsumePendingSelectionAsync()
    {
        try
        {
            while (true)
            {
                string? pageId;
                long intent;
                lock (_selectionSync)
                {
                    pageId = _pendingPageId;
                    _pendingPageId = null;
                    intent = _selectionIntent;
                }

                if (string.IsNullOrWhiteSpace(pageId))
                    return;

                try
                {
                    lock (_selectionSync)
                        _activePageId = pageId;

                    await SelectPageCoreAsync(pageId, intent).ConfigureAwait(true);
                }
                finally
                {
                    lock (_selectionSync)
                        _activePageId = null;
                }
            }
        }
        catch (Exception)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.InternalFailure);
        }
        finally
        {
            lock (_selectionSync)
            {
                _selectionWorker = null;
                if (!string.IsNullOrWhiteSpace(_pendingPageId))
                    _selectionWorker = ConsumePendingSelectionAsync();
            }
        }
    }

    private async Task SelectPageCoreAsync(string pageId, long intent)
    {
        await RunWorkspaceOperationAsync(
            token => _facade.SelectPageAsync(pageId, token),
            restoreWorkspaceOnFailure: true,
            applyResult: intent == Interlocked.Read(ref _selectionIntent)).ConfigureAwait(true);
    }

    private async Task RunWorkspaceOperationAsync(
        Func<CancellationToken, Task<ApplicationResult<WorkspaceOperationResultDto>>> operation,
        Action<WorkspaceOperationResultDto>? success = null,
        bool restoreWorkspaceOnFailure = false,
        bool applyResult = true)
    {
        BeginOperation();
        try
        {
            var coordinated = await _coordinator.ExecuteAsync(
                () => operation(CancellationToken.None),
                result => result.Succeeded && result.Value?.ContentChanged == true).ConfigureAwait(true);
            var result = coordinated.Value;
            if (!result.Succeeded || result.Value is null)
            {
                WorkspaceMessage = GetFailureMessage(result.ErrorCode);
                if (restoreWorkspaceOnFailure)
                    await RestoreWorkspaceAsync().ConfigureAwait(true);
                return;
            }

            if (applyResult && coordinated.Sequence >= _appliedSequence)
            {
                _appliedSequence = coordinated.Sequence;
                ApplySnapshot(result.Value.Workspace);
                if (result.Value.ContentChanged)
                    Document?.ObserveContentMutation(result.Value.ContentStamp);
                success?.Invoke(result.Value);
            }
        }
        catch (OperationCanceledException)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.OperationCancelled);
        }
        catch (Exception)
        {
            WorkspaceMessage = GetFailureMessage(ProductErrorCode.InternalFailure);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RestoreWorkspaceAsync()
    {
        var snapshot = await _coordinator.ExecuteAsync(
            () => _facade.CaptureWorkspaceAsync()).ConfigureAwait(true);
        if (snapshot.Value.Succeeded && snapshot.Value.Value is not null)
        {
            var failureMessage = WorkspaceMessage;
            if (snapshot.Sequence >= _appliedSequence)
            {
                _appliedSequence = snapshot.Sequence;
                ApplySnapshot(snapshot.Value.Value);
            }
            WorkspaceMessage = failureMessage;
        }
    }

    private void OnDocumentReplaced(object? sender, WorkspaceOperationResultDto result)
    {
        _appliedSequence = _coordinator.CurrentSequence;
        ApplySnapshot(result.Workspace);
    }

    private void BeginOperation()
    {
        _activeOperations++;
        IsLoading = true;
    }

    private void EndOperation()
    {
        _activeOperations--;
        IsLoading = _activeOperations != 0;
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
            CurrentCanvas = workspace.CurrentCanvas;
            // 已有排队的新页选择时，不让旧快照回显覆盖用户最新意图。
            bool hasPendingSelection;
            lock (_selectionSync)
                hasPendingSelection = !string.IsNullOrWhiteSpace(_pendingPageId);
            if (!hasPendingSelection)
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

    private const float DefaultTextFontSize = 24f;

    private static CanvasPenKind ToCanvasPenKind(ProductPenKind penKind) => penKind switch
    {
        ProductPenKind.Highlighter => CanvasPenKind.Highlighter,
        ProductPenKind.Marker => CanvasPenKind.Marker,
        _ => CanvasPenKind.Pen,
    };

    private static uint ToArgb(Color color) =>
        (uint)((color.A << 24) | (color.R << 16) | (color.G << 8) | color.B);

    private static string GetFailureMessage(ProductErrorCode? errorCode) =>
        errorCode switch
        {
            ProductErrorCode.OperationCancelled => "工作区操作已取消。",
            ProductErrorCode.DocumentInvalid => "文件内容或参数无效，已忽略本次操作。",
            ProductErrorCode.PageNotFound => "页面已不存在，已恢复当前工作区状态。",
            ProductErrorCode.RuntimeUnavailable => "白板运行时当前不可用。",
            ProductErrorCode.OperationTimedOut => "工作区操作超时。",
            _ => "工作区暂时无法更新，请查看应用日志。",
        };
}
