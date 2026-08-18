[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Host.Demo**

# WhiteBoard.Host.Demo

## 模块职责
冻结白板演示宿主，提供 WPF Demo 窗口、legacy PluginManager、宿主能力、消息总线、保存/协作 mock，并把插件输出复制到 `plugins/whiteboard/`。

## 入口与关键符号
`App.xaml.cs` 是 WPF 入口；`MainWindow.xaml(.cs)` 承载视图；`PluginManager.cs` 管理 legacy 插件 ALC 和生命周期；`WhiteboardPluginContext.cs`、`MockHostCapabilities.cs`、`InMemoryMessageBus.cs` 提供宿主适配。

## 依赖与配置
`net10.0-windows` WinExe；依赖 Contracts、Contracts.Wpf、Protocol、UI、Mcp.Core，并以非编译 ProjectReference 确保 Plugin 先构建。插件输出复制规则在 csproj 的 `CopyPluginToPluginsDir`。

## 测试
`legacy/tests/WhiteBoard.Host.Demo.Tests` 覆盖运行时插件生命周期；WPF 相关测试使用 STA。

## 边界与导航
冻结演示参考，不是活跃 Client 的实现模板。新业务回接应位于 `src/WhiteBoard.Client` 或 `consumers/`，不要回写旧 Demo。

## 相关文件清单
`App.xaml.cs`、`MainWindow.xaml.cs`、`PluginManager.cs`、`WhiteboardPluginContext.cs`、`Mock*`、`LocalSaveService.cs`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
