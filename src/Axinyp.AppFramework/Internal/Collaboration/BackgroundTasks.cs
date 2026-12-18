namespace Axinyp.AppFramework.Internal.Collaboration;

internal sealed partial class CollaborationScope
{
    private readonly Dictionary<string, CancellationTokenSource> _jobs = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Running
    {
        get { lock (hub.Gate) return Array.AsReadOnly(_jobs.Keys.ToArray()); }
    }

    public async Task RunAsync(string id, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(work);
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = Enter();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, cancellationToken);
        lock (hub.Gate)
        {
            if (!_jobs.TryAdd(id, cancellation)) throw new InvalidOperationException($"任务 {id} 正在执行。");
        }
        try
        {
            var token = cancellation.Token;
            await Task.Run(() => work(token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) { hub.Report("background-task", ex); throw; }
        finally { lock (hub.Gate) _jobs.Remove(id); }
    }

    public bool Cancel(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        CancellationTokenSource? source;
        lock (hub.Gate) _jobs.TryGetValue(id, out source);
        if (source is null) return false;
        try { source.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        catch (AggregateException ex) { hub.Report("task-cancel", ex); }
        return true;
    }
}
