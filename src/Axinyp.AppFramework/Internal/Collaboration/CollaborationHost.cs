using Microsoft.Extensions.Hosting;

namespace Axinyp.AppFramework.Internal.Collaboration;

/// <summary>在进入 Generic Host 或插件宿主的停机事务之前拒绝自等待，不接管停止与清理责任。</summary>
internal sealed class CollaborationHost(IHost inner, CollaborationHub hub) : IHost, IAsyncDisposable
{
    public IServiceProvider Services => inner.Services;

    public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        CheckForSelfWait();
        return inner.StopAsync(cancellationToken);
    }

    public void Dispose()
    {
        CheckForSelfWait();
        inner.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        CheckForSelfWait();
        if (inner is IAsyncDisposable asyncHost) return asyncHost.DisposeAsync();
        inner.Dispose();
        return ValueTask.CompletedTask;
    }

    private void CheckForSelfWait()
    {
        if (hub.IsExecuting())
            throw new InvalidOperationException("协作回调不能等待自身宿主停止或释放，请在回调返回后由宿主协调退出。");
    }
}
