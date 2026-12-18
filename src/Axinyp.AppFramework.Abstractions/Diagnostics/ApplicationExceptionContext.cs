namespace Axinyp.AppFramework.Abstractions.Diagnostics;

/// <summary>应用异常的来源。进程级和未观察任务异常只用于诊断。</summary>
public enum ApplicationExceptionSource
{
    /// <summary>业务代码主动报告。</summary>
    Explicit,

    /// <summary>UI 调度器未处理的异常。</summary>
    Dispatcher,

    /// <summary>应用域未处理的异常。</summary>
    AppDomain,

    /// <summary>未观察的任务异常。</summary>
    UnobservedTask,
}

/// <summary>同步报告的应用异常及其运行时来源。</summary>
/// <param name="Exception">原始异常（保留异常链）。</param>
/// <param name="Source">异常来源。</param>
/// <param name="IsTerminating">运行时是否已声明进程即将终止。</param>
public sealed record ApplicationExceptionContext(
    Exception Exception,
    ApplicationExceptionSource Source = ApplicationExceptionSource.Explicit,
    bool IsTerminating = false)
{
    /// <summary>只有未终止且不含严重运行时错误的调度器异常才允许显式恢复。</summary>
    public bool CanHandle => Source == ApplicationExceptionSource.Dispatcher && !IsTerminating
        && !ContainsFatalError(Exception);

    private static bool ContainsFatalError(Exception error)
    {
        while (true)
        {
            if (error is OutOfMemoryException or StackOverflowException or AccessViolationException)
                return true;
            if (error is AggregateException aggregate)
                return aggregate.InnerExceptions.Any(ContainsFatalError);
            if (error.InnerException is not { } inner)
                return false;
            error = inner;
        }
    }
}
