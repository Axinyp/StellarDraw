namespace WhiteBoard.Client.Application.Contracts;

/// <summary>
/// 面向 Client Shell 和未来受认证 transport 的稳定产品用例边界。
/// 实现只能返回产品 DTO 和稳定错误码，不能返回 legacy runtime、plugin 或 WPF 对象。
/// </summary>
internal interface IWhiteboardApplicationFacade
{
    /// <summary>获取当前工作区的不可变产品快照。</summary>
    Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
        CancellationToken cancellationToken = default);

    /// <summary>捕获同一持久化文档版本的 package 与内容标识。</summary>
    Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
        CancellationToken cancellationToken = default);

    /// <summary>获取当前持久化内容的稳定标识，不包含页面选择等视图状态。</summary>
    Task<ApplicationResult<string>> CaptureContentStampAsync(
        CancellationToken cancellationToken = default);

    /// <summary>验证并原子替换当前 runtime 文档，返回替换后的权威状态。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default);

    /// <summary>创建新的空白产品文档。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
        CancellationToken cancellationToken = default);

    /// <summary>在当前文档中添加一页并切换到该页。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
        CancellationToken cancellationToken = default);

    /// <summary>按稳定页面 ID 选择页面。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
        string pageId,
        CancellationToken cancellationToken = default);

    /// <summary>撤销当前 runtime 的下一项可撤销内容操作。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
        CancellationToken cancellationToken = default);

    /// <summary>重做当前 runtime 的下一项可重做内容操作。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
        CancellationToken cancellationToken = default);

    /// <summary>提交一条完整手写笔迹并返回权威工作区快照。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
        ProductStrokeInputDto stroke,
        CancellationToken cancellationToken = default);

    /// <summary>在文档坐标附近执行橡皮擦，返回权威工作区快照。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
        float x,
        float y,
        CancellationToken cancellationToken = default);

    /// <summary>用给定对象集合替换当前选择；空集合等价于清除选择。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
        IReadOnlyList<string> objectIds,
        CancellationToken cancellationToken = default);

    /// <summary>按文档坐标偏移移动当前选择，提交一条内容变更。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
        float dx,
        float dy,
        CancellationToken cancellationToken = default);

    /// <summary>把当前选择中的对象调整到给定轴对齐边界。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
        IReadOnlyList<ProductObjectBoundsDto> bounds,
        CancellationToken cancellationToken = default);

    /// <summary>绕文档坐标中的轴心旋转当前选择。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
        float angleDegrees,
        float pivotX,
        float pivotY,
        CancellationToken cancellationToken = default);

    /// <summary>删除当前选择中的对象并清空选择；空选择不产生内容变更。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
        CancellationToken cancellationToken = default);

    /// <summary>插入一张受验证的图片，按原始像素等比适配画布并选中新对象。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
        ProductImageInputDto image,
        CancellationToken cancellationToken = default);

    /// <summary>按画布中心点插入一段文本并选中新对象；显示尺寸由实现按内容估算。</summary>
    Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
        ProductTextInputDto text,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shell 可安全持有和呈现的工作区状态；不包含 Session、页面模型或 WPF 对象。
/// 当前页画布快照携带已过滤的对象选择集，供交互层绘制选择框。
/// </summary>
internal sealed record WorkspaceSnapshotDto(
    long Revision,
    CanvasSizeDto CanvasSize,
    IReadOnlyList<WorkspacePageDto> Pages,
    string CurrentPageId,
    int CurrentPageIndex,
    HistoryAvailabilityDto History,
    CanvasSnapshotDto CurrentCanvas);

/// <summary>产品层的逻辑画布尺寸。</summary>
internal sealed record CanvasSizeDto(float Width, float Height);

/// <summary>Shell 所需的页面元数据。</summary>
internal sealed record WorkspacePageDto(
    string Id,
    string Title,
    string Background,
    int Index,
    long Revision);

