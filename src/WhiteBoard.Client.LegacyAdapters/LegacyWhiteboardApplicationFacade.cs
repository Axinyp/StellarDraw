using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Contracts.Services;
using WhiteBoard.Core.Domain;
using WhiteBoard.Core.Domain.Objects;
using WhiteBoard.Core.Services;

namespace WhiteBoard.Client.LegacyAdapters;

/// <summary>
/// 将 legacy Session 的公开快照映射为产品工作区 DTO。
/// 该 facade 不读取 plugin、View、DataContext 或 Session 私有状态。
/// </summary>
internal sealed class LegacyWhiteboardApplicationFacade : IWhiteboardApplicationFacade
{
    private readonly LegacyBoardRuntime _runtime;
    private readonly ILogger<LegacyWhiteboardApplicationFacade>? _logger;

    internal LegacyWhiteboardApplicationFacade(
        LegacyBoardRuntime runtime,
        ILogger<LegacyWhiteboardApplicationFacade>? logger = null)
    {
        _runtime = runtime;
        _logger = logger;
    }

    public async Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await _runtime.CaptureUiSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
            return ApplicationResult<WorkspaceSnapshotDto>.Success(MapWorkspace(snapshot));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard workspace snapshot capture failed.");
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    public async Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await _runtime.CapturePackageSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
            return ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto(snapshot.Package, snapshot.ContentStamp));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document capture produced invalid data.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard document package capture failed.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    public async Task<ApplicationResult<string>> CaptureContentStampAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return ApplicationResult<string>.Success(
                await _runtime.CaptureContentStampAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<string>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<string>.Failure(ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard content stamp capture failed.");
            return ApplicationResult<string>.Failure(ProductErrorCode.InternalFailure);
        }
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            token => _runtime.ReplacePackageAsync(package, token),
            "Whiteboard document package replacement failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.CreateNewDocumentAsync,
            "Whiteboard new document creation failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.AddPageAsync,
            "Whiteboard page creation failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
        string pageId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pageId))
            return Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.PageNotFound));

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.SelectPageAsync(pageId, token),
            "Whiteboard page selection failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.UndoAsync,
            "Whiteboard undo failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.RedoAsync,
            "Whiteboard redo failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
        ProductStrokeInputDto stroke,
        CancellationToken cancellationToken = default)
    {
        if (!TryMapStrokePoints(stroke, out var points) ||
            !TryMapStrokeStyle(stroke.Style, out var style))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.CommitStrokeAsync(points, style, token),
            "Whiteboard stroke commit failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
        float x,
        float y,
        CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.EraseAtAsync(x, y, token),
            "Whiteboard erase failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
        IReadOnlyList<string> objectIds,
        CancellationToken cancellationToken = default)
    {
        objectIds ??= [];
        if (objectIds.Count > ProductDocumentLimits.MaxCanvasObjectCount)
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        var ids = new Guid[objectIds.Count];
        for (var index = 0; index < ids.Length; index++)
        {
            if (!Guid.TryParse(objectIds[index], out ids[index]))
            {
                return Task.FromResult(
                    ApplicationResult<WorkspaceOperationResultDto>.Failure(
                        ProductErrorCode.DocumentInvalid));
            }
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.SetSelectionAsync(ids, token),
            "Whiteboard selection update failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
        float dx,
        float dy,
        CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.MoveSelectionAsync(dx, dy, token),
            "Whiteboard selection move failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
        IReadOnlyList<ProductObjectBoundsDto> bounds,
        CancellationToken cancellationToken = default)
    {
        if (bounds is null || bounds.Count is 0 or > ProductDocumentLimits.MaxCanvasObjectCount)
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        var updates = new (Guid Id, float X, float Y, float Width, float Height)[bounds.Count];
        for (var index = 0; index < updates.Length; index++)
        {
            var bound = bounds[index];
            if (bound is null ||
                !Guid.TryParse(bound.Id, out var id) ||
                !float.IsFinite(bound.X) || !float.IsFinite(bound.Y) ||
                !float.IsFinite(bound.Width) || !float.IsFinite(bound.Height) ||
                bound.Width <= 0 || bound.Height <= 0)
            {
                return Task.FromResult(
                    ApplicationResult<WorkspaceOperationResultDto>.Failure(
                        ProductErrorCode.DocumentInvalid));
            }

            updates[index] = (id, bound.X, bound.Y, bound.Width, bound.Height);
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.ResizeSelectionAsync(updates, token),
            "Whiteboard selection resize failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
        float angleDegrees,
        float pivotX,
        float pivotY,
        CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(angleDegrees) || !float.IsFinite(pivotX) || !float.IsFinite(pivotY))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.RotateSelectionAsync(angleDegrees, pivotX, pivotY, token),
            "Whiteboard selection rotate failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.DeleteSelectionAsync,
            "Whiteboard selection delete failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
        ProductImageInputDto image,
        CancellationToken cancellationToken = default)
    {
        if (image is null || image.Bytes is null ||
            image.Bytes.Length is 0 or > ProductDocumentLimits.MaxCanvasImageBytes ||
            !float.IsFinite(image.CenterX) || !float.IsFinite(image.CenterY))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.InsertImageAsync(image.Bytes, image.CenterX, image.CenterY, token),
            "Whiteboard image insertion failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
        ProductTextInputDto text,
        CancellationToken cancellationToken = default)
    {
        if (text is null || string.IsNullOrWhiteSpace(text.Content) ||
            text.Content.Length > ProductDocumentLimits.MaxCanvasTextCharacters ||
            !float.IsFinite(text.CenterX) || !float.IsFinite(text.CenterY) ||
            !TryMapTextStyle(text.Style, out var style))
        {
            return Task.FromResult(
                ApplicationResult<WorkspaceOperationResultDto>.Failure(
                    ProductErrorCode.DocumentInvalid));
        }

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.InsertTextAsync(text.Content, style, text.CenterX, text.CenterY, token),
            "Whiteboard text insertion failed.",
            cancellationToken);
    }

    private static bool TryMapTextStyle(
        ProductTextStyleDto? style,
        out TextStyle mapped)
    {
        if (style is null)
        {
            mapped = new TextStyle("Microsoft YaHei", 24f, false, false, 0xFF000000);
            return true;
        }

        if (string.IsNullOrWhiteSpace(style.FontFamily) ||
            style.FontFamily.Length > ProductDocumentLimits.MaxCanvasFontFamilyCharacters ||
            !float.IsFinite(style.FontSize) || style.FontSize <= 0 ||
            style.FontSize > ProductDocumentLimits.MaxCanvasTextFontSize)
        {
            mapped = null!;
            return false;
        }

        mapped = new TextStyle(
            style.FontFamily,
            style.FontSize,
            style.Bold,
            style.Italic,
            style.ColorArgb);
        return true;
    }

    private static bool TryMapStrokePoints(
        ProductStrokeInputDto stroke,
        out PressurePoint[] points)
    {
        points = [];
        if (stroke.Points is null ||
            stroke.Points.Count is < 2 or > ProductDocumentLimits.MaxCanvasStrokePointCount)
        {
            return false;
        }

        var mapped = new PressurePoint[stroke.Points.Count];
        var timestamp = Environment.TickCount64;
        for (var index = 0; index < mapped.Length; index++)
        {
            var point = stroke.Points[index];
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                !float.IsFinite(point.Pressure) || point.Pressure is < 0 or > 1)
            {
                return false;
            }

            mapped[index] = new PressurePoint(point.X, point.Y, point.Pressure, timestamp + index);
        }

        points = mapped;
        return true;
    }

    private static bool TryMapStrokeStyle(
        ProductStrokeStyleDto? style,
        out StrokeStyle mapped)
    {
        if (style is null)
        {
            mapped = new StrokeStyle(PenType.Pen, InkType.Normal, 0xFF000000, 3f);
            return true;
        }

        PenType penType;
        switch (style.PenKind)
        {
            case CanvasPenKind.Pen:
                penType = PenType.Pen;
                break;
            case CanvasPenKind.Highlighter:
                penType = PenType.Highlighter;
                break;
            case CanvasPenKind.Marker:
                penType = PenType.Marker;
                break;
            default:
                mapped = null!;
                return false;
        }

        if (!float.IsFinite(style.Thickness) || style.Thickness <= 0 ||
            style.Thickness > ProductDocumentLimits.MaxStrokeThickness)
        {
            mapped = null!;
            return false;
        }

        mapped = new StrokeStyle(penType, InkType.Normal, style.ColorArgb, style.Thickness);
        return true;
    }

    private async Task<ApplicationResult<WorkspaceOperationResultDto>> ExecuteWorkspaceOperationAsync(
        Func<CancellationToken, Task<RuntimeWorkspaceOperationResult>> operation,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await operation(cancellationToken).ConfigureAwait(false);
            return ApplicationResult<WorkspaceOperationResultDto>.Success(MapOperation(result));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document data was invalid.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardPageNotFoundException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard page was not found.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.PageNotFound);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, errorMessage);
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    private static WorkspaceOperationResultDto MapOperation(
        RuntimeWorkspaceOperationResult result) =>
        new(result.ContentChanged, MapWorkspace(result.Workspace), result.ContentStamp);

    private static WorkspaceSnapshotDto MapWorkspace(SessionUiSnapshot snapshot)
    {
        var pages = snapshot.Pages.Pages
            .Select(page => new WorkspacePageDto(
                page.Id,
                page.Title,
                page.Background,
                page.Index,
                page.Version))
            .ToArray();

        return new WorkspaceSnapshotDto(
            snapshot.Revision,
            new CanvasSizeDto(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height),
            new ReadOnlyCollection<WorkspacePageDto>(pages),
            snapshot.Pages.CurrentPageId,
            snapshot.Pages.CurrentIndex,
            new HistoryAvailabilityDto(
                snapshot.History.CanUndo,
                snapshot.History.CanRedo),
            MapCanvas(snapshot));
    }

    private static CanvasSnapshotDto MapCanvas(SessionUiSnapshot snapshot)
    {
        var canvasSize = new CanvasSizeDto(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height);
        try
        {
            var page = PageSerializer.Deserialize(
                snapshot.CurrentPage.Data,
                snapshot.CurrentPage.PageId,
                snapshot.CurrentPage.Title);
            var sourceObjects = page.GetAllObjects()
                .OrderBy(item => item.ZIndex)
                .ToArray();
            var displayObjects = MapCanvasObjects(sourceObjects, canvasSize);
            var displayedIds = new HashSet<string>(
                displayObjects.Select(item => item.Id),
                StringComparer.Ordinal);
            var selectedIds = snapshot.SelectedObjectIds
                .Select(ToProductId)
                .Where(displayedIds.Contains)
                .ToArray();
            return new CanvasSnapshotDto(
                snapshot.CurrentPage.PageId,
                snapshot.CurrentPage.Version,
                canvasSize,
                snapshot.CurrentPage.Background,
                new ReadOnlyCollection<CanvasObjectDto>(displayObjects),
                new ReadOnlyCollection<string>(selectedIds));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            return CreateInvalidCanvas(snapshot, canvasSize);
        }
    }

    private static CanvasSnapshotDto CreateInvalidCanvas(
        SessionUiSnapshot snapshot,
        CanvasSizeDto canvasSize) =>
        new(
            snapshot.CurrentPage.PageId,
            snapshot.CurrentPage.Version,
            canvasSize,
            snapshot.CurrentPage.Background,
            new ReadOnlyCollection<CanvasObjectDto>(
                [CreatePagePlaceholder(canvasSize, CanvasPlaceholderKind.InvalidContent)]));

    private static CanvasObjectDto[] MapCanvasObjects(
        IReadOnlyList<WhiteboardObject> sourceObjects,
        CanvasSizeDto canvasSize)
    {
        var isTruncated = sourceObjects.Count > ProductDocumentLimits.MaxCanvasObjectCount;
        var capacity = isTruncated
            ? ProductDocumentLimits.MaxCanvasObjectCount - 1
            : sourceObjects.Count;
        var displayObjects = new List<CanvasObjectDto>(Math.Max(0, capacity) + (isTruncated ? 1 : 0));
        foreach (var sourceObject in sourceObjects.Take(capacity))
        {
            var mapped = MapCanvasObject(sourceObject);
            if (mapped is not null)
                displayObjects.Add(mapped);
        }

        if (isTruncated)
            displayObjects.Add(CreatePagePlaceholder(canvasSize, CanvasPlaceholderKind.Truncated));
        return displayObjects.ToArray();
    }

    private static CanvasObjectDto? MapCanvasObject(WhiteboardObject sourceObject)
    {
        if (!TryCreateObjectMetadata(sourceObject, out var bounds, out var transform))
            return null;

        try
        {
            return sourceObject switch
            {
                StrokeObject stroke => MapStroke(stroke, bounds, transform),
                ShapeObject shape => MapShape(shape, bounds, transform),
                PathObject path => MapPath(path, bounds, transform),
                TextObject text => MapText(text, bounds, transform),
                ImageObject image => MapImage(image, bounds, transform),
                _ => CreatePlaceholder(sourceObject, bounds, transform, CanvasPlaceholderKind.Unsupported),
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            return CreatePlaceholder(sourceObject, bounds, transform, CanvasPlaceholderKind.InvalidContent);
        }
    }

    private static CanvasObjectDto MapStroke(
        StrokeObject stroke,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform)
    {
        if (stroke.Points.Count is < 2 or > ProductDocumentLimits.MaxCanvasStrokePointCount ||
            !float.IsFinite(stroke.Style.Thickness) || stroke.Style.Thickness <= 0)
        {
            return CreatePlaceholder(stroke, bounds, transform, CanvasPlaceholderKind.InvalidContent);
        }

        var points = stroke.Points
            .Select(point => new CanvasPointDto(point.X, point.Y))
            .ToArray();
        if (points.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y)))
            return CreatePlaceholder(stroke, bounds, transform, CanvasPlaceholderKind.InvalidContent);

        return new CanvasStrokeDto(
            ToProductId(stroke.Id),
            stroke.ZIndex,
            bounds,
            transform,
            new ReadOnlyCollection<CanvasPointDto>(points),
            new CanvasStrokeStyleDto(
                MapPenKind(stroke.Style.PenType),
                stroke.Style.ColorArgb,
                stroke.Style.Thickness,
                stroke.Style.IsFilled,
                stroke.Style.IsAntiAlias));
    }

    private static CanvasObjectDto MapShape(
        ShapeObject shape,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform)
    {
        if (!float.IsFinite(shape.StrokeWidth) || shape.StrokeWidth <= 0 ||
            !TryMapShapeKind(shape.Type, out var shapeKind))
        {
            return CreatePlaceholder(shape, bounds, transform, CanvasPlaceholderKind.InvalidContent);
        }

        return new CanvasShapeDto(
            ToProductId(shape.Id),
            shape.ZIndex,
            bounds,
            transform,
            shapeKind,
            shape.FillArgb,
            shape.StrokeArgb,
            shape.StrokeWidth,
            shape.IsFilled);
    }

    private static CanvasObjectDto MapPath(
        PathObject path,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform)
    {
        if (string.IsNullOrWhiteSpace(path.PathData) ||
            path.PathData.Length > ProductDocumentLimits.MaxCanvasPathCharacters ||
            !float.IsFinite(path.StrokeWidth) || path.StrokeWidth <= 0)
        {
            return CreatePlaceholder(path, bounds, transform, CanvasPlaceholderKind.InvalidContent);
        }

        return new CanvasPathDto(
            ToProductId(path.Id),
            path.ZIndex,
            bounds,
            transform,
            path.PathData,
            path.FillArgb,
            path.StrokeArgb,
            path.StrokeWidth,
            path.IsFilled);
    }

    private static CanvasObjectDto MapText(
        TextObject text,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform)
    {
        if (text.Content.Length > ProductDocumentLimits.MaxCanvasTextCharacters ||
            string.IsNullOrWhiteSpace(text.Style.FontFamily) ||
            text.Style.FontFamily.Length > ProductDocumentLimits.MaxCanvasFontFamilyCharacters ||
            !float.IsFinite(text.Style.FontSize) || text.Style.FontSize <= 0)
        {
            return CreatePlaceholder(text, bounds, transform, CanvasPlaceholderKind.InvalidContent);
        }

        return new CanvasTextDto(
            ToProductId(text.Id),
            text.ZIndex,
            bounds,
            transform,
            text.Content,
            new CanvasTextStyleDto(
                text.Style.FontFamily,
                text.Style.FontSize,
                text.Style.Bold,
                text.Style.Italic,
                text.Style.ColorArgb));
    }

    private static CanvasObjectDto MapImage(
        ImageObject image,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform)
    {
        var bytes = RawImageAssetStore.Retrieve(image.AssetId);
        if (bytes is null || bytes.Length > ProductDocumentLimits.MaxCanvasImageBytes ||
            !ImageAssetValidator.TryValidate(bytes, out _))
        {
            return CreatePlaceholder(image, bounds, transform, CanvasPlaceholderKind.ImageUnavailable);
        }

        return new CanvasImageDto(
            ToProductId(image.Id),
            image.ZIndex,
            bounds,
            transform,
            bytes);
    }

    private static bool TryCreateObjectMetadata(
        WhiteboardObject sourceObject,
        out CanvasBoundsDto bounds,
        out CanvasTransformDto transform)
    {
        bounds = new CanvasBoundsDto(
            sourceObject.BoundsX,
            sourceObject.BoundsY,
            sourceObject.BoundsWidth,
            sourceObject.BoundsHeight);
        transform = new CanvasTransformDto(1, 0, 0, 1, 0, 0);
        if (!float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) ||
            !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) ||
            bounds.Width <= 0 || bounds.Height <= 0 || sourceObject.Transform is not { Length: 6 })
        {
            return false;
        }

        var values = sourceObject.Transform;
        if (values.Any(value => !float.IsFinite(value)))
            return false;

        transform = new CanvasTransformDto(
            values[0], values[1], values[2], values[3], values[4], values[5]);
        return true;
    }

    private static CanvasPlaceholderDto CreatePlaceholder(
        WhiteboardObject sourceObject,
        CanvasBoundsDto bounds,
        CanvasTransformDto transform,
        CanvasPlaceholderKind kind) =>
        new(ToProductId(sourceObject.Id), sourceObject.ZIndex, bounds, transform, kind);

    private static CanvasPlaceholderDto CreatePagePlaceholder(
        CanvasSizeDto canvasSize,
        CanvasPlaceholderKind kind) =>
        new(
            $"product-canvas-{kind}",
            int.MaxValue,
            new CanvasBoundsDto(0, 0, Math.Max(1, canvasSize.Width), Math.Max(1, canvasSize.Height)),
            new CanvasTransformDto(1, 0, 0, 1, 0, 0),
            kind);

    private static CanvasPenKind MapPenKind(PenType penType) => penType switch
    {
        PenType.Pen => CanvasPenKind.Pen,
        PenType.Highlighter => CanvasPenKind.Highlighter,
        PenType.Marker => CanvasPenKind.Marker,
        PenType.Eraser => CanvasPenKind.Eraser,
        _ => CanvasPenKind.Pen,
    };

    private static bool TryMapShapeKind(ShapeType shapeType, out CanvasShapeKind shapeKind)
    {
        shapeKind = shapeType switch
        {
            ShapeType.Rectangle => CanvasShapeKind.Rectangle,
            ShapeType.Circle => CanvasShapeKind.Circle,
            ShapeType.Line => CanvasShapeKind.Line,
            ShapeType.Arrow => CanvasShapeKind.Arrow,
            ShapeType.Triangle => CanvasShapeKind.Triangle,
            _ => default,
        };
        return Enum.IsDefined(shapeType);
    }

    private static string ToProductId(Guid id) => id.ToString("N");
}

/// <summary>将产品 facade 和其私有 legacy runtime 注册到 Client 应用容器。</summary>
public static class WhiteboardApplicationServiceCollectionExtensions
{
    /// <param name="services">要添加产品服务的应用容器。</param>
    /// <returns>同一个应用容器实例。</returns>
    public static IServiceCollection AddWhiteboardApplication(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<LegacyBoardRuntime>(_ => new LegacyBoardRuntime());
        services.AddSingleton<IWhiteboardApplicationFacade>(serviceProvider =>
            new LegacyWhiteboardApplicationFacade(
                serviceProvider.GetRequiredService<LegacyBoardRuntime>(),
                serviceProvider.GetService<ILogger<LegacyWhiteboardApplicationFacade>>()));
        return services;
    }
}
