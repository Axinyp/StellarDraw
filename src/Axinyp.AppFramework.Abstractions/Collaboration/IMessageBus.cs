namespace Axinyp.AppFramework.Abstractions.Collaboration;

/// <summary>进程内强类型消息。按注册顺序在发布方上下文开始调用，不承诺 UI 线程亲和。</summary>
public interface IMessageBus
{
    /// <summary>订阅精确的消息类型。释放返回值即可退订；插件退出时自动退订。</summary>
    IDisposable Subscribe<T>(Func<T, CancellationToken, Task> handler);

    /// <summary>等待所有订阅者，隔离并记录单个处理器失败；发布方取消则停止分发。</summary>
    Task PublishAsync<T>(T message, CancellationToken cancellationToken = default);
}

/// <summary>非阻塞通知的展示级别。</summary>
public enum NotificationLevel
{
    /// <summary>普通信息。</summary>
    Information,
    /// <summary>警告。</summary>
    Warning,
    /// <summary>错误。</summary>
    Error,
}

/// <summary>通过消息总线发送给宿主展示的通知。</summary>
public sealed record AppNotification(string Message, NotificationLevel Level = NotificationLevel.Information);

/// <summary>请求用户确认。宿主负责展示和 UI 线程调度。</summary>
public sealed record ConfirmationRequest(string Title, string Message);

/// <summary>无 UI 依赖的通知和确认入口。</summary>
public interface IInteractionService
{
    /// <summary>注册唯一确认处理器；仅宿主有权注册，释放返回值可撤销。</summary>
    IDisposable RegisterConfirmation(Func<ConfirmationRequest, CancellationToken, Task<bool>> handler);

    /// <summary>未安装确认处理器时一律拒绝。</summary>
    Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default);

    /// <summary>通过消息总线发布 AppNotification。</summary>
    Task NotifyAsync(AppNotification notification, CancellationToken cancellationToken = default);
}
