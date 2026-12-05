using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WhiteBoard.Client.Application.Contracts;

namespace WhiteBoard.Client.Controls;

/// <summary>产品画布的当前工具。</summary>
public enum ProductCanvasTool
{
    /// <summary>笔迹工具：左键画线、右键拖动擦除。</summary>
    Ink,

    /// <summary>选择工具：单击/框选、拖动移动、缩放与旋转。</summary>
    Select,
}

/// <summary>
/// <see cref="ProductCanvasPreview"/> 的选择与变换交互：单击/框选、Ctrl 加选、
/// 拖动移动、八向缩放与旋转手柄。拖动过程只做本地预览，释放时提交一条产品命令。
/// </summary>
public sealed partial class ProductCanvasPreview
{
    private const double SelectionHandleSize = 8;
    private const double SelectionHandleHitRadius = 10;
    private const double SelectionRotateOffset = 24;
    private const double SelectionRotateHitRadius = 14;
    private const float SelectionHitTolerance = 4f;
    private const float MinimumMoveCommit = 2f;
    private const float MinimumResizeExtent = 2f;
    private const float MinimumRotateCommitDegrees = 1f;
    private const double MinimumRubberBandScreenSize = 4;

    private static readonly Pen SelectionPen = CreateSelectionPen(1);
    private static readonly Pen SelectionGuidePen = CreateSelectionPen(1, isDashed: true);
    private static readonly Brush SelectionHandleBrush = Brushes.White;
    private static readonly Brush SelectionAccentBrush = CreateFrozenBrush(Color.FromRgb(0x2E, 0x7D, 0xF6));

    private enum SelectDragMode
    {
        None,
        RubberBand,
        Move,
        Resize,
        Rotate,
    }

    private SelectDragMode _selectDrag;
    private Point _selectDragStart;
    private Point _selectDragCurrent;
    private Rect _selectionAnchorRect;
    private (string Id, Rect Bounds)[] _resizeObjectBounds = [];
    private HashSet<string> _dragIds = new(StringComparer.Ordinal);
    private int _activeSelectionHandle = -1;
    private double _rotateAnchorAngle;
    private bool _isSelectionCommitting;

    /// <summary>当前画布工具；选择工具下手势用于选择与变换，不与笔迹冲突。</summary>
    public ProductCanvasTool Tool { get; set; } = ProductCanvasTool.Ink;

    /// <summary>用给定对象集合替换当前选择。</summary>
    internal Func<IReadOnlyList<string>, Task>? SelectionCommitter { get; set; }

    /// <summary>按文档坐标偏移移动当前选择。</summary>
    internal Func<float, float, Task>? MoveCommitter { get; set; }

    /// <summary>把当前选择中的对象调整到目标边界。</summary>
    internal Func<IReadOnlyList<ProductObjectBoundsDto>, Task>? ResizeCommitter { get; set; }

    /// <summary>绕文档坐标轴心旋转当前选择。</summary>
    internal Func<float, float, float, Task>? RotateCommitter { get; set; }

    private bool CanInteractWithSelection() =>
        SelectionCommitter is not null && !_isSelectionCommitting;

