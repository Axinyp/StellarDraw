namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 卸载事务结果；<see cref="PluginUnloadConclusion.Released"/> 之外的结论都会阻止立即重装。
/// </summary>
/// <param name="PluginId">插件 ID。</param>
/// <param name="Conclusion">卸载结论。</param>
/// <param name="FailureStage">失败阶段（如 stop/services-dispose/unload）。</param>
/// <param name="ExceptionType">失败异常的完整类型名。</param>
/// <param name="Message">面向调用方的稳定中文说明。</param>
public sealed record PluginUnloadResult(
    string PluginId,
    PluginUnloadConclusion Conclusion,
    string? FailureStage = null,
    string? ExceptionType = null,
    string? Message = null);
