using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Input;

namespace WhiteBoard.Client.Controls;

/// <summary>
/// 消费产品画布 DTO 的预览控件，可选接受指针输入提交完整笔迹；
/// 不持有 legacy 页面、Session 或编辑状态。
/// </summary>
public sealed partial class ProductCanvasPreview : FrameworkElement
{
    private const float MinimumSampleDistance = 0.5f;
    private const double MinimumEraseDistance = 4;
    private const double DefaultInkThickness = 3;

    private readonly List<ProductInkPoint> _inProgressPoints = [];
    private ProductInkPoint[]? _pendingStroke;
    private ProductInkPoint? _lastSample;
    private Point? _lastEraseSample;
    private bool _isInkCapturing;
    private bool _isCommitting;
    private bool _isErasing;
    private bool _isEraseCommitting;

    /// <summary>当前待显示的 <see cref="CanvasSnapshotDto"/>；其他值安全呈现为空画布。</summary>
    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.Register(
            nameof(Snapshot),
            typeof(object),
            typeof(ProductCanvasPreview),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>在途笔迹与提交所使用笔型。</summary>
    public static readonly DependencyProperty PenKindProperty =
        DependencyProperty.Register(
            nameof(PenKind),
            typeof(ProductPenKind),
            typeof(ProductCanvasPreview),
            new FrameworkPropertyMetadata(
                ProductPenKind.Pen,
                FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>在途笔迹与提交所使用笔色。</summary>
    public static readonly DependencyProperty InkColorProperty =
        DependencyProperty.Register(
            nameof(InkColor),
            typeof(Color),
            typeof(ProductCanvasPreview),
            new FrameworkPropertyMetadata(
                Colors.Black,
                FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>在途笔迹与提交所使用笔宽（文档像素）。</summary>
    public static readonly DependencyProperty InkThicknessProperty =
        DependencyProperty.Register(
            nameof(InkThickness),
            typeof(double),
            typeof(ProductCanvasPreview),
            new FrameworkPropertyMetadata(
                DefaultInkThickness,
                FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>当前待显示的产品画布快照。</summary>
    public object? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    /// <summary>在途笔迹的笔型。</summary>
    public ProductPenKind PenKind
    {
        get => (ProductPenKind)GetValue(PenKindProperty);
        set => SetValue(PenKindProperty, value);
    }

    /// <summary>在途笔迹的颜色。</summary>
    public Color InkColor
    {
        get => (Color)GetValue(InkColorProperty);
        set => SetValue(InkColorProperty, value);
    }

    /// <summary>在途笔迹的笔宽（文档像素）。</summary>
    public double InkThickness
    {
        get => (double)GetValue(InkThicknessProperty);
        set => SetValue(InkThicknessProperty, value);
    }

    /// <summary>
    /// 提交一条完整笔迹（文档坐标、压感 0..1）；为空表示画布只读。
    /// 提交结束后控件清除在途预览，失败反馈由提交方负责。
    /// </summary>
    public Func<IReadOnlyList<ProductInkPoint>, Task>? StrokeCommitter { get; set; }

    /// <summary>
    /// 擦除文档坐标附近的对象；为空表示不支持擦除。
    /// 每次采样独立提交，命中多个对象时撤销粒度按对象计。
    /// </summary>
    public Func<float, float, Task>? EraseCommitter { get; set; }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(480, 270);

    /// <inheritdoc />
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var snapshot = Snapshot as CanvasSnapshotDto;
        if (!TryGetCanvasSize(snapshot, out var canvasSize) ||
            !TryGetCanvasLayout(RenderSize, canvasSize, out var scale, out var offset))
        {
            DrawEmptyCanvas(drawingContext, RenderSize);
            return;
        }

        drawingContext.PushTransform(new MatrixTransform(
            new Matrix(scale, 0, 0, scale, offset.X, offset.Y)));
        try
        {
            drawingContext.DrawRectangle(
                CreateBackgroundBrush(snapshot!.Background),
                null,
                new Rect(new Point(), canvasSize));
            foreach (var canvasObject in snapshot.Objects)
            {
                if (TryGetSelectionPreviewMatrix(canvasObject.Id, out var previewMatrix))
                {
                    drawingContext.PushTransform(new MatrixTransform(previewMatrix));
                    RenderObjectSafely(drawingContext, canvasObject);
                    drawingContext.Pop();
                }
                else
                {
                    RenderObjectSafely(drawingContext, canvasObject);
                }
            }

            if (_pendingStroke is { Length: >= 2 })
                DrawInkStroke(drawingContext, _pendingStroke);
            else if (_inProgressPoints.Count >= 2)
                DrawInkStroke(drawingContext, _inProgressPoints);
        }
        finally
        {
            drawingContext.Pop();
        }

        if (Tool == ProductCanvasTool.Select)
            DrawSelectionOverlay(drawingContext, snapshot, scale, offset);

        drawingContext.DrawRectangle(null, new Pen(Brushes.SlateGray, 1), new Rect(new Point(), RenderSize));
    }

    private static bool TryGetCanvasSize(CanvasSnapshotDto? snapshot, out Size canvasSize)
    {
        canvasSize = default;
        if (snapshot is null || !float.IsFinite(snapshot.CanvasSize.Width) ||
            !float.IsFinite(snapshot.CanvasSize.Height) || snapshot.CanvasSize.Width <= 0 ||
            snapshot.CanvasSize.Height <= 0)
        {
            return false;
        }

        canvasSize = new Size(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height);
        return true;
    }

    internal static bool TryGetCanvasLayout(
        Size renderSize,
        Size canvasSize,
        out double scale,
        out Vector offset)
    {
        scale = Math.Min(renderSize.Width / canvasSize.Width, renderSize.Height / canvasSize.Height);
        offset = default;
        if (!double.IsFinite(scale) || scale <= 0)
            return false;

        offset = new Vector(
            (renderSize.Width - canvasSize.Width * scale) / 2,
            (renderSize.Height - canvasSize.Height * scale) / 2);
        return true;
    }

    internal static bool TryConvertToDocumentPoint(
        Size renderSize,
        CanvasSnapshotDto? snapshot,
        Point position,
        out Point documentPoint)
    {
        documentPoint = default;
        if (!TryGetCanvasSize(snapshot, out var canvasSize) ||
            !TryGetCanvasLayout(renderSize, canvasSize, out var scale, out var offset))
        {
            return false;
        }

        var x = (position.X - offset.X) / scale;
        var y = (position.Y - offset.Y) / scale;
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return false;

        documentPoint = new Point(x, y);
        return true;
    }

    /// <inheritdoc />
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Tool == ProductCanvasTool.Select)
        {
            BeginSelectGesture(e);
            return;
        }

        if (!CanBeginStroke() ||
            !TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var point))
        {
            return;
        }

        CaptureMouse();
        BeginStroke(point, 0.5f);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Tool == ProductCanvasTool.Select && _selectDrag != SelectDragMode.None)
        {
            UpdateSelectGesture(e);
            return;
        }

        if (_isErasing)
        {
            if (e.RightButton == MouseButtonState.Pressed &&
                TryConvertToDocumentPoint(
                    RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var erasePoint))
            {
                RequestErase(erasePoint);
            }

            e.Handled = true;
            return;
        }

        if (!_isInkCapturing || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var point))
        {
            AppendSample(point, 0.5f);
        }

        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (Tool == ProductCanvasTool.Select)
        {
            var hadGesture = _selectDrag != SelectDragMode.None;
            CompleteSelectGesture();
            if (hadGesture)
                e.Handled = true;
            return;
        }

        if (!_isInkCapturing)
            return;

        if (TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var point))
        {
            AppendSample(point, 0.5f);
        }

        CompleteStroke();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (Tool != ProductCanvasTool.Ink)
            return;

        if (EraseCommitter is null || _isErasing || _isEraseCommitting ||
            _isInkCapturing || _isCommitting)
        {
            return;
        }

        if (!TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, e.GetPosition(this), out var point))
        {
            return;
        }

