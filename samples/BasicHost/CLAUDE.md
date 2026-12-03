[根目录](../../CLAUDE.md) > [samples](../) > **BasicHost**

# BasicHost

## 模块职责
Axinyp WPF 宿主的最小可运行样例，演示 Generic Host、DI、JSON 设置、本地化、主题和显式 View 注册，不承载白板业务。

## 入口与关键符号
- `App.xaml.cs`：构建并启动模块化 Host，通过 `WpfApplicationLifecycle.RunAsync` 调用 `IWindowManager.ShowAsync`；框架统一处理窗口关闭、Host 停止和释放。
- `MainWindow.xaml(.cs)`、`ViewModels/MainWindowViewModel.cs`：最小 Shell 与绑定示例。

## 依赖与配置
`net10.0-windows` WinExe，ProjectReference 到 Hosting 和 Hosting.Wpf，使用 `Microsoft.Extensions.Hosting`、`CommunityToolkit.Mvvm`。主题资源位于 `Themes/`，中英文资源位于 `Resources/`。

## 测试
无专属测试项目；由框架测试和解决方案构建验证。若修改样例启动链路，应同步检查 `consumer-smoke`。

## 边界与导航
只用于展示接入范式，不应被当作完整应用 Shell 或业务实现。推荐与 [Hosting](../../src/Axinyp.AppFramework/CLAUDE.md)、[Hosting.Wpf](../../src/Axinyp.AppFramework.Wpf/CLAUDE.md) 对照阅读。

## 相关文件清单
`App.xaml.cs`、`MainWindow.xaml`、`MainWindow.xaml.cs`、`ViewModels/`、`Resources/`、`Themes/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
