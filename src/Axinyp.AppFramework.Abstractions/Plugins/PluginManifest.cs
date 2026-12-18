namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 插件清单（plugin.json）。入口程序集与资源文件都必须位于清单所在目录，
/// Dependencies 定义启动期加载顺序和运行期装卸约束；Runtime 声明执行形态，当前只支持进程内 .NET。
/// </summary>
public sealed record PluginManifest
{
    /// <summary>
    /// 当前唯一支持的 runtime 取值：与宿主同进程、经 collectible ALC 装载。
    /// </summary>
    public const string DotNetInProcessRuntime = "dotnet-inprocess";

    /// <summary>
    /// 插件唯一标识。
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// 插件版本字符串。
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// 相对插件目录的入口程序集文件名。
    /// </summary>
    public required string EntryAssembly { get; init; }

    /// <summary>
    /// 清单 schema 版本；缺省按 1 处理，未知版本拒绝加载。
    /// </summary>
    public int? SchemaVersion { get; init; }

    /// <summary>
    /// 插件的执行形态；缺省为 dotnet-inprocess，其他取值当前按不支持拒绝。
    /// </summary>
    public string Runtime { get; init; } = DotNetInProcessRuntime;

    /// <summary>
    /// 插件与宿主约定的贡献协议版本；必须为正整数，当前不做协议协商。
    /// </summary>
    public int? ProtocolVersion { get; init; }

    /// <summary>
    /// 是否必需插件：缺省 true。装配阶段（发现、清单装载、ConfigureServices 注册、服务容器构建）
    /// 失败时，必需插件阻断宿主构建；显式声明 false 时记录失败并跳过该插件，宿主继续启动。
    /// 模块启动阶段失败仍整体回滚，不受此字段影响。
    /// </summary>
    public bool Required { get; init; } = true;

    /// <summary>
    /// 当前插件声明的直接依赖插件 ID 列表。运行期装载要求依赖已激活，依赖方卸载前不能单独卸载依赖项。
    /// </summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>
    /// 逻辑资源 key 到插件目录内相对路径的映射；宿主只通过该清单取资源，
    /// 路径不得是绝对路径、包含 <c>..</c> 或越出插件目录，且文件必须在装载时存在。
    /// </summary>
    public IReadOnlyDictionary<string, string> Resources { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
