using Axinyp.AppFramework.Abstractions.Diagnostics;

namespace Axinyp.AppFramework.Internal;

/// <summary>隔离异常处理器与日志提供程序的二次失败，不能用诊断错误覆盖原始异常。</summary>
internal sealed class ApplicationExceptionReporter(
    IEnumerable<IApplicationExceptionHandler> handlers,
    ILogger<ApplicationExceptionReporter>? logger = null) : IApplicationExceptionReporter
{
    private static readonly EventId ApplicationExceptionReported = new(1070, nameof(ApplicationExceptionReported));
    private static readonly EventId ApplicationExceptionHandlerFailed = new(1071, nameof(ApplicationExceptionHandlerFailed));
    private readonly IApplicationExceptionHandler[] _handlers = handlers.ToArray();
    [ThreadStatic] private static bool _reporting;

    public bool Report(ApplicationExceptionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Exception);
        if (_reporting) return false;

        _reporting = true;
        try
        {
            try
            {
                logger?.Log(context.IsTerminating ? LogLevel.Critical : LogLevel.Error,
                    ApplicationExceptionReported, context.Exception,
                    "应用异常，来源 {Source}，进程终止 {IsTerminating}。", context.Source, context.IsTerminating);
            }
            catch (Exception) { /* 日志不可用时仍通知处理器。 */ }

            var handled = false;
            foreach (var handler in _handlers)
            {
                try
                {
                    handled |= handler.TryHandle(context);
                }
                catch (Exception error)
                {
                    try
                    {
                        logger?.LogError(ApplicationExceptionHandlerFailed, error,
                            "异常处理器 {Handler} 执行失败。", handler.GetType().FullName);
                    }
                    catch (Exception) { /* 继续通知其余处理器。 */ }
                }
            }
            return handled && context.CanHandle;
        }
        finally
        {
            _reporting = false;
        }
    }
}
