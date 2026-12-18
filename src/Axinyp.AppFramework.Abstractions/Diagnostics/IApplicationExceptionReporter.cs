namespace Axinyp.AppFramework.Abstractions.Diagnostics;

/// <summary>供宿主适配器和业务代码统一报告异常，不主动订阅进程级事件。</summary>
public interface IApplicationExceptionReporter
{
    /// <summary>同步记录并通知异常策略；仅当允许恢复且有策略明确处理时返回 true。</summary>
    bool Report(ApplicationExceptionContext context);
}
