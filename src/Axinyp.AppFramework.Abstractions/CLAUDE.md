[根目录](../../../CLAUDE.md) > [src](../../) > **Axinyp.AppFramework.Abstractions**

# Axinyp.AppFramework.Abstractions

## 模块职责
稳定公共契约层，统一模块、生命周期、启动任务、插件发现、设置、本地化以及 WPF Window/Region/Navigation/Dialog/Theme/UI Contribution 的类型身份。该层不包含默认实现、JSON 存储、ALC 管理或视觉树操作。

## 入口与关键符号
- 项目：`Axinyp.AppFramework.Abstractions.csproj`，多目标 `net10.0` 与 `net10.0-windows`。
- 模块契约：`IModule`、`IAsyncModuleLifecycle`、`IModuleCatalog`、`ModuleDescriptor`、`ModuleContext`。
- 生命周期与启动：`IApplicationLifetime`、`ApplicationState`、`IApplicationLifetimeAware`、`IStartupTask`。
- 插件：`IPluginCatalog`、`PluginManifest`、`PluginDescriptor`、`PluginLoadFailure`、`PluginLoadFailureKind`、`IResourceProvider`、`IPluginResourceCatalog`。
- WPF 契约：`IWindowManager`、`IRegionManager`、`INavigationService`、`IDialogService`、`IUiDispatcher`、`IViewLocator`、`IThemeService`。

## 依赖与配置
仅依赖 `Microsoft.Extensions.Configuration.Abstractions`、`Microsoft.Extensions.DependencyInjection.Abstractions` 和 `Microsoft.Extensions.Logging.Abstractions`。`net10.0` 目标移除 WPF 文件；WPF 契约只在 Windows 目标可用。

## 测试
无本模块专属测试项目；契约由 `tests/Axinyp.AppFramework.Tests`、`tests/Axinyp.AppFramework.Wpf.Tests`、Spike 和框架实现测试间接验证。

## 边界与导航
- 所有稳定公共类型必须优先放在此层，避免实现包重复定义。
- 不把 `Axinyp.AppFramework`、`Axinyp.AppFramework.Wpf` 或业务类型作为默认共享程序集。
- 与实现层关系见 [Hosting](../Axinyp.AppFramework/CLAUDE.md) 和 [Hosting.Wpf](../Axinyp.AppFramework.Wpf/CLAUDE.md)。

## 相关文件清单
`Lifecycle/`、`Localization/`、`Modules/`、`Plugins/`、`Settings/`、`Startup/`、`Wpf/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
