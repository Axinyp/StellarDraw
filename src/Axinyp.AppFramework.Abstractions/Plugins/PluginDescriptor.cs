namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 启动期与运行期插件的公开描述（不暴露 ALC、程序集或模块实例）；
/// Runtime 与 ProtocolVersion 来自清单，供诊断与后续形态分流使用。
/// </summary>
public sealed record PluginDescriptor(
    string Id,
    string Version,
    string Directory,
    string EntryAssembly,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> ModuleTypes)
{
    // 保留原六参数主构造函数与 Deconstruct：Runtime/ProtocolVersion 只能以 init 属性追加，
    // 否则已编译消费者的构造函数与解构调用会失效。
    /// <summary>
    /// 清单声明的执行形态，当前固定为 <see cref="PluginManifest.DotNetInProcessRuntime"/>。
    /// </summary>
    public string Runtime { get; init; } = PluginManifest.DotNetInProcessRuntime;

    /// <summary>
    /// 清单声明的协议版本（可选），仅校验与透传，不代表已实现协议协商。
    /// </summary>
    public int? ProtocolVersion { get; init; }

    /// <summary>
    /// 清单是否声明为必需插件；决定装配阶段失败是否阻断宿主构建。
    /// </summary>
    public bool Required { get; init; } = true;
}
