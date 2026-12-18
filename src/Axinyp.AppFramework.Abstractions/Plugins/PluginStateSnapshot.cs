namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 插件状态快照：只包含事实字段，不暴露模块实例、服务容器或加载上下文。
/// </summary>
/// <param name="PluginId">插件清单声明的唯一 ID。</param>
/// <param name="Version">插件清单声明的版本。</param>
/// <param name="State">当前生命周期状态。</param>
/// <param name="RuntimeLoaded">是否通过运行期 API 装载（false 表示启动期发现）。</param>
/// <param name="FailureStage">最近的失败阶段；无失败时为 null。</param>
/// <param name="ExceptionType">失败异常的完整类型名；无失败时为 null。</param>
public sealed record PluginStateSnapshot(
    string PluginId,
    string Version,
    PluginRuntimeState State,
    bool RuntimeLoaded,
    string? FailureStage = null,
    string? ExceptionType = null);
