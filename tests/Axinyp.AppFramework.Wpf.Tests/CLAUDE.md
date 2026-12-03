[根目录](../../CLAUDE.md) > [tests](../) > **Axinyp.AppFramework.Wpf.Tests**

# Axinyp.AppFramework.Wpf.Tests

## 模块职责
验证 WPF 适配层的窗口、区域导航、Dialog、主题、本地化、Dispatcher、UI Contribution 和应用停机语义。

## 入口与关键符号
`WindowManagerTests`、`NavigationServiceTests`、`RegionManagerTests`、`DialogServiceTests`、`ThemeServiceTests`、`WpfLocalizationTests`、`WpfUiContributionCatalogTests` 对应各默认实现；`WpfUiDispatcherTests` 和 `WpfApplicationLifecycleTests` 专门覆盖关闭竞态、异步协调停机和资源释放。

## 依赖与配置
`net10.0-windows`、启用 WPF、不可打包；ProjectReference 到 Hosting.Wpf；使用 xUnit、Test SDK，并链接共享 `tests/TestSupport/RecordingLoggerProvider.cs`。测试资源在 `Themes/`。

## 测试策略
所有涉及 DependencyObject/Window/Dispatcher 的测试通过 STA 测试宿主运行；断言包含失败分类、日志 EventId、窗口可见性、Region scope 和容器释放。优先覆盖“检查后执行前关闭”的边界。

## 边界与导航
不承担 legacy UI 行为验证；冻结基线见 `legacy/tests/WhiteBoard.UI.Tests`。新增 WPF API 必须同时补线程、生命周期和异常路径测试。

## 相关文件清单
`WpfApplicationLifecycleTests.cs`、`WpfUiDispatcherTests.cs`、`NavigationServiceTests.cs`、`WindowManagerTests.cs`、`DialogServiceTests.cs`、`ThemeServiceTests.cs`、`WpfLocalizationTests.cs`、`TestSupport/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块测试文档。
