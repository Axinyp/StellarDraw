namespace Axinyp.AppFramework.Plugins;

/// <summary>插件发现选项。插件代码被视作受信任代码；AssemblyLoadContext 只做依赖隔离，不提供安全沙箱。</summary>
public sealed class PluginDiscoveryOptions
{
    /// <summary>
    /// 包含各插件直接子目录的根目录。注册时固定为绝对路径；每个子目录应包含 plugin.json。
    /// 根目录、插件目录、清单、入口程序集及声明资源的路径不得经过符号链接或目录联接（从根目录本身开始检查）。
    /// </summary>
    public IList<string> PluginDirectories { get; } = [];

    /// <summary>需要与宿主 Default ALC 共享的额外契约程序集。</summary>
    public IList<System.Reflection.Assembly> AdditionalSharedAssemblies { get; } = [];
}
