[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Plugin**

# WhiteBoard.Plugin

## 模块职责
冻结白板插件主实现：创建 WhiteboardSession、可选 SignalR 协同、AI/笔迹预测接入、构建 WPF InkToolbar/InkSurface/PageStrip 视图，并实现 legacy plugin 生命周期。

## 入口与关键符号
- `WhiteboardPlugin.cs`：`IWhiteboardWpfPlugin` 入口，Initialize/CreateView/Start/Stop/Dispose。
- `WhiteboardPluginViewHandle.cs`：递归断开 ViewModel、DataContext、控件事件和视觉树引用。
- `Collaboration/SignalRCollaborationAdapter.cs`：可选 Hub 连接；设置键 `whiteboard.hub.url`/`whiteboard.hub.token` 控制。

## 依赖与配置
`net10.0-windows`、WPF；依赖 Contracts、Contracts.Wpf、Core、Protocol、UI、RBush、System.IO.Hashing 和 SignalR Client。`CopyLocalLockFileAssemblies=true` 确保 ALC 插件目录得到依赖 DLL。

## 测试
`legacy/tests/WhiteBoard.Host.Demo.Tests` 和 `WhiteBoard.UI.Tests` 覆盖插件生命周期、视图句柄和 UI 回收；活跃 Client/Spike 测试覆盖消费者侧 bridge。

## 边界与导航
冻结 plugin 模型与 Axinyp startup plugin 分离。ALC 只做受信代码的依赖隔离，不是安全沙箱；卸载前必须解除 Shell 视觉树和子控件强引用。

## 相关文件清单
`WhiteboardPlugin.cs`、`WhiteboardPluginViewHandle.cs`、`Collaboration/`、`WhiteBoard.Plugin.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
