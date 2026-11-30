using System.Threading;

namespace WhiteBoard.Client.Application.Operations;

/// <summary>
/// Client 产品作用域内的串行操作协调器。
/// 它覆盖完整的产品事务，避免文档保存和工作区命令使用彼此独立的门闩。
/// </summary>
internal interface IProductOperationCoordinator
{
    long CurrentGeneration { get; }

    long CurrentSequence { get; }

    long AdvanceGeneration();

    Task<CoordinatedOperationResult<T>> ExecuteAsync<T>(
        Func<Task<T>> operation,
        Func<T, bool>? advancesGeneration = null,
        CancellationToken cancellationToken = default);
}

internal sealed record CoordinatedOperationResult<T>(
    T Value,
    long Sequence,
    long StartingGeneration,
    long CompletionGeneration);

internal sealed class ProductOperationCoordinator : IProductOperationCoordinator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _sequence;
    private long _generation;
    private bool _disposed;

    public long CurrentGeneration => Interlocked.Read(ref _generation);

    public long CurrentSequence => Interlocked.Read(ref _sequence);

    public long AdvanceGeneration()
    {
        ThrowIfDisposed();
        return Interlocked.Increment(ref _generation);
    }

    public async Task<CoordinatedOperationResult<T>> ExecuteAsync<T>(
        Func<Task<T>> operation,
        Func<T, bool>? advancesGeneration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ThrowIfDisposed();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var sequence = Interlocked.Increment(ref _sequence);
            var startingGeneration = Interlocked.Read(ref _generation);
            var value = await operation().ConfigureAwait(false);
            if (advancesGeneration?.Invoke(value) == true)
                Interlocked.Increment(ref _generation);

            return new CoordinatedOperationResult<T>(
                value,
                sequence,
                startingGeneration,
                Interlocked.Read(ref _generation));
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ProductOperationCoordinator));
    }
}
