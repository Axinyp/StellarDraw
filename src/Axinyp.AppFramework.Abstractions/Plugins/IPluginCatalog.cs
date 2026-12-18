namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>启动期插件及成功激活的运行期插件的只读目录。</summary>
public interface IPluginCatalog
{
    /// <summary>
    /// 启动期接受的插件与运行期已激活的插件集合；运行期装卸后获取新快照。
    /// </summary>
    IReadOnlyList<PluginDescriptor> Plugins { get; }

    /// <summary>
    /// 发现或加载失败的插件诊断集合。
    /// </summary>
    IReadOnlyList<PluginLoadFailure> Failures { get; }
}
