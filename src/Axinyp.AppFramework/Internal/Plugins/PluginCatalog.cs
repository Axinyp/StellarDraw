using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件发现目录：只保存不可泄漏 ALC 引用的描述与失败诊断。
/// 运行期装载成功时追加描述，卸载时移除，读取方拿到的是不可变快照。
/// </summary>
internal sealed class PluginCatalog : IPluginCatalog
{
    private readonly object _gate = new();
    private IReadOnlyList<PluginDescriptor> _plugins;
    private IReadOnlyList<PluginLoadFailure> _failures;

    public PluginCatalog(
        IReadOnlyList<PluginDescriptor> plugins,
        IReadOnlyList<PluginLoadFailure> failures)
    {
        _plugins = plugins;
        _failures = failures;
    }

    public IReadOnlyList<PluginDescriptor> Plugins => Volatile.Read(ref _plugins);

    public IReadOnlyList<PluginLoadFailure> Failures => Volatile.Read(ref _failures);

    internal void AddRuntime(PluginDescriptor descriptor)
    {
        lock (_gate)
        {
            var plugins = new List<PluginDescriptor>(_plugins) { descriptor };
            Volatile.Write(ref _plugins, plugins);
        }
    }

    internal void RemoveRuntime(string pluginId)
    {
        lock (_gate)
        {
            var plugins = _plugins
                .Where(plugin => !string.Equals(plugin.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Volatile.Write(ref _plugins, plugins);
        }
    }
}
