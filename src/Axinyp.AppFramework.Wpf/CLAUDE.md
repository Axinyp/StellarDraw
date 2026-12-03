[根目录](../../../CLAUDE.md) > [src](../../) > **Axinyp.AppFramework.Wpf**

# Axinyp.AppFramework.Wpf

## 模块职责
WPF 表示层适配：显式 ViewModel → View 映射、窗口及 scope 管理、Region/Navigation、ViewModel-first Dialog、主题、动态本地化、UI Contribution catalog，以及 WPF 应用启停协调。

## 入口与关键符号
- `Extensions/ServiceCollectionExtensions.cs`：`AddWpfPresentation`、`AddView` 等服务注册入口。
- `Internal/ViewLocator.cs`、`ViewCompositionFactory.cs`：显式映射、View/VM/scope 组合创建。
- `Internal/WindowManager.cs`：`ShowAsync`/`ShowDialogAsync`、Owner 校验、窗口关闭释放 scope。
- `Internal/NavigationService.cs`、`RegionManager.cs`、`RegionHost.cs`：串行区域导航、轻量 journal、离开确认和旧内容清理。
- `Internal/DialogService.cs`：`IDialogAware` 参数、请求关闭和关闭拦截协议。
- `Internal/WpfUiDispatcher.cs`：UI 调度边界；关闭后拒绝新工作。
- `Themes/ResourceDictionaryThemeService.cs`、`Localization/LocExtension.cs`：受信任 pack URI 主题和动态 XAML 本地化。
- `WpfApplicationLifecycle.cs`、`Internal/CoordinatedShutdown.cs`：启动失败清理、先业务收尾再停 Host 的协调停机。

## 对外接口
实现 `Axinyp.AppFramework.Abstractions.Wpf` 中的 `IWindowManager`、`IRegionManager`、`INavigationService`、`IDialogService`、`IUiDispatcher`、`IThemeService`、`IWpfUiContributionCatalog`。

## 依赖与配置
目标 `net10.0-windows`，启用 WPF；ProjectReference 指向 Abstractions 与 Hosting。主题使用应用内受信任 `pack://application:,,,/` 资源，设置存储不能保存 token/password/secret 等凭据。

## 测试
`tests/Axinyp.AppFramework.Wpf.Tests` 覆盖 Window、Navigation、Region、Dialog、Theme、Localization、Dispatcher、WPF 生命周期、UI Contribution 和关闭期 scope 释放；测试使用 STA Dispatcher 与测试主题资源。

## 边界与导航
- 不包含业务 Shell、权限策略、菜单视觉规范或运行时插件管理界面。
- 不使用命名约定扫描；View 映射必须显式注册。
- 导航后退只保存轻量记录，不缓存视觉树；Dispatcher 关闭期不访问 WPF 属性但仍释放 scope。
- 插件 UI catalog 只保存宿主可理解的不可变元数据，不持有 Provider、插件 Type、View 或事件强引用。
- 详细设计见 `README.md`、`DESIGN.md` 和 [`docs/plugin-system-design.md`](../../../docs/plugin-system-design.md)。

## 相关文件清单
`Extensions/`、`Internal/`、`Internal/Plugins/`、`Localization/`、`Themes/`、`WpfApplicationLifecycle.cs`、`Region.cs`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
