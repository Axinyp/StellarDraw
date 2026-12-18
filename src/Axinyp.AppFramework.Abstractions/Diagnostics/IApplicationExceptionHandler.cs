namespace Axinyp.AppFramework.Abstractions.Diagnostics;

/// <summary>
/// 应用异常策略。以线程安全的单例注册；同步运行在异常来源线程，不应阻塞或依赖 UI 调度。
/// </summary>
public interface IApplicationExceptionHandler
{
    /// <summary>
    /// 仅对已识别且安全恢复的异常返回 true；当 <see cref="ApplicationExceptionContext.CanHandle"/>
    /// 为 false 时，返回值无效。默认报告器按注册顺序通知所有处理器。
    /// </summary>
    bool TryHandle(ApplicationExceptionContext context);
}