        CaptureMouse();
        _isErasing = true;
        _lastEraseSample = null;
        RequestErase(point);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (!_isErasing)
            return;

        _isErasing = false;
        _lastEraseSample = null;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        if (!CanBeginStroke())
            return;

        var points = e.GetStylusPoints(this);
        if (points.Count == 0 ||
            !TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, points[0].ToPoint(), out var point))
        {
            return;
        }

        CaptureStylus();
        BeginStroke(point, points[0].PressureFactor);
        for (var index = 1; index < points.Count; index++)
            AppendStylusSample(points[index]);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (!_isInkCapturing)
            return;

        foreach (var point in e.GetStylusPoints(this))
            AppendStylusSample(point);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (!_isInkCapturing)
            return;

        foreach (var point in e.GetStylusPoints(this))
            AppendStylusSample(point);
        CompleteStroke();
        ReleaseStylusCapture();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isInkCapturing)
            CompleteStroke();
        if (_isErasing)
        {
            _isErasing = false;
            _lastEraseSample = null;
        }

        CancelSelectGesture();
    }

    /// <inheritdoc />
    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        base.OnLostStylusCapture(e);
        if (_isInkCapturing)
            CompleteStroke();
    }

    private bool CanBeginStroke() =>
        Tool == ProductCanvasTool.Ink &&
        StrokeCommitter is not null && !_isInkCapturing && !_isCommitting && !_isErasing;

    private void RequestErase(Point documentPoint)
    {
        var committer = EraseCommitter;
        if (committer is null || _isEraseCommitting)
            return;
        if (_lastEraseSample is { } last && GetDistance(last, documentPoint) < MinimumEraseDistance)
            return;

        _lastEraseSample = documentPoint;
        _ = EraseAsync(committer, (float)documentPoint.X, (float)documentPoint.Y);
    }

    private async Task EraseAsync(Func<float, float, Task> committer, float x, float y)
    {
        _isEraseCommitting = true;
        try
        {
            await committer(x, y);
        }
        catch (Exception)
        {
            // 失败由提交方通过工作区状态文案反馈；控件不额外弹窗。
        }
        finally
        {
            _isEraseCommitting = false;
        }
    }

    private static double GetDistance(Point first, Point second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void BeginStroke(Point documentPoint, float pressure)
    {
        _isInkCapturing = true;
        _pendingStroke = null;
        _inProgressPoints.Clear();
        _lastSample = null;
        AppendSample(documentPoint, pressure);
    }

    private void AppendStylusSample(StylusPoint point)
    {
        if (TryConvertToDocumentPoint(
                RenderSize, Snapshot as CanvasSnapshotDto, point.ToPoint(), out var documentPoint))
        {
            AppendSample(documentPoint, point.PressureFactor);
        }
    }

    private void AppendSample(Point documentPoint, float pressure)
    {
        var normalizedPressure = float.IsFinite(pressure) ? Math.Clamp(pressure, 0f, 1f) : 0.5f;
        var sample = new ProductInkPoint(
            (float)documentPoint.X, (float)documentPoint.Y, normalizedPressure);
        if (_lastSample is { } last && GetDistance(last, sample) < MinimumSampleDistance)
            return;

        _inProgressPoints.Add(sample);
        _lastSample = sample;
        InvalidateVisual();
    }

    private static float GetDistance(ProductInkPoint first, ProductInkPoint second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private void CompleteStroke()
    {
        _isInkCapturing = false;
        _lastSample = null;
        var committer = StrokeCommitter;
        if (_inProgressPoints.Count < 2 || committer is null)
        {
            _inProgressPoints.Clear();
            _pendingStroke = null;
            InvalidateVisual();
            return;
        }

        _pendingStroke = _inProgressPoints.ToArray();
        _inProgressPoints.Clear();
        InvalidateVisual();
        _ = CommitPendingStrokeAsync(committer, _pendingStroke);
    }

    private async Task CommitPendingStrokeAsync(
        Func<IReadOnlyList<ProductInkPoint>, Task> committer,
        ProductInkPoint[] stroke)
    {
        _isCommitting = true;
        try
        {
            await committer(stroke);
        }
        catch (Exception)
        {
            // 失败由提交方通过工作区状态文案反馈；控件只负责清除在途预览。
        }
        finally
        {
            _isCommitting = false;
            if (ReferenceEquals(_pendingStroke, stroke))
                _pendingStroke = null;
            InvalidateVisual();
        }
    }

    private static Brush CreateBackgroundBrush(string? background)
    {
        if (string.IsNullOrWhiteSpace(background))
            return Brushes.White;

        try
        {
            var converted = new BrushConverter().ConvertFromString(background);
            if (converted is Brush brush)
            {
                brush.Freeze();
                return brush;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // 无效背景始终回退为白色，避免来自文档的显示配置中断 UI 渲染。
        }

        return Brushes.White;
    }

    private void RenderObjectSafely(DrawingContext drawingContext, CanvasObjectDto canvasObject)
    {
        if (!HasRenderableGeometry(canvasObject))
            return;

        var transformPushed = false;
        try
        {
            drawingContext.PushTransform(CreateTransform(canvasObject.Transform));
            transformPushed = true;
            RenderObject(drawingContext, canvasObject);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            DrawPlaceholder(drawingContext, canvasObject.Bounds, "无法显示");
        }
        finally
        {
            if (transformPushed)
                drawingContext.Pop();
        }
    }

    private static bool HasRenderableGeometry(CanvasObjectDto canvasObject) =>
        float.IsFinite(canvasObject.Bounds.X) && float.IsFinite(canvasObject.Bounds.Y) &&
        float.IsFinite(canvasObject.Bounds.Width) && float.IsFinite(canvasObject.Bounds.Height) &&
        canvasObject.Bounds.Width > 0 && canvasObject.Bounds.Height > 0 &&
        float.IsFinite(canvasObject.Transform.M11) && float.IsFinite(canvasObject.Transform.M12) &&
        float.IsFinite(canvasObject.Transform.M21) && float.IsFinite(canvasObject.Transform.M22) &&
        float.IsFinite(canvasObject.Transform.OffsetX) && float.IsFinite(canvasObject.Transform.OffsetY);

    private static MatrixTransform CreateTransform(CanvasTransformDto transform) =>
        new(new Matrix(
            transform.M11,
            transform.M12,
            transform.M21,
            transform.M22,
            transform.OffsetX,
            transform.OffsetY));

    private void RenderObject(DrawingContext drawingContext, CanvasObjectDto canvasObject)
    {
        switch (canvasObject)
        {
            case CanvasStrokeDto stroke:
                RenderStroke(drawingContext, stroke);
                break;
            case CanvasShapeDto shape:
                RenderShape(drawingContext, shape);
                break;
            case CanvasPathDto path:
                RenderPath(drawingContext, path);
                break;
            case CanvasTextDto text:
                RenderText(drawingContext, text);
                break;
            case CanvasImageDto image:
                RenderImage(drawingContext, image);
                break;
            case CanvasPlaceholderDto placeholder:
                DrawPlaceholder(drawingContext, placeholder.Bounds, GetPlaceholderLabel(placeholder.Kind));
                break;
            default:
                DrawPlaceholder(drawingContext, canvasObject.Bounds, "暂不支持");
                break;
        }
    }

    private static void RenderStroke(DrawingContext drawingContext, CanvasStrokeDto stroke)
    {
        if (stroke.Points.Count < 2 || !float.IsFinite(stroke.Style.Thickness) || stroke.Style.Thickness <= 0)
        {
            DrawPlaceholder(drawingContext, stroke.Bounds, "笔画无效");
            return;
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(ToPoint(stroke.Points[0]), stroke.Style.IsFilled, false);
            foreach (var point in stroke.Points.Skip(1))
                context.LineTo(ToPoint(point), stroke.Style.IsAntiAlias, false);
        }
        geometry.Freeze();

        var color = ToColor(stroke.Style.ColorArgb);
        if (stroke.Style.PenKind == CanvasPenKind.Highlighter)
            color = Color.FromArgb(120, color.R, color.G, color.B);
        var pen = CreateRoundPen(color, stroke.Style.Thickness);
        drawingContext.DrawGeometry(stroke.Style.IsFilled ? CreateBrush(color) : null, pen, geometry);
    }

    private void DrawInkStroke(
        DrawingContext drawingContext,
        IReadOnlyList<ProductInkPoint> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(points[0].X, points[0].Y), false, false);
            for (var index = 1; index < points.Count; index++)
                context.LineTo(new Point(points[index].X, points[index].Y), true, false);
        }
        geometry.Freeze();

        var color = InkColor;
        if (PenKind == ProductPenKind.Highlighter)
            color = Color.FromArgb(120, color.R, color.G, color.B);
        var thickness = double.IsFinite(InkThickness) && InkThickness > 0
            ? InkThickness
            : DefaultInkThickness;
        drawingContext.DrawGeometry(null, CreateRoundPen(color, thickness), geometry);
    }

    private static void RenderShape(DrawingContext drawingContext, CanvasShapeDto shape)
    {
        if (!float.IsFinite(shape.StrokeWidth) || shape.StrokeWidth <= 0)
        {
            DrawPlaceholder(drawingContext, shape.Bounds, "形状无效");
            return;
        }

        var fill = shape.IsFilled ? CreateBrush(ToColor(shape.FillArgb)) : null;
        var pen = CreateRoundPen(ToColor(shape.StrokeArgb), shape.StrokeWidth);
        var bounds = new Rect(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Width, shape.Bounds.Height);
        switch (shape.ShapeKind)
        {
            case CanvasShapeKind.Rectangle:
                drawingContext.DrawRectangle(fill, pen, bounds);
                break;
            case CanvasShapeKind.Circle:
                drawingContext.DrawEllipse(fill, pen, bounds.Location + new Vector(bounds.Width / 2, bounds.Height / 2), bounds.Width / 2, bounds.Height / 2);
                break;
            case CanvasShapeKind.Line:
                drawingContext.DrawLine(pen, new Point(bounds.Left, bounds.Top + bounds.Height / 2), new Point(bounds.Right, bounds.Top + bounds.Height / 2));
                break;
            case CanvasShapeKind.Arrow:
                RenderArrow(drawingContext, pen, bounds);
                break;
            case CanvasShapeKind.Triangle:
                RenderTriangle(drawingContext, fill, pen, bounds);
                break;
            default:
                DrawPlaceholder(drawingContext, shape.Bounds, "形状无效");
                break;
        }
    }

    private static void RenderPath(DrawingContext drawingContext, CanvasPathDto path)
    {
        if (string.IsNullOrWhiteSpace(path.PathData) ||
            path.PathData.Length > ProductDocumentLimits.MaxCanvasPathCharacters ||
            !float.IsFinite(path.StrokeWidth) || path.StrokeWidth <= 0)
        {
            DrawPlaceholder(drawingContext, path.Bounds, "路径无效");
            return;
        }

        try
        {
            var geometry = Geometry.Parse(path.PathData);
            geometry.Freeze();
            drawingContext.DrawGeometry(
                path.IsFilled ? CreateBrush(ToColor(path.FillArgb)) : null,
                CreateRoundPen(ToColor(path.StrokeArgb), path.StrokeWidth),
                geometry);
        }
        catch (FormatException)
        {
            DrawPlaceholder(drawingContext, path.Bounds, "路径无效");
        }
    }

    private void RenderText(DrawingContext drawingContext, CanvasTextDto text)
    {
        if (text.Content.Length > ProductDocumentLimits.MaxCanvasTextCharacters ||
            string.IsNullOrWhiteSpace(text.Style.FontFamily) ||
            text.Style.FontFamily.Length > ProductDocumentLimits.MaxCanvasFontFamilyCharacters ||
            !float.IsFinite(text.Style.FontSize) || text.Style.FontSize <= 0)
        {
            DrawPlaceholder(drawingContext, text.Bounds, "文本无效");
            return;
        }

        try
        {
            var formatted = new FormattedText(
                text.Content,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(text.Style.FontFamily),
                text.Style.FontSize,
                CreateBrush(ToColor(text.Style.ColorArgb)),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            if (text.Content.Length > 0)
            {
                if (text.Style.Bold)
                    formatted.SetFontWeight(FontWeights.Bold, 0, text.Content.Length);
                if (text.Style.Italic)
                    formatted.SetFontStyle(FontStyles.Italic, 0, text.Content.Length);
            }

            drawingContext.DrawText(formatted, new Point(text.Bounds.X, text.Bounds.Y));
        }
        catch (ArgumentException)
        {
            DrawPlaceholder(drawingContext, text.Bounds, "文本无效");
        }
    }

    private static void RenderImage(DrawingContext drawingContext, CanvasImageDto image)
    {
        var bitmap = TryDecodeImage(image.DisplayBytes);
        if (bitmap is null)
        {
            DrawPlaceholder(drawingContext, image.Bounds, "图片不可用");
            return;
        }

        drawingContext.DrawImage(bitmap, new Rect(
            image.Bounds.X,
            image.Bounds.Y,
            image.Bounds.Width,
            image.Bounds.Height));
    }

    private static BitmapSource? TryDecodeImage(ReadOnlyMemory<byte> displayBytes)
    {
        if (displayBytes.IsEmpty || displayBytes.Length > ProductDocumentLimits.MaxCanvasImageBytes)
            return null;

        try
        {
            using var stream = new MemoryStream(displayBytes.ToArray(), writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 2048;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is ArgumentException or FileFormatException or NotSupportedException)
        {
            return null;
        }
    }

    private static void RenderArrow(DrawingContext drawingContext, Pen pen, Rect bounds)
    {
        var from = new Point(bounds.Left, bounds.Top + bounds.Height / 2);
        var to = new Point(bounds.Right, bounds.Top + bounds.Height / 2);
        drawingContext.DrawLine(pen, from, to);
        var length = Math.Max(1, bounds.Width);
        var headSize = Math.Min(length * 0.25, 20);
        drawingContext.DrawLine(pen, to, new Point(to.X - headSize, to.Y - headSize / 2));
        drawingContext.DrawLine(pen, to, new Point(to.X - headSize, to.Y + headSize / 2));
    }

    private static void RenderTriangle(DrawingContext drawingContext, Brush? fill, Pen pen, Rect bounds)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(bounds.Left + bounds.Width / 2, bounds.Top), true, true);
            context.LineTo(new Point(bounds.Right, bounds.Bottom), true, false);
            context.LineTo(new Point(bounds.Left, bounds.Bottom), true, false);
        }
        geometry.Freeze();
        drawingContext.DrawGeometry(fill, pen, geometry);
    }

    private static void DrawPlaceholder(DrawingContext drawingContext, CanvasBoundsDto bounds, string label)
    {
        var rectangle = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var pen = new Pen(Brushes.SlateGray, 1) { DashStyle = DashStyles.Dash };
        drawingContext.DrawRectangle(new SolidColorBrush(Color.FromArgb(32, 100, 116, 139)), pen, rectangle);
        var formatted = new FormattedText(
            label,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            Math.Max(10, Math.Min(18, rectangle.Height / 4)),
            Brushes.SlateGray,
            1);
        drawingContext.DrawText(formatted, new Point(rectangle.Left + 4, rectangle.Top + 4));
    }

    private static void DrawEmptyCanvas(DrawingContext drawingContext, Size availableSize)
    {
        drawingContext.DrawRectangle(Brushes.WhiteSmoke, new Pen(Brushes.SlateGray, 1), new Rect(new Point(), availableSize));
        var formatted = new FormattedText(
            "暂无可显示画布",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            14,
            Brushes.SlateGray,
            1);
        drawingContext.DrawText(formatted, new Point(12, 12));
    }

    private static Pen CreateRoundPen(Color color, double thickness) =>
        new(CreateBrush(color), thickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color ToColor(uint argb) => Color.FromArgb(
        (byte)(argb >> 24),
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);

    private static Point ToPoint(CanvasPointDto point) => new(point.X, point.Y);

    private static string GetPlaceholderLabel(CanvasPlaceholderKind kind) => kind switch
    {
        CanvasPlaceholderKind.Truncated => "内容已截断",
        CanvasPlaceholderKind.ImageUnavailable => "图片不可用",
        CanvasPlaceholderKind.InvalidContent => "内容无效",
        _ => "暂不支持",
    };
}
