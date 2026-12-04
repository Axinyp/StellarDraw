using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 启动期插件运行时生命周期日志。
/// 只写插件 ID、版本、状态结果、阶段与诊断代码，不写异常对象、路径或插件业务数据。
/// 日志提供程序异常不得改变生命周期结果，因此所有写入都经过隔离。
/// </summary>
internal static class PluginRuntimeLog
{
    public const string HostStartFailureCode = "plugin.runtime.host-start-failed";
    public const string ServicesDisposeFailedCode = "plugin.runtime.services-dispose-failed";

    public static void Loaded(ILogger? logger, PluginDescriptor descriptor)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginLoaded,
            "启动期插件已装载 {PluginId} {PluginVersion}（plugin.runtime.loaded）。",
            descriptor.Id,
            descriptor.Version));

    public static void Activated(ILogger? logger, PluginDescriptor descriptor)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginActivated,
            "启动期插件已激活 {PluginId}（plugin.runtime.activated）。",
            descriptor.Id));

    public static void StopRequested(ILogger? logger, PluginDescriptor descriptor)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginStopRequested,
            "启动期插件进入停止请求 {PluginId}（plugin.runtime.stop-requested）。",
            descriptor.Id));

    public static void Stopped(ILogger? logger, PluginDescriptor descriptor, PluginStopOutcome outcome)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginStopped,
            "启动期插件停止流程返回 {PluginId}（StoppedOutcome={StoppedOutcome}，plugin.runtime.stopped）。",
            descriptor.Id,
            outcome));

    public static void Disposed(ILogger? logger, PluginDescriptor descriptor, PluginCleanupOutcome outcome)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginDisposed,
            "启动期插件资源已释放 {PluginId}（CleanupOutcome={CleanupOutcome}，plugin.runtime.disposed）。",
            descriptor.Id,
            outcome));

    public static void Unloaded(ILogger? logger, PluginDescriptor descriptor)
        => Safe(logger, () => logger!.LogInformation(
            PluginRuntimeEventIds.PluginUnloaded,
            "启动期插件加载上下文已卸载 {PluginId}（plugin.runtime.unloaded）。",
            descriptor.Id));

    public static void Faulted(ILogger? logger, PluginDescriptor descriptor, string stage, string exceptionType)
        => Safe(logger, () => logger!.LogError(
            PluginRuntimeEventIds.PluginFaulted,
            "启动期插件因框架启动阶段失败而标记 Faulted {PluginId}（Stage={Stage}; ExceptionType={ExceptionType}，plugin.runtime.faulted）。",
            descriptor.Id,
            stage,
            exceptionType));

    /// <summary>
    /// 插件服务容器释放失败：不影响 Disposed 迁移与 ALC 卸载，只记录稳定诊断代码与异常类型。
    /// </summary>
    public static void ServicesDisposeFailed(ILogger? logger, PluginDescriptor descriptor, string? exceptionType)
        => Safe(logger, () => logger!.LogWarning(
            "启动期插件服务容器释放失败 {PluginId}（ExceptionType={ExceptionType}，{DiagnosticCode}）。",
            descriptor.Id,
            exceptionType,
            ServicesDisposeFailedCode));

    /// <summary>
    /// 宿主级启动失败不是生命周期迁移，不占独立 EventId，只记录稳定诊断代码。
    /// </summary>
    public static void HostStartFailed(ILogger? logger, PluginDescriptor descriptor, string exceptionType)
        => Safe(logger, () => logger!.LogWarning(
            "启动期插件所在宿主启动失败 {PluginId}（ExceptionType={ExceptionType}，{DiagnosticCode}）。",
            descriptor.Id,
            exceptionType,
            HostStartFailureCode));

    private static void Safe(ILogger? logger, Action log)
    {
        if (logger is null) return;
        try { log(); }
        catch { /* 日志提供程序异常不得改变生命周期结果 */ }
    }
}