    private void BeginSelectGesture(MouseButtonEventArgs e)
    {
        if (!CanInteractWithSelection() || _selectDrag != SelectDragMode.None)
            return;

        var snapshot = Snapshot as CanvasSnapshotDto;
        if (snapshot is null ||
            !TryConvertToDocumentPoint(RenderSize, snapshot, e.GetPosition(this), out var documentPoint))
        {
            return;
        }

        var isAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var selectedIds = GetSelectedIds(snapshot);
        var selectionRect = GetSelectionRect(snapshot, selectedIds);
        if (!selectionRect.IsEmpty &&
            TryHitSelectionHandle(snapshot, selectionRect, e.GetPosition(this), out var handle, out var isRotate))
        {
            CaptureMouse();
            _selectionAnchorRect = selectionRect;
            _activeSelectionHandle = handle;
            _dragIds = new HashSet<string>(selectedIds, StringComparer.Ordinal);
            _selectDragStart = _selectDragCurrent = documentPoint;
            if (isRotate)
            {
                _selectDrag = SelectDragMode.Rotate;
                _rotateAnchorAngle = GetAngleDegrees(selectionRect, documentPoint);
            }
            else
            {
                _selectDrag = SelectDragMode.Resize;
                _resizeObjectBounds = snapshot.Objects
                    .Where(item => _dragIds.Contains(item.Id))
                    .Select(item => (item.Id, new Rect(
                        item.Bounds.X,
                        item.Bounds.Y,
                        item.Bounds.Width,
                        item.Bounds.Height)))
                    .ToArray();
            }

            e.Handled = true;
            return;
        }

        var hitId = HitTestObject(snapshot, documentPoint);
        if (hitId is not null)
        {
            IReadOnlyList<string> targetIds;
            if (isAdditive && !selectedIds.Contains(hitId))
                targetIds = [.. selectedIds, hitId];
            else if (!isAdditive && !selectedIds.Contains(hitId))
                targetIds = [hitId];
            else
                targetIds = selectedIds.ToArray();

            if (!targetIds.SequenceEqual(selectedIds, StringComparer.Ordinal))
                CommitSelection(targetIds);

            CaptureMouse();
            _selectDrag = SelectDragMode.Move;
            _dragIds = new HashSet<string>(targetIds, StringComparer.Ordinal);
            _selectDragStart = _selectDragCurrent = documentPoint;
            e.Handled = true;
            return;
        }

        if (!isAdditive && selectedIds.Count > 0)
            CommitSelection([]);

        CaptureMouse();
        _selectDrag = SelectDragMode.RubberBand;
        _dragIds = new HashSet<string>(selectedIds, StringComparer.Ordinal);
        _selectDragStart = _selectDragCurrent = documentPoint;
        e.Handled = true;
    }

    private void UpdateSelectGesture(MouseEventArgs e)
    {
        if (_selectDrag == SelectDragMode.None || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var documentPoint))
        {
            _selectDragCurrent = documentPoint;
            InvalidateVisual();
        }

