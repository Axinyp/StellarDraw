namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 一个插件目录的加载失败诊断。可选插件或被跳过的副本失败后不影响其他插件继续发现。
/// </summary>
public sealed record PluginLoadFailure(string Directory, string? Id, PluginLoadFailureKind Kind, string Message)
{
    /// <summary>可安全持久化与展示的稳定诊断上下文，不包含原始异常。</summary>
    public PluginLoadFailureMetadata? Metadata { get; init; }

    /// <summary>
    /// 失败插件是否声明为必需（缺省 true）；必需插件的发现或清单失败会阻断宿主构建。
    /// 清单无法读取时无法声明可选，按必需处理。
    /// </summary>
    public bool Required { get; init; } = true;
}
