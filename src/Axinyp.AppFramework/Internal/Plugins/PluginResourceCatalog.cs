using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 启动期插件资源目录实现：只索引清单声明了资源的被接受句柄，
/// 句柄开始清理后不再返回入口。
/// </summary>
internal sealed class PluginResourceCatalog : IPluginResourceCatalog
{
    private readonly List<StartupPluginLoadHandle> _handles;
    private readonly IReadOnlyCollection<string> _pluginIds;

    public PluginResourceCatalog(IReadOnlyList<StartupPluginLoadHandle> handles)
    {
        _handles = handles.Where(handle => handle.ResourceProvider is not null).ToList();
        _pluginIds = _handles.Select(handle => handle.Descriptor.Id).ToList();
    }

    public IReadOnlyCollection<string> PluginIds => _pluginIds;

    public IResourceProvider? GetProvider(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        foreach (var handle in _handles)
        {
            if (!string.Equals(handle.Descriptor.Id, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
            return handle.ResourcesAccessible ? handle.ResourceProvider : null;
        }

        return null;
    }
}
