namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>插件发现失败类别，用于 UI 或日志以结构化方式呈现诊断。</summary>
public enum PluginLoadFailureKind
{
    /// <summary>插件目录中缺少 plugin.json。</summary>
    ManifestMissing = 0,

    /// <summary>plugin.json 存在但内容无法解析或字段无效。</summary>
    ManifestInvalid = 1,

    /// <summary>多个插件声明了重复的插件 ID。</summary>
    DuplicatePluginId = 2,

    /// <summary>插件声明依赖某个不存在的插件。</summary>
    MissingDependency = 3,

    /// <summary>插件依赖关系存在环。</summary>
    DependencyCycle = 4,

    /// <summary>插件依赖项本身加载失败，导致当前插件无法继续加载。</summary>
    DependencyFailed = 5,

    /// <summary>清单声明的入口程序集文件不存在。</summary>
    EntryAssemblyMissing = 6,

    /// <summary>入口程序集加载失败。</summary>
    AssemblyLoadFailed = 7,

    /// <summary>程序集已加载，但未能发现有效模块类型。</summary>
    ModuleDiscoveryFailed = 8,

    /// <summary>模块类型已发现，但实例化失败。</summary>
    ModuleActivationFailed = 9,

    /// <summary>
    /// 清单可解析，但使用了宿主不支持的 schema 版本、runtime 或顶层扩展字段。
    /// 新成员只能追加到末尾并显式赋值，避免既有类别的数值发生偏移。
    /// </summary>
    ManifestUnsupported = 10
}
