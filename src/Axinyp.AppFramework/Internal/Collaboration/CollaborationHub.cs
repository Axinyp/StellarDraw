using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Internal.Collaboration;

/// <summary>每个宿主独立的登记表。只在锁内变更登记和占用计数，不在锁内调用业务代码。</summary>
internal sealed class CollaborationHub : IDisposable, IAsyncDisposable
{
    private readonly ILogger<CollaborationHub>? _logger;
    internal readonly object Gate = new();
    internal readonly List<Binding> Bindings = [];
    private readonly List<CollaborationScope> _owners = [];
    private bool _stopping;
    internal CollaborationScope Host { get; }

    // 每个宿主独立跟踪异步调用链。嵌套的宿主命令可能仍占用上层插件，不能只检查栈顶。
    internal readonly AsyncLocal<CollaborationScope.Lease?> Current = new();

    internal bool IsExecuting(string? pluginId = null)
    {
        for (var lease = Current.Value; lease is not null; lease = lease.Parent)
        {
            if (lease.Owner is { } owner && (pluginId is null ||
                string.Equals(owner.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    public CollaborationHub(ILogger<CollaborationHub>? logger = null)
    {
        _logger = logger;
        Host = Create(null);
    }

    internal CollaborationScope Create(string? pluginId)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var scope = new CollaborationScope(this, pluginId);
            _owners.Add(scope);
            return scope;
        }
    }

    internal void Forget(CollaborationScope scope)
    {
        lock (Gate) _owners.Remove(scope);
    }

    internal void Report(string operation, Exception error)
    {
        // 不将可能带有插件栈帧的原始异常交给长寿命日志队列。
        try { _logger?.LogError(new EventId(1080, "CollaborationFailed"),
            "协作回调 {Operation} 失败：{ExceptionType}。", operation, error.GetType().FullName); }
        catch (Exception) { /* 诊断不得阻断后续回调或退出。 */ }
    }

    internal Task StopAsync()
    {
        CollaborationScope[] owners;
        lock (Gate)
        {
            _stopping = true;
            owners = _owners.ToArray();
        }
        return Task.WhenAll(owners.Select(owner => owner.CloseAsync()));
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
    public ValueTask DisposeAsync() => new(StopAsync());
}

internal enum BindingKind { Message, Command, Confirmation, Observer }

/// <summary>令牌只撤销自身。清空委托和消息类型，避免已退订的快照或令牌保留插件 ALC。</summary>
internal sealed class Binding(CollaborationScope owner, BindingKind kind, Delegate callback) : IDisposable
{
    internal CollaborationScope Owner => owner;
    internal BindingKind Kind { get; } = kind;
    internal Delegate? Callback = callback;
    internal Type? MessageType;
    internal CommandDescriptor? Command;
    internal Func<bool>? Enabled;
    internal bool Busy;
    internal bool Published => Callback is not null && owner.Active;

    internal void Clear()
    {
        Callback = null;
        Enabled = null;
        MessageType = null;
    }

    public void Dispose() => owner.Remove(this);
}
