namespace Axinyp.AppFramework.Abstractions.Lifecycle;

/// <summary>本轮可取消关闭请求的发起方式；并发请求沿用首个请求的来源。</summary>
public enum ApplicationCloseReason
{
    /// <summary>主窗口请求关闭。</summary>
    WindowClosing,

    /// <summary>调用方显式请求协调停机。</summary>
    ShutdownRequested,
}

/// <summary>
/// 在停机前决定是否允许关闭。以单例注册；WPF 宿主在 UI 线程按注册顺序依次调用。
/// 拒绝、取消或异常均中止本轮关闭，不进入业务收尾。不可取消的退出不执行守卫。
/// </summary>
public interface IApplicationCloseGuard
{
    /// <summary>
    /// 确认保存等操作完成后返回 true 才允许继续。退出接管时令牌取消；不要在守卫内等待宿主停机。
    /// </summary>
    ValueTask<bool> CanCloseAsync(ApplicationCloseReason reason, CancellationToken cancellationToken);
}