/// <summary>
/// 当前页面的只读显示模型。对象已由 adapter 过滤、排序和脱敏，不能反向取得 legacy 页面数据；
/// <see cref="SelectedObjectIds"/> 只包含当前页快照中仍可显示的对象标识。
/// </summary>
internal sealed record CanvasSnapshotDto(
    string PageId,
    long Revision,
    CanvasSizeDto CanvasSize,
    string Background,
    IReadOnlyList<CanvasObjectDto> Objects,
    IReadOnlyList<string>? SelectedObjectIds = null);

/// <summary>画布对象共同的安全显示元数据。</summary>
internal abstract record CanvasObjectDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform);

/// <summary>对象在画布逻辑坐标系中的轴对齐边界。</summary>
internal sealed record CanvasBoundsDto(float X, float Y, float Width, float Height);

/// <summary>
/// 行向量 2D transform：x'=x·M11+y·M21+OffsetX，y'=x·M12+y·M22+OffsetY。
/// </summary>
internal sealed record CanvasTransformDto(
    float M11,
    float M12,
    float M21,
    float M22,
    float OffsetX,
    float OffsetY);

/// <summary>压力信息已脱敏后的笔画采样点。</summary>
internal sealed record CanvasPointDto(float X, float Y);

/// <summary>只读笔画显示数据。</summary>
internal sealed record CanvasStrokeDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    IReadOnlyList<CanvasPointDto> Points,
    CanvasStrokeStyleDto Style) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>产品 renderer 所需的笔画样式。</summary>
internal sealed record CanvasStrokeStyleDto(
    CanvasPenKind PenKind,
    uint ColorArgb,
    float Thickness,
    bool IsFilled,
    bool IsAntiAlias);

/// <summary>笔画的只读显示笔型。</summary>
internal enum CanvasPenKind
{
    Pen,
    Highlighter,
    Marker,
    Eraser,
}

/// <summary>只读几何形状显示数据。</summary>
internal sealed record CanvasShapeDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    CanvasShapeKind ShapeKind,
    uint FillArgb,
    uint StrokeArgb,
    float StrokeWidth,
    bool IsFilled) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>产品 renderer 支持的形状类型。</summary>
internal enum CanvasShapeKind
{
    Rectangle,
    Circle,
    Line,
    Arrow,
    Triangle,
}

/// <summary>只读 SVG 路径显示数据。</summary>
internal sealed record CanvasPathDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    string PathData,
    uint FillArgb,
    uint StrokeArgb,
    float StrokeWidth,
    bool IsFilled) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>只读文本显示数据。</summary>
internal sealed record CanvasTextDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    string Content,
    CanvasTextStyleDto Style) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>产品 renderer 所需的文本样式。</summary>
internal sealed record CanvasTextStyleDto(
    string FontFamily,
    float FontSize,
    bool Bold,
    bool Italic,
    uint ColorArgb);

/// <summary>
/// 已经 adapter 验证并复制的图片显示数据。空字节表示资源不可用，renderer 必须显示占位符。
/// </summary>
internal sealed record CanvasImageDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    ReadOnlyMemory<byte> DisplayBytes) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>
/// 不宜向产品边界公开细节的对象显示占位符，例如 Document、MindMap、Table 或受限内容。
/// </summary>
internal sealed record CanvasPlaceholderDto(
    string Id,
    int ZIndex,
    CanvasBoundsDto Bounds,
    CanvasTransformDto Transform,
    CanvasPlaceholderKind Kind) : CanvasObjectDto(Id, ZIndex, Bounds, Transform);

/// <summary>脱敏占位符分类，不携带外部路径、引用或内部结构。</summary>
internal enum CanvasPlaceholderKind
{
    Unsupported,
    Truncated,
    ImageUnavailable,
    InvalidContent,
}

/// <summary>Shell 可呈现的撤销和重做可用性。</summary>
internal sealed record HistoryAvailabilityDto(bool CanUndo, bool CanRedo);

/// <summary>工作区操作后的权威快照与不透明内容标识。</summary>
internal sealed record WorkspaceOperationResultDto(
    bool ContentChanged,
    WorkspaceSnapshotDto Workspace,
    string ContentStamp);

