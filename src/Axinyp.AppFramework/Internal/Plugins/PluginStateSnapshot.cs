namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 单插件的只读诊断快照；只含状态机事实，不暴露 ALC、模块实例或异常对象。
/// </summary>
internal sealed record PluginStateSnapshot(
    string PluginId,
    string Version,
    PluginLifecyclePhase Phase,
    bool Accepted,
    PluginStartupResult StartupResult,
    string? HostStartFailure,
    PluginStopOutcome StopOutcome,
    PluginCleanupOutcome CleanupOutcome);