        e.Handled = true;
    }

    private void CompleteSelectGesture()
    {
        var mode = _selectDrag;
        if (mode == SelectDragMode.None)
            return;

        _selectDrag = SelectDragMode.None;
        _activeSelectionHandle = -1;
        ReleaseMouseCapture();

        var snapshot = Snapshot as CanvasSnapshotDto;
        switch (mode)
        {
            case SelectDragMode.Move:
                CommitMove();
                break;
            case SelectDragMode.Resize:
                CommitResize();
                break;
            case SelectDragMode.Rotate:
                CommitRotate();
                break;
            case SelectDragMode.RubberBand:
                CommitRubberBand(snapshot);
                break;
        }

        _dragIds.Clear();
        _resizeObjectBounds = [];
        InvalidateVisual();
    }

    private void CancelSelectGesture()
    {
        if (_selectDrag == SelectDragMode.None)
            return;

        _selectDrag = SelectDragMode.None;
        _activeSelectionHandle = -1;
        _dragIds.Clear();
        _resizeObjectBounds = [];
        InvalidateVisual();
    }

    private void CommitMove()
    {
        var committer = MoveCommitter;
        var dx = (float)(_selectDragCurrent.X - _selectDragStart.X);
        var dy = (float)(_selectDragCurrent.Y - _selectDragStart.Y);
        if (committer is null || !IsFinite(dx, dy) || Math.Abs(dx) + Math.Abs(dy) < MinimumMoveCommit)
            return;

        RunSelectionCommitAsync(() => committer(dx, dy));
    }

    private void CommitResize()
    {
        var committer = ResizeCommitter;
        if (committer is null || _resizeObjectBounds.Length == 0)
            return;

        var targetRect = ComputeResizeRect();
        if (targetRect.Width < MinimumResizeExtent || targetRect.Height < MinimumResizeExtent)
            return;

        var anchor = _selectionAnchorRect;
        if (anchor.Width <= 0 || anchor.Height <= 0)
            return;

        var scaleX = targetRect.Width / anchor.Width;
        var scaleY = targetRect.Height / anchor.Height;
        var updates = _resizeObjectBounds
            .Select(item => new ProductObjectBoundsDto(
                item.Id,
                (float)(targetRect.X + (item.Bounds.X - anchor.X) * scaleX),
                (float)(targetRect.Y + (item.Bounds.Y - anchor.Y) * scaleY),
                (float)(item.Bounds.Width * scaleX),
                (float)(item.Bounds.Height * scaleY)))
            .ToArray();

        RunSelectionCommitAsync(() => committer(updates));
    }

    private void CommitRotate()
    {
        var committer = RotateCommitter;
        if (committer is null || _selectionAnchorRect.IsEmpty)
            return;

        var degrees = GetRotateDegrees();
        if (!IsFinite(degrees) || Math.Abs(degrees) < MinimumRotateCommitDegrees)
            return;

        var pivot = GetRectCenter(_selectionAnchorRect);
        RunSelectionCommitAsync(() => committer((float)degrees, (float)pivot.X, (float)pivot.Y));
    }

    private void CommitRubberBand(CanvasSnapshotDto? snapshot)
    {
        if (snapshot is null || SelectionCommitter is null)
            return;

        var band = NormalizeRect(_selectDragStart, _selectDragCurrent);
        var screenWidth = Math.Abs(_selectDragCurrent.X - _selectDragStart.X);
        var screenHeight = Math.Abs(_selectDragCurrent.Y - _selectDragStart.Y);
        var scale = TryGetCanvasLayout(RenderSize, new Size(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height), out var s, out _)
            ? s
            : 0;
        if (scale <= 0 || screenWidth * scale + screenHeight * scale < MinimumRubberBandScreenSize)
            return;

        var hits = snapshot.Objects
            .Where(item => band.IntersectsWith(new Rect(
                item.Bounds.X,
                item.Bounds.Y,
                item.Bounds.Width,
                item.Bounds.Height)))
            .Select(item => item.Id);
        var isAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var result = isAdditive ? _dragIds.Union(hits, StringComparer.Ordinal) : hits;
        CommitSelection(result.ToArray());
    }

    private void CommitSelection(IReadOnlyList<string> objectIds)
    {
        var committer = SelectionCommitter;
        if (committer is null)
            return;

        RunSelectionCommitAsync(() => committer(objectIds));
    }

    private void RunSelectionCommitAsync(Func<Task> commit)
    {
        _isSelectionCommitting = true;
        _ = CommitSelectionAsync(commit);
    }

    private async Task CommitSelectionAsync(Func<Task> commit)
    {
        try
        {
            await commit();
        }
        catch (Exception)
        {
            // 失败由提交方通过工作区状态文案反馈；控件只负责结束本地手势。
        }
        finally
        {
            _isSelectionCommitting = false;
            InvalidateVisual();
        }
    }

    private bool TryGetSelectionPreviewMatrix(string objectId, out Matrix matrix)
    {
        matrix = Matrix.Identity;
        if (!_dragIds.Contains(objectId))
            return false;

        switch (_selectDrag)
        {
            case SelectDragMode.Move:
                matrix.Translate(
                    _selectDragCurrent.X - _selectDragStart.X,
                    _selectDragCurrent.Y - _selectDragStart.Y);
                return true;
            case SelectDragMode.Resize:
            {
                var targetRect = ComputeResizeRect();
                var anchor = _selectionAnchorRect;
                if (anchor.Width <= 0 || anchor.Height <= 0 ||
                    targetRect.Width < MinimumResizeExtent || targetRect.Height < MinimumResizeExtent)
                {
                    return false;
                }

                var scaleX = targetRect.Width / anchor.Width;
                var scaleY = targetRect.Height / anchor.Height;
                matrix = new Matrix(scaleX, 0, 0, scaleY, targetRect.X - anchor.X * scaleX, targetRect.Y - anchor.Y * scaleY);
                return true;
            }
            case SelectDragMode.Rotate:
            {
                var degrees = GetRotateDegrees();
                if (!IsFinite(degrees))
                    return false;

                var pivot = GetRectCenter(_selectionAnchorRect);
                matrix.RotateAt(degrees, pivot.X, pivot.Y);
                return true;
            }
            default:
                return false;
        }
    }

    private Rect ComputeResizeRect()
    {
        var anchor = _selectionAnchorRect;
        var current = _selectDragCurrent;
        double left = anchor.Left, top = anchor.Top, right = anchor.Right, bottom = anchor.Bottom;
        switch (_activeSelectionHandle)
        {
            case 0:
                left = Math.Min(current.X, right - MinimumResizeExtent);
                top = Math.Min(current.Y, bottom - MinimumResizeExtent);
                break;
            case 1:
                top = Math.Min(current.Y, bottom - MinimumResizeExtent);
                break;
            case 2:
                right = Math.Max(current.X, left + MinimumResizeExtent);
                top = Math.Min(current.Y, bottom - MinimumResizeExtent);
                break;
            case 3:
                right = Math.Max(current.X, left + MinimumResizeExtent);
                break;
            case 4:
                right = Math.Max(current.X, left + MinimumResizeExtent);
                bottom = Math.Max(current.Y, top + MinimumResizeExtent);
                break;
            case 5:
                bottom = Math.Max(current.Y, top + MinimumResizeExtent);
                break;
            case 6:
                left = Math.Min(current.X, right - MinimumResizeExtent);
                bottom = Math.Max(current.Y, top + MinimumResizeExtent);
                break;
            case 7:
                left = Math.Min(current.X, right - MinimumResizeExtent);
                break;
        }

        return new Rect(new Point(left, top), new Point(right, bottom));
    }

    private double GetRotateDegrees()
    {
        var currentAngle = GetAngleDegrees(_selectionAnchorRect, _selectDragCurrent);
        return currentAngle - _rotateAnchorAngle;
    }

    private static double GetAngleDegrees(Rect rect, Point point)
    {
        var center = GetRectCenter(rect);
        return Math.Atan2(point.Y - center.Y, point.X - center.X) * 180 / Math.PI;
    }

    private static Point GetRectCenter(Rect rect) =>
        new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    private static HashSet<string> GetSelectedIds(CanvasSnapshotDto snapshot) =>
        snapshot.SelectedObjectIds is { Count: > 0 } ids
            ? new HashSet<string>(ids, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    private static Rect GetSelectionRect(CanvasSnapshotDto snapshot, IReadOnlySet<string> selectedIds)
    {
        var rect = Rect.Empty;
        foreach (var item in snapshot.Objects)
        {
            if (!selectedIds.Contains(item.Id) ||
                !float.IsFinite(item.Bounds.X) || !float.IsFinite(item.Bounds.Y) ||
                !float.IsFinite(item.Bounds.Width) || !float.IsFinite(item.Bounds.Height) ||
                item.Bounds.Width <= 0 || item.Bounds.Height <= 0)
            {
                continue;
            }

            var objectRect = new Rect(item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
            rect = rect.IsEmpty ? objectRect : Rect.Union(rect, objectRect);
        }

        return rect;
    }

    private static string? HitTestObject(CanvasSnapshotDto snapshot, Point documentPoint)
    {
        for (var index = snapshot.Objects.Count - 1; index >= 0; index--)
        {
            var item = snapshot.Objects[index];
            var bounds = new Rect(
                item.Bounds.X - SelectionHitTolerance,
                item.Bounds.Y - SelectionHitTolerance,
                item.Bounds.Width + SelectionHitTolerance * 2,
                item.Bounds.Height + SelectionHitTolerance * 2);
            if (bounds.Contains(documentPoint))
                return item.Id;
        }

        return null;
    }

    private bool TryHitSelectionHandle(
        CanvasSnapshotDto snapshot,
        Rect selectionRect,
        Point screenPoint,
        out int handle,
        out bool isRotate)
    {
        handle = -1;
        isRotate = false;
        if (!TryGetCanvasLayout(
                RenderSize,
                new Size(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height),
                out var scale,
                out var offset))
        {
            return false;
        }

        var docToScreen = new Matrix(scale, 0, 0, scale, offset.X, offset.Y);
        var handles = GetHandlePoints(selectionRect);
        for (var index = 0; index < handles.Length; index++)
        {
            var center = docToScreen.Transform(handles[index]);
            if ((center - screenPoint).Length <= SelectionHandleHitRadius)
            {
                handle = index;
                return true;
            }
        }

        var rotateCenter = GetRotateHandleCenter(docToScreen, selectionRect);
        if (rotateCenter is { } point && (point - screenPoint).Length <= SelectionRotateHitRadius)
        {
            handle = 8;
            isRotate = true;
            return true;
        }

        return false;
    }

    private static Point[] GetHandlePoints(Rect rect)
    {
        var cx = rect.X + rect.Width / 2;
        var cy = rect.Y + rect.Height / 2;
        return
        [
            new Point(rect.Left, rect.Top),
            new Point(cx, rect.Top),
            new Point(rect.Right, rect.Top),
            new Point(rect.Right, cy),
            new Point(rect.Right, rect.Bottom),
            new Point(cx, rect.Bottom),
            new Point(rect.Left, rect.Bottom),
            new Point(rect.Left, cy),
        ];
    }

    private static Point? GetRotateHandleCenter(Matrix docToScreen, Rect selectionRect)
    {
        var top = docToScreen.Transform(new Point(selectionRect.X + selectionRect.Width / 2, selectionRect.Top));
        var mid = docToScreen.Transform(new Point(selectionRect.X + selectionRect.Width / 2, selectionRect.Bottom));
        var up = top - mid;
        if (up.Length < 0.001)
            up = new Vector(0, -1);
        up.Normalize();
        return top + up * SelectionRotateOffset;
    }

    private void DrawSelectionOverlay(
        DrawingContext drawingContext,
        CanvasSnapshotDto snapshot,
        double scale,
        Vector offset)
    {
        var docToScreen = new Matrix(scale, 0, 0, scale, offset.X, offset.Y);
        if (_selectDrag == SelectDragMode.RubberBand)
        {
            var band = NormalizeRect(_selectDragStart, _selectDragCurrent);
            drawingContext.DrawRectangle(null, SelectionGuidePen, TransformRect(docToScreen, band));
        }

        var dragIds = _selectDrag == SelectDragMode.None
            ? GetSelectedIds(snapshot)
            : (_dragIds.Count > 0 ? _dragIds : GetSelectedIds(snapshot));
        var selectionRect = GetSelectionRect(snapshot, dragIds);
        if (selectionRect.IsEmpty)
            return;

        var overlay = docToScreen;
        if (_selectDrag is SelectDragMode.Move or SelectDragMode.Resize or SelectDragMode.Rotate)
        {
            var sampleId = snapshot.Objects.FirstOrDefault(item => dragIds.Contains(item.Id))?.Id;
            if (sampleId is not null && TryGetSelectionPreviewMatrix(sampleId, out var preview))
                overlay = preview * docToScreen;
        }

        drawingContext.DrawRectangle(null, SelectionGuidePen, TransformRect(overlay, selectionRect));

        foreach (var handlePoint in GetHandlePoints(selectionRect))
        {
            var center = overlay.Transform(handlePoint);
            var handleRect = new Rect(
                center.X - SelectionHandleSize / 2,
                center.Y - SelectionHandleSize / 2,
                SelectionHandleSize,
                SelectionHandleSize);
            drawingContext.DrawRectangle(SelectionHandleBrush, SelectionPen, handleRect);
        }

        var top = overlay.Transform(new Point(selectionRect.X + selectionRect.Width / 2, selectionRect.Top));
        var bottom = overlay.Transform(new Point(selectionRect.X + selectionRect.Width / 2, selectionRect.Bottom));
        var up = top - bottom;
        if (up.Length < 0.001)
            up = new Vector(0, -1);
        up.Normalize();
        var rotateCenter = top + up * SelectionRotateOffset;
        drawingContext.DrawLine(SelectionGuidePen, top, rotateCenter);
        drawingContext.DrawEllipse(SelectionHandleBrush, SelectionPen, rotateCenter, 5, 5);
    }

    private static Rect NormalizeRect(Point first, Point second) =>
        new(
            Math.Min(first.X, second.X),
            Math.Min(first.Y, second.Y),
            Math.Abs(first.X - second.X),
            Math.Abs(first.Y - second.Y));

    private static Rect TransformRect(Matrix matrix, Rect rect)
    {
        var topLeft = matrix.Transform(rect.TopLeft);
        var topRight = matrix.Transform(rect.TopRight);
        var bottomLeft = matrix.Transform(rect.BottomLeft);
        var bottomRight = matrix.Transform(rect.BottomRight);
        var result = new Rect(topLeft, topRight);
        result.Union(bottomLeft);
        result.Union(bottomRight);
        return result;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool IsFinite(float first, float second) => float.IsFinite(first) && float.IsFinite(second);

    private static Pen CreateSelectionPen(double thickness, bool isDashed = false)
    {
        var pen = new Pen(SelectionAccentBrush, thickness);
        if (isDashed)
            pen.DashStyle = new DashStyle([4, 3], 0);
        pen.Freeze();
        return pen;
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
