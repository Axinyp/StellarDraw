using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Contracts.Services;
using WhiteBoard.Core.Domain;
using WhiteBoard.Core.Domain.Objects;
using WhiteBoard.Core.Services;

namespace WhiteBoard.Client.LegacyAdapters;

/// <summary>
/// 私有拥有单个 legacy WhiteboardSession 的产品 runtime。
/// 调用方只能获得由 Session 执行器产生的快照，不能取得 Session 引用。
/// </summary>
internal sealed class LegacyBoardRuntime : IAsyncDisposable
{
    private readonly Func<WhiteboardSession> _sessionFactory;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _sessionLifetime = new();
    private WhiteboardSession? _session;
    private bool _disposed;

    internal LegacyBoardRuntime(Func<WhiteboardSession>? sessionFactory = null)
    {
        _sessionFactory = sessionFactory ?? (static () => new WhiteboardSession());
    }

    internal async Task<SessionUiSnapshot> CaptureUiSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            return await session.CaptureUiSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimePackageSnapshot> CapturePackageSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var document = await session.CaptureDocumentAsync(cancellationToken).ConfigureAwait(false);
            return new RuntimePackageSnapshot(
                WhiteboardDocumentSerializer.Serialize(document),
                ComputeContentStamp(document));
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<string> CaptureContentStampAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var document = await session.CaptureDocumentAsync(cancellationToken).ConfigureAwait(false);
            return ComputeContentStamp(document);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default)
    {
        if (package.Length is 0 or > ProductDocumentLimits.MaxPackageBytes)
            throw new InvalidDataException("白板文档大小无效。");

        cancellationToken.ThrowIfCancellationRequested();
        var document = await Task.Run(
                () => WhiteboardDocumentSerializer.Deserialize(package.ToArray()),
                cancellationToken)
            .ConfigureAwait(false);
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.ReplaceDocumentAsync(document, cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> CreateNewDocumentAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.ReplaceDocumentAsync(CreateEmptyDocument(), cancellationToken)
                .ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> AddPageAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.AddPageAsync(ct: cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> SelectPageAsync(
        string pageId,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            if (!await session.GoToPageAsync(pageId, cancellationToken).ConfigureAwait(false))
                throw new LegacyBoardPageNotFoundException();

            return await CaptureOperationResultAsync(session, contentChanged: false, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> UndoAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var operation = await session.UndoAsync(cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> RedoAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var operation = await session.RedoAsync(cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> CommitStrokeAsync(
        IReadOnlyList<PressurePoint> points,
        StrokeStyle style,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.AddStrokeAsync(new StrokeObject(points, style), cancellationToken)
                .ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> EraseAtAsync(
        float x,
        float y,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var operation = await session.EraseAtAsync(x, y, cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> SetSelectionAsync(
        IReadOnlyList<Guid> objectIds,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.SetSelectedObjectIdsAsync(objectIds, cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: false, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> MoveSelectionAsync(
        float dx,
        float dy,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var selectedIds = await session.GetSelectedObjectIdsAsync(cancellationToken).ConfigureAwait(false);
            if (selectedIds.Count == 0)
            {
                return await CaptureOperationResultAsync(session, contentChanged: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            var operation = await session.MoveObjectsAsync(selectedIds, dx, dy, ct: cancellationToken)
                .ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> ResizeSelectionAsync(
        IReadOnlyList<(Guid Id, float X, float Y, float Width, float Height)> bounds,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var operation = await session.ResizeBoundsAsync(bounds, cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> RotateSelectionAsync(
        float angleDegrees,
        float pivotX,
        float pivotY,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var selectedIds = await session.GetSelectedObjectIdsAsync(cancellationToken).ConfigureAwait(false);
            if (selectedIds.Count == 0)
            {
                return await CaptureOperationResultAsync(session, contentChanged: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            var operation = await session.RotateObjectsAsync(
                    selectedIds,
                    angleDegrees,
                    pivotX,
                    pivotY,
                    cancellationToken)
                .ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> DeleteSelectionAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var selectedIds = await session.GetSelectedObjectIdsAsync(cancellationToken).ConfigureAwait(false);
            if (selectedIds.Count == 0)
            {
                return await CaptureOperationResultAsync(session, contentChanged: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            var operation = await session.DeleteObjectsAsync(selectedIds, ct: cancellationToken)
                .ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, operation.Changed, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> InsertImageAsync(
        byte[] bytes,
        float centerX,
        float centerY,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            if (!ImageAssetValidator.TryValidate(bytes, out var info) || info is null)
                throw new InvalidDataException("图片格式或内容无效。");

            var snapshot = await session.CaptureUiSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var canvasWidth = snapshot.CanvasSize.Width;
            var canvasHeight = snapshot.CanvasSize.Height;
            var (width, height) = FitImageToCanvas(info.Width, info.Height, canvasWidth, canvasHeight);
            var x = Math.Clamp(centerX - width / 2, 0, Math.Max(0, canvasWidth - width));
            var y = Math.Clamp(centerY - height / 2, 0, Math.Max(0, canvasHeight - height));

            var assetId = RawImageAssetStore.ComputeAssetId(bytes);
            if (!RawImageAssetStore.TryStore(assetId, bytes))
                throw new InvalidDataException("图片无法加入当前白板。");

            var image = new ImageObject(assetId, x, y, width, height);
            await session.AddImageAsync(image, ct: cancellationToken).ConfigureAwait(false);
            await session.SetSelectedObjectIdsAsync([image.Id], cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<RuntimeWorkspaceOperationResult> InsertTextAsync(
        string content,
        TextStyle style,
        float centerX,
        float centerY,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = await session.CaptureUiSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var canvasWidth = snapshot.CanvasSize.Width;
            var canvasHeight = snapshot.CanvasSize.Height;
            var (width, height) = EstimateTextBounds(
                content,
                style.FontSize,
                canvasWidth,
                canvasHeight);
            var x = Math.Clamp(centerX - width / 2, 0, Math.Max(0, canvasWidth - width));
            var y = Math.Clamp(centerY - height / 2, 0, Math.Max(0, canvasHeight - height));

            var text = new TextObject(content, style, x, y, width, height);
            await session.AddTextObjectAsync(text, ct: cancellationToken).ConfigureAwait(false);
            await session.SetSelectedObjectIdsAsync([text.Id], cancellationToken).ConfigureAwait(false);
            return await CaptureOperationResultAsync(session, contentChanged: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private static (float Width, float Height) FitImageToCanvas(
        int pixelWidth,
        int pixelHeight,
        float canvasWidth,
        float canvasHeight)
    {
        var maxWidth = Math.Max(1f, canvasWidth * 0.8f);
        var maxHeight = Math.Max(1f, canvasHeight * 0.8f);
        var scale = Math.Min(1.0, Math.Min(maxWidth / pixelWidth, maxHeight / pixelHeight));
        return ((float)(pixelWidth * scale), (float)(pixelHeight * scale));
    }

    // 适配层拿不到字体度量，按全角 1em、半角 0.55em、行高 1.35em 估算选择框。
    private static (float Width, float Height) EstimateTextBounds(
        string content,
        float fontSize,
        float canvasWidth,
        float canvasHeight)
    {
        var lines = content.Split('\n');
        var maxLineWidth = 0f;
        foreach (var line in lines)
        {
            var lineWidth = 0f;
            foreach (var character in line)
                lineWidth += (char.IsAscii(character) ? 0.55f : 1.0f) * fontSize;
            maxLineWidth = Math.Max(maxLineWidth, lineWidth);
        }

        var width = Math.Clamp(maxLineWidth, fontSize * 2, Math.Max(fontSize * 2, canvasWidth * 0.8f));
        var height = Math.Min(lines.Length * fontSize * 1.35f, Math.Max(fontSize, canvasHeight));
        return (width, height);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            var session = _session;
            _session = null;
            if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
            _sessionLifetime.Dispose();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private static WhiteboardDocumentSnapshot CreateEmptyDocument()
    {
        var page = new PageModel(title: "第一页", background: "white");
        return new WhiteboardDocumentSnapshot(
            Guid.NewGuid().ToString("N"),
            new CanvasSizeSnapshot(1920f, 1080f),
            [new WhiteboardDocumentPageSnapshot(
                page.Id,
                page.Title,
                page.Background,
                PageSerializer.Serialize(page))],
            CurrentPageIndex: 0,
            new Dictionary<string, byte[]>(StringComparer.Ordinal));
    }

    private static async Task<RuntimeWorkspaceOperationResult> CaptureOperationResultAsync(
        WhiteboardSession session,
        bool contentChanged,
        CancellationToken cancellationToken)
    {
        var workspace = await session.CaptureUiSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var document = await session.CaptureDocumentAsync(cancellationToken).ConfigureAwait(false);
        return new RuntimeWorkspaceOperationResult(
            workspace,
            ComputeContentStamp(document),
            contentChanged);
    }

    private static string ComputeContentStamp(WhiteboardDocumentSnapshot document)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(hash, "stellardraw.product-content.v1");
        AppendString(hash, document.DocumentId);
        AppendSingle(hash, document.CanvasSize.Width);
        AppendSingle(hash, document.CanvasSize.Height);
        AppendInt32(hash, document.Pages.Count);
        foreach (var page in document.Pages)
        {
            AppendString(hash, page.Id);
            AppendString(hash, page.Title);
            AppendString(hash, page.Background);
            AppendBytes(hash, page.Data);
        }

        var assets = document.Assets.OrderBy(pair => pair.Key, StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            AppendString(hash, asset.Key);
            AppendBytes(hash, asset.Value);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendSingle(IncrementalHash hash, float value) =>
        AppendInt32(hash, BitConverter.SingleToInt32Bits(value));

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> data = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(data, value);
        hash.AppendData(data);
    }

    private static void AppendString(IncrementalHash hash, string value) =>
        AppendBytes(hash, Encoding.UTF8.GetBytes(value));

    private static void AppendBytes(IncrementalHash hash, byte[] value)
    {
        AppendInt32(hash, value.Length);
        hash.AppendData(value);
    }

    private async Task<WhiteboardSession> EnsureStartedAsync(
        CancellationToken cancellationToken)
    {
        if (_session is not null)
            return _session;

        WhiteboardSession? session = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session = _sessionFactory();
            await session.StartAsync(_sessionLifetime.Token).ConfigureAwait(false);
            _session = session;
            return session;
        }
        catch
        {
            if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new LegacyBoardRuntimeUnavailableException();
    }
}

internal sealed record RuntimePackageSnapshot(byte[] Package, string ContentStamp);

internal sealed record RuntimeWorkspaceOperationResult(
    SessionUiSnapshot Workspace,
    string ContentStamp,
    bool ContentChanged);

internal sealed class LegacyBoardRuntimeUnavailableException : Exception
{
}

internal sealed class LegacyBoardPageNotFoundException : Exception
{
}
