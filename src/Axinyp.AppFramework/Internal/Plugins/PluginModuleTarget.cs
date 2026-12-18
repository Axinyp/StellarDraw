namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件模块的装配目标：ConfigureServices 写入插件专属容器，失败策略由句柄的 Required 决定。
/// </summary>
internal sealed class PluginModuleTarget(StartupPluginLoadHandle handle, IPluginModuleContainer container)
{
    public StartupPluginLoadHandle Handle { get; } = handle;

    public IPluginModuleContainer Container { get; } = container;
}
