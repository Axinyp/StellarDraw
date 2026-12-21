using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Internal.Collaboration;

/// <summary>根容器和各插件容器各自拥有一份入口；插件启动完成前只暂存，不对外发布。</summary>
internal sealed partial class CollaborationScope(CollaborationHub hub, string? pluginId) :
    IMessageBus, ICommandRegistry, IBackgroundTasks, IInteractionService
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;
    private int _uses;
    internal bool Active { get; private set; } = pluginId is null;
    internal string? PluginId => pluginId;

    internal void Activate()
    {
        bool changed;
        lock (hub.Gate)
        {
            CheckOpen();
            if (Active) return;
            Active = true;
            changed = hub.Bindings.Any(b => b.Owner == this && b.Command is not null);
        }
        if (changed) NotifyChanged();
    }

    internal void Remove(Binding binding)
    {
        bool changed;
        lock (hub.Gate)
        {
            if (!hub.Bindings.Remove(binding)) return;
            changed = binding.Published && binding.Command is not null;
            binding.Clear();
        }
        if (changed) NotifyChanged();
    }

    internal Task CloseAsync()
    {
        var changed = false;
        lock (hub.Gate)
        {
            if (_closing) return _closed.Task;
            _closing = true;
            hub.Bindings.RemoveAll(binding =>
            {
                if (binding.Owner != this) return false;
                changed |= Active && binding.Command is not null;
                binding.Clear();
                return true;
            });
            Active = false;
            if (_uses == 0) _idle.TrySetResult();
        }
        _ = DrainAsync(changed);
        return _closed.Task;
    }

    private async Task DrainAsync(bool changed)
    {
        if (changed) NotifyChanged();
        try { await _stopping.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) { hub.Report("cancel", ex); }
        await _idle.Task.ConfigureAwait(false);
        _stopping.Dispose();
        _closed.TrySetResult();
        hub.Forget(this);
    }

    private void CheckOpen() => ObjectDisposedException.ThrowIf(_closing, this);

    // 取得登记和增加计数必须共享同一临界区；已入场的操作结束前不能释放插件容器。
    private Lease Enter()
    {
        lock (hub.Gate)
        {
            CheckOpen();
            _uses++;
            return hub.Current.Value = new Lease(this, hub.Current.Value);
        }
    }

    private void Leave(Lease? parent)
    {
        hub.Current.Value = parent;
        lock (hub.Gate)
        {
            if (--_uses == 0 && _closing) _idle.TrySetResult();
        }
    }

    internal sealed class Lease(CollaborationScope owner, Lease? parent) : IDisposable
    {
        private CollaborationScope? _owner = owner;
        internal CollaborationScope? Owner => Volatile.Read(ref _owner);
        internal Lease? Parent { get; } = parent;
        public CancellationToken Token => Owner!._stopping.Token;

        // 子任务可能已捕获旧 ExecutionContext。共享节点失效后不再阻止退出，也不保留容器。
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(Parent);
    }

    public IDisposable Subscribe<T>(Func<T, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (hub.Gate)
        {
            CheckOpen();
            var entry = new Binding(this, BindingKind.Message, handler) { MessageType = typeof(T) };
            hub.Bindings.Add(entry);
            return entry;
        }
    }

    public async Task PublishAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        using var sender = Enter();
        using var publish = CancellationTokenSource.CreateLinkedTokenSource(sender.Token, cancellationToken);
        publish.Token.ThrowIfCancellationRequested();
        Binding[] targets;
        lock (hub.Gate)
            targets = hub.Bindings.Where(b => b.Published && b.MessageType == typeof(T)).ToArray();
        foreach (var target in targets)
        {
            publish.Token.ThrowIfCancellationRequested();
            await DeliverAsync(target, message, publish.Token).ConfigureAwait(false);
        }
        publish.Token.ThrowIfCancellationRequested();
    }

    private async Task DeliverAsync<T>(Binding target, T message, CancellationToken token)
    {
        Func<T, CancellationToken, Task> handler;
        Lease receiver;
        lock (hub.Gate)
        {
            if (!target.Published) return;
            handler = (Func<T, CancellationToken, Task>)target.Callback!;
            receiver = target.Owner.Enter();
        }
        using (receiver)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(receiver.Token, token))
        {
            try { await handler(message, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception ex) { hub.Report("message", ex); }
        }
    }

    public IDisposable RegisterConfirmation(Func<ConfirmationRequest, CancellationToken, Task<bool>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (hub.Gate)
        {
            CheckOpen();
            if (pluginId is not null || hub.Bindings.Any(b => b.Kind == BindingKind.Confirmation))
                throw new InvalidOperationException("只能由宿主登记一个确认处理器。");
            var binding = new Binding(this, BindingKind.Confirmation, handler);
            hub.Bindings.Add(binding);
            return binding;
        }
    }

    public async Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        using var caller = Enter();
        Func<ConfirmationRequest, CancellationToken, Task<bool>> handler;
        Lease receiver;
        lock (hub.Gate)
        {
            var entry = hub.Bindings.FirstOrDefault(b => b.Kind == BindingKind.Confirmation);
            if (entry is null) return false;
            handler = (Func<ConfirmationRequest, CancellationToken, Task<bool>>)entry.Callback!;
            receiver = entry.Owner.Enter();
        }
        using (receiver)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, caller.Token, receiver.Token))
        {
            var result = await handler(request, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
    }

    public Task NotifyAsync(AppNotification notification, CancellationToken cancellationToken = default)
        => PublishAsync(notification, cancellationToken);
}
