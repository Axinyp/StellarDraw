[根目录](../../../CLAUDE.md) > [src](../../) > **Axinyp.AppFramework**

# Axinyp.AppFramework

## 模块职责
Generic Host 的非 WPF 默认实现：Build 前模块收集与拓扑排序、模块生命周期、启动期插件发现与 collectible ALC、JSON 设置存储、ResourceManager 本地化及服务生命周期校验。

## 入口与关键符号
- `Extensions/HostApplicationBuilderExtensions.cs`：`AddModularHosting`、`AddModule`、`BuildModularHost`，是模块世界进入运行时世界的唯一入口。
- `Internal/ModuleRegistry.cs`、`ModuleGraphSorter.cs`：收集、重复校验、缺失依赖检查和稳定排序。
- `Internal/FrameworkHostedLifecycleService.cs`：Initialize → startup tasks → Start，停止/失败时反向清理，并发布框架 EventId 1000–1032。
- `Internal/Plugins/StartupPluginDiscoverer.cs`：读取 `plugin.json`（含 `schemaVersion`/`runtime`/`protocolVersion` 与未知顶层字段策略）、校验依赖与资源清单、加载模块并生成安全失败结果。
- `Internal/Plugins/StartupPluginLoadContext.cs`、`StartupPluginRuntime.cs`：隔离加载和 Host 释放时卸载；仅是依赖隔离，不是安全沙箱。
- `Settings/JsonSettingsStore.cs`：带键名敏感段拒绝、临时文件原子替换、损坏文件隔离和 I/O 降级的偏好存储。

## 对外接口
主要通过 `Axinyp.AppFramework.Abstractions` 暴露 `IModule`、`IApplicationLifetime`、`IPluginCatalog`、`IPluginResourceCatalog`（插件资源 key 入口）、`ISettingsStore` 和扩展方法；实现层不应成为插件默认共享边界。

## 依赖与配置
目标 `net10.0`；引用 Abstractions、`Microsoft.Extensions.Hosting` 和 `CommunityToolkit.Mvvm`。全局规则启用 nullable、隐式 using、文档生成、警告视为错误和确定性构建。插件目录、共享程序集和设置路径由 `PluginDiscoveryOptions`、`SettingsStoreOptions` 等配置提供。

## 测试
`tests/Axinyp.AppFramework.Tests` 覆盖生命周期顺序、失败回滚、状态通知异常隔离、模块排序、Build guard、插件清单/依赖/ALC 发现、设置、定位服务和本地化。

## 边界与导航
- 模块必须在 `BuildModularHost()` 前注册；直接 `builder.Build()` 会触发暂存模块 fail-fast。
- 当前插件只支持构建前发现与启动期装配，不承诺 runtime hot-load/hot-unload。
- 原始异常只进入日志，不进入公共 failure/catalog；插件代码受信任，ALC 不是 sandbox。
- 相关契约见 [Abstractions](../Axinyp.AppFramework.Abstractions/CLAUDE.md)，WPF 适配见 [Hosting.Wpf](../Axinyp.AppFramework.Wpf/CLAUDE.md)。

## 相关文件清单
`Extensions/`、`Internal/`、`Internal/Plugins/`、`Localization/`、`Modules/`、`Plugins/`、`Settings/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
