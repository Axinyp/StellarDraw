[根目录](../../../CLAUDE.md) > [src](../../) > **WhiteBoard.Client**

# WhiteBoard.Client

## 模块职责
活跃的正式 WPF Client Shell，负责组装 Axinyp 宿主、主题、本地化、主窗口和 Client Home；通过应用侧本地 `WhiteBoard.Legacy.Compatibility` 承载冻结 legacy `WhiteBoard.Plugin` 的视图加载、显示、卸载和停机协调。

## 入口与关键符号
- `App.xaml.cs`：`App.OnStartup` 调用 `WpfApplicationLifecycle.RunAsync`；注册产品 facade，同时在首次 Region 导航完成后加载 plugin，并在停机前卸载它。
- `MainWindow.xaml.cs`：注册 `WhiteBoard.Client.Main` Region、导航到 `ClientHomeViewModel`、暴露内部 legacy 内容槽及 Shell-ready 异步信号。
- `../WhiteBoard.Client.Application.Contracts`：P2 产品 facade 的内部稳定 DTO、结果和错误码边界。
- `../WhiteBoard.Client.LegacyAdapters`：P2 私有 runtime 和 legacy public snapshot adapter；Shell 不直接引用 `WhiteBoard.Core`。
- `Internal/PluginHosting/InMemoryMessageBus.cs`、`ClientHostCapabilities.cs`：Client 私有消息总线和临时宿主能力实现。
- `ViewModels/MainWindowViewModel.cs`、`ClientHomeViewModel.cs`：Shell 状态与只读产品工作区页面列表、当前页、revision、Undo/Redo 状态。

## 依赖与配置
`net10.0-windows` WinExe，依赖 Hosting/Hosting.Wpf、Microsoft Generic Host、CommunityToolkit.Mvvm、Compatibility、Application.Contracts、LegacyAdapters 和 legacy Contracts。构建后将 legacy Plugin 输出复制到 `plugins/whiteboard/`。环境变量 `WHITEBOARD_CLIENT_AUTOCLOSE_SECONDS` 仅用于无人值守验证。

## 测试
`tests/WhiteBoard.Client.Tests` 覆盖主窗口激活、首次导航 Shell-ready 信号和失败时 plugin slot 保持为空；WPF 测试需 STA。Compatibility 的详细生命周期由独立测试项目和 Spike trusted artifact smoke 覆盖。

## 边界与导航
- Client 是 Axinyp 的正式消费者，不把白板领域能力下沉到框架。
- Axinyp Region 槽位与 legacy 插件 Content 槽位分离；legacy `IWhiteboardWpfPlugin` 不是 Axinyp `IModule`。
- Client 只把 `ContentControl` 交给 Compatibility host，不接收或公开 `IPluginViewHandle`。
- `Application.Contracts` 只能传递产品 DTO 和稳定错误码；不得传递 Session、plugin、ViewModel、WPF view、`Type`、`Assembly`、delegate 或原始异常。
- 不导出 Session、plugin、View、Type 或 Assembly；不反射 plugin 私有状态。
- 详细边界见 [`docs/development-boundaries.md`](../../../docs/development-boundaries.md)。
