namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 启动期插件资源目录：按插件 Id 返回该插件的资源访问入口，
/// 供宿主服务在渲染插件贡献时按「贡献所属插件」取值，而不是直接拼接插件目录。
/// 只包含清单中至少声明了一个资源且被接受的插件。
/// </summary>
/// <remarks>
/// <see cref="PluginIds"/> 是构建时的清单快照；插件开始清理后 Id 仍保留但
/// <see cref="GetProvider"/> 返回 null。
/// </remarks>
public interface IPluginResourceCatalog
{
    /// <summary>
    /// 清单中声明了至少一个资源的插件 Id 集合；插件卸载后 Id 仍保留。
    /// </summary>
    IReadOnlyCollection<string> PluginIds { get; }

    /// <summary>
    /// 按插件 Id 取资源入口；空白或未知 Id、插件未声明资源、插件已开始清理时返回 null。
    /// 插件 Id 比较不区分大小写。
    /// </summary>
    IResourceProvider? GetProvider(string pluginId);
}