/// <summary>
/// 一次完整手写笔迹输入。坐标是当前页的文档坐标，压感已归一化到 0..1。
/// <see cref="Style"/> 未提供时按画笔、黑色、3 像素提交。
/// </summary>
internal sealed record ProductStrokeInputDto(
    IReadOnlyList<ProductStrokePointDto> Points,
    ProductStrokeStyleDto? Style = null);

/// <summary>笔迹样式；颜色为 ARGB，粗细是文档坐标下的像素宽度。</summary>
internal sealed record ProductStrokeStyleDto(
    CanvasPenKind PenKind,
    uint ColorArgb,
    float Thickness);

/// <summary>
/// 待插入图片的压缩字节与画布上的插入中心点；
/// 显示尺寸由实现按原始像素与画布大小等比适配，不做放大。
/// </summary>
internal sealed record ProductImageInputDto(
    byte[] Bytes,
    float CenterX,
    float CenterY);

/// <summary>
/// 待插入文本的内容、画布上的目标中心点与可选样式；
/// 未提供样式时按微软雅黑、24 像素、黑色插入。
/// </summary>
internal sealed record ProductTextInputDto(
    string Content,
    float CenterX,
    float CenterY,
    ProductTextStyleDto? Style = null);

/// <summary>文本样式；颜色为 ARGB，字号是文档坐标下的像素大小。</summary>
internal sealed record ProductTextStyleDto(
    string FontFamily,
    float FontSize,
    bool Bold,
    bool Italic,
    uint ColorArgb);

/// <summary>选择对象的目标轴对齐边界，坐标是当前页的文档坐标。</summary>
internal sealed record ProductObjectBoundsDto(
    string Id,
    float X,
    float Y,
    float Width,
    float Height);

/// <summary>笔迹采样点；压力只作为持久化输入，不参与产品显示契约。</summary>
internal sealed record ProductStrokePointDto(float X, float Y, float Pressure);

/// <summary>同一持久化文档版本的 package 与不透明内容标识。</summary>
internal sealed record DocumentPackageSnapshotDto(
    byte[] Package,
    string ContentStamp);

/// <summary>
/// 产品用例向 UI 或 transport 返回的稳定结果。
/// </summary>
/// <typeparam name="T">成功时的 DTO 类型。</typeparam>
internal sealed record ApplicationResult<T>(T? Value, ProductErrorCode? ErrorCode)
{
    /// <summary>指示调用是否成功。</summary>
    internal bool Succeeded => ErrorCode is null;

    /// <summary>创建成功结果。</summary>
    internal static ApplicationResult<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ApplicationResult<T>(value, null);
    }

    /// <summary>创建不含原始异常的失败结果。</summary>
    internal static ApplicationResult<T> Failure(ProductErrorCode errorCode) =>
        new(default, errorCode);
}

/// <summary>跨 Shell 和未来 transport 保持稳定的产品错误分类。</summary>
internal enum ProductErrorCode
{
    /// <summary>产品 runtime 尚不可用。</summary>
    RuntimeUnavailable,

    /// <summary>调用方取消了操作。</summary>
    OperationCancelled,

    /// <summary>文档 package 无效或超出产品限制。</summary>
    DocumentInvalid,

    /// <summary>请求的页面不存在或页面标识无效。</summary>
    PageNotFound,

    /// <summary>文档文件存储失败。</summary>
    StorageFailure,

    /// <summary>操作在边界内超时。</summary>
    OperationTimedOut,

    /// <summary>内部失败，详细诊断仅写入应用日志。</summary>
    InternalFailure,
}

internal static class ProductDocumentLimits
{
    internal const int MaxPackageBytes = 250 * 1024 * 1024;
    internal const int MaxCanvasObjectCount = 10_000;
    internal const int MaxCanvasStrokePointCount = 10_000;
    internal const int MaxCanvasPathCharacters = 64 * 1024;
    internal const int MaxCanvasTextCharacters = 32 * 1024;
    internal const int MaxCanvasFontFamilyCharacters = 256;
    internal const int MaxCanvasImageBytes = 20 * 1024 * 1024;
    internal const float MaxStrokeThickness = 64f;
    internal const float MaxCanvasTextFontSize = 256f;
}
