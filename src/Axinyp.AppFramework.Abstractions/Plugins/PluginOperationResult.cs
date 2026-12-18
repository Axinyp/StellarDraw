namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 运行期装载或重装的结果；失败时携带阶段与异常类型供诊断。
/// </summary>
/// <param name="PluginId">插件 ID；发现失败时可能为 null。</param>
/// <param name="Succeeded">是否完成装载并激活。</param>
/// <param name="State">操作结束后的生命周期状态；未装载成功时为 null。</param>
/// <param name="FailureStage">失败阶段（如 path/manifest/duplicate-id/initialize/start）。</param>
/// <param name="ExceptionType">失败异常的完整类型名。</param>
/// <param name="Message">面向调用方的稳定中文说明。</param>
public sealed record PluginOperationResult(
    string? PluginId,
    bool Succeeded,
    PluginRuntimeState? State,
    string? FailureStage = null,
    string? ExceptionType = null,
    string? Message = null);
