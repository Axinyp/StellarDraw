[根目录](../../CLAUDE.md) > **consumer-smoke**

# consumer-smoke

## 模块职责
本地 NuGet 包消费验证项目，模拟离开源码 `ProjectReference` 的外部 WPF 消费者，验证 `Axinyp.AppFramework` 与 `Axinyp.AppFramework.Wpf` 包的恢复、编译和最小装配。

## 入口与关键符号
- `App.xaml.cs`：仅引用包，构建模块化 Host，通过 `WpfApplicationLifecycle.RunAsync` 注册主题/本地化/View 并启动窗口；不重复实现 OnExit Host 释放。
- `MainWindow.xaml(.cs)`、`MainWindowViewModel.cs`：最小消费端页面。
- `NuGet.Config`：本地包源配置。

## 依赖与配置
`consumer-smoke.csproj` 只使用 PackageReference，关闭中央包管理并依赖版本 `1.0.0` 的 Axinyp 包及 Generic Host/Mvvm。资源在 `Resources/`、`Themes/`。

## 测试
无专属 xUnit 测试；权威验证是本地 pack 后 clean restore/build。该项目用于补足源码内测试无法发现的包依赖、TFM、README 打包和公共类型身份问题。

## 边界与导航
- 不添加到框架公共 API，不通过 ProjectReference 掩盖包边界。
- 当前仓库只做本地打包/消费，不做线上发布。
- 相关策略见 [`docs/architecture.md`](../docs/architecture.md) 和 [`docs/development-boundaries.md`](../docs/development-boundaries.md)。

## 相关文件清单
`consumer-smoke.csproj`、`NuGet.Config`、`App.xaml.cs`、`MainWindow.xaml`、`MainWindowViewModel.cs`、`Resources/`、`Themes/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
