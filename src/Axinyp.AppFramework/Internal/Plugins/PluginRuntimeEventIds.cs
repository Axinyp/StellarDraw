using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件运行时生命周期事件 ID（1041–1049）。
/// 与发现事件 <see cref="PluginDiscoveryEventIds"/>（1040）分区间，不复用。
/// ID 与名称的稳定性由测试保证，调整前必须先核对全仓占用。
/// </summary>
internal static class PluginRuntimeEventIds
{
    public static readonly EventId PluginLoaded = new(1041, nameof(PluginLoaded));
    public static readonly EventId PluginActivated = new(1042, nameof(PluginActivated));
    public static readonly EventId PluginStopRequested = new(1043, nameof(PluginStopRequested));
    public static readonly EventId PluginStopped = new(1044, nameof(PluginStopped));
    public static readonly EventId PluginDisposed = new(1045, nameof(PluginDisposed));
    public static readonly EventId PluginUnloaded = new(1046, nameof(PluginUnloaded));
    public static readonly EventId PluginFaulted = new(1047, nameof(PluginFaulted));

    /// <summary>
    /// 卸载后弱引用仍存活（1048）；由运行期卸载事务的受控 GC 验证发出。
    /// </summary>
    public static readonly EventId PluginResidualReference = new(1048, nameof(PluginResidualReference));
    public static readonly EventId PluginUnloadCompleted = new(1049, nameof(PluginUnloadCompleted));
}
