using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Abstractions.Diagnostics;

/// <summary>读取当前宿主的诊断事实，不执行启动任务或插件操作。</summary>
public interface IFrameworkDiagnostics
{
    /// <summary>采集独立只读快照。各目录分别取样，不保证跨目录事务一致性。</summary>
    FrameworkDiagnosticsSnapshot Capture();
}

/// <summary>宿主诊断快照，不保留模块实例、Type、服务容器、加载上下文或异常对象。</summary>
/// <param name="CapturedAtUtc">采集开始时间（UTC）。</param>
/// <param name="State">应用生命周期状态。</param>
/// <param name="Startup">框架启动阶段，不代表其他托管服务的启动结果。</param>
/// <param name="Modules">按模块目录顺序排列的模块。</param>
/// <param name="Plugins">已装载的启动期和运行期插件句柄状态，含装配失败的句柄。</param>
/// <param name="DiscoveryFailures">独立于句柄的插件发现失败，不含目录和原始错误消息。</param>
public sealed record FrameworkDiagnosticsSnapshot(
    DateTimeOffset CapturedAtUtc,
    ApplicationState State,
    FrameworkStartupSnapshot Startup,
    IReadOnlyList<ModuleDiagnosticsSnapshot> Modules,
    IReadOnlyList<PluginStateSnapshot> Plugins,
    IReadOnlyList<PluginDiscoveryFailureSnapshot> DiscoveryFailures);

/// <summary>框架启动进度。失败时保留失败阶段，回滚完成后发布异常类型。</summary>
/// <param name="Stage">Pending、Initialize、StartupTask、Start 或 Completed。</param>
/// <param name="CompletedTaskCount">已成功完成的启动任务数，不含运行期动态装载的任务。</param>
/// <param name="ExceptionType">启动失败异常的类型名；未失败时为 null。</param>
public sealed record FrameworkStartupSnapshot(string Stage, int CompletedTaskCount, string? ExceptionType);

/// <summary>模块标识、类型名和依赖类型名，不持有反射对象。</summary>
public sealed record ModuleDiagnosticsSnapshot(string Id, string ModuleType, IReadOnlyList<string> Dependencies);

/// <summary>插件发现失败的结构化摘要；无法确定标识时保持 null，不以文件路径代替。</summary>
public sealed record PluginDiscoveryFailureSnapshot(
    string? PluginId, PluginLoadFailureKind Kind, bool Required, string? DiagnosticCode, int? EventId, string? ExceptionType);
