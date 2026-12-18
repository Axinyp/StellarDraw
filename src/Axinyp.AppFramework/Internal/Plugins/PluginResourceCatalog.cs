using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件资源目录实现：只索引清单声明了资源的句柄，
/// 句柄开始清理后不再返回入口；运行期装载/卸载会同步增加或移除句柄。
/// </summary>
internal sealed class PluginResourceCatalog : IPluginResourceCatalog
{
    private readonly object _gate = new();
    private readonly List<StartupPluginLoadHandle> _handles;
    private IReadOnlyCollection<string> _pluginIds;

    public PluginResourceCatalog(IReadOnlyList<StartupPluginLoadHandle> handles)
    {
        _handles = handles.Where(handle => handle.ResourceProvider is not null).ToList();
        _pluginIds = _handles.Select(handle => handle.Descriptor.Id).ToList();
    }

    public IReadOnlyCollection<string> PluginIds => Volatile.Read(ref _pluginIds);

    public IResourceProvider? GetProvider(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        StartupPluginLoadHandle[] snapshot;
        lock (_gate) snapshot = _handles.ToArray();

        foreach (var handle in snapshot)
        {
            if (!string.Equals(handle.Descriptor.Id, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
            return handle.ResourcesAccessible ? handle.ResourceProvider : null;
        }

        return null;
    }

    internal void AddRuntime(StartupPluginLoadHandle handle)
    {
        if (handle.ResourceProvider is null) return;
        lock (_gate)
        {
            _handles.Add(handle);
            Volatile.Write(ref _pluginIds, _handles.Select(candidate => candidate.Descriptor.Id).ToList());
        }
    }

    internal void RemoveRuntime(StartupPluginLoadHandle handle)
    {
        lock (_gate)
        {
            if (!_handles.Remove(handle)) return;
            Volatile.Write(ref _pluginIds, _handles.Select(candidate => candidate.Descriptor.Id).ToList());
        }
    }
}
