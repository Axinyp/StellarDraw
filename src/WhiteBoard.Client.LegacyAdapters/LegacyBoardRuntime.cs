using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Core.Domain;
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
            return await session.CaptureUiSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<byte[]> CapturePackageAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            var document = await session.CaptureDocumentAsync(cancellationToken)
                .ConfigureAwait(false);
            return WhiteboardDocumentSerializer.Serialize(document);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default)
    {
        if (package.Length is 0 or > ProductDocumentLimits.MaxPackageBytes)
            throw new InvalidDataException("白板文档大小无效。");

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            var document = WhiteboardDocumentSerializer.Deserialize(package.ToArray());
            var session = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            await session.ReplaceDocumentAsync(document, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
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
        }
        finally
        {
            _lifecycleGate.Release();
        }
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
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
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

internal sealed class LegacyBoardRuntimeUnavailableException : Exception
{
}
