# WhiteBoard.Legacy.Compatibility

应用侧本地的 WPF legacy plugin compatibility 层。它将 `WhiteBoard.Client` 与 `StellarDraw.Axinyp.Spike` 的可信 legacy `IWhiteboardWpfPlugin` 生命周期统一在一个不可打包的实现中，同时保持 Axinyp 框架、公共 NuGet 包和 frozen 白板领域实现之间的隔离。

## 概述

`LegacyWhiteboardPluginHost` 在调用方拥有的 `ContentControl` 内承载一个可信 plugin artifact，并负责 collectible `AssemblyLoadContext`、WPF 视觉树解绑、Dispatcher idle 等待及尽力释放。调用方只提供 DLL 路径、宿主能力和消息总线，不能取得 plugin、view handle、ALC、`Type`、`Assembly` 或领域 Session。

## 特性

- **窄依赖边界**：仅引用 frozen `WhiteBoard.Contracts` 与 `WhiteBoard.Contracts.Wpf`，不依赖 Axinyp、Core、UI、Protocol、AI、MCP 或 `WhiteBoard.Plugin`。
- **受控生命周期**：固定 `InitializeAsync → CreateView → StartAsync → attach` 加载顺序，并在失败和关闭时继续执行 Stop、Detach、Dispose 与 ALC 卸载。
- **WPF 所有权**：仅当内容槽仍属于当前 plugin view 时清空 `ContentControl`，随后等待 `DispatcherPriority.ApplicationIdle`。
- **可诊断卸载**：以弱引用报告 ALC 尚待 GC 回收的诊断；不会将该状态误报为已回收。

## 使用方法

该项目的 API 均为 internal，只能由被显式授予友元程序集可见性的应用调用。调用方必须在 `ContentControl` 所属的、尚未开始关闭的 WPF Dispatcher 上执行加载和卸载。

```csharp
await legacyPluginHost.LoadAsync(
    trustedPluginAssemblyPath,
    pluginContentControl,
    messageBus,
    hostCapabilities);

// 协调停机前执行；卸载异常应交给应用生命周期统一处理。
await legacyPluginHost.UnloadAsync();
```

## 目录结构

```text
WhiteBoard.Legacy.Compatibility/
├── AssemblyInfo.cs                         # friend-assembly 可见性
├── Internal/
│   ├── LegacyWhiteboardPluginHost.cs       # 单 plugin 生命周期与 WPF 承载
│   └── LegacyWhiteboardPluginLoadContext.cs # collectible ALC
└── WhiteBoard.Legacy.Compatibility.csproj
```

## 约束

- 此模块不是 Axinyp `IModule`，也不构成不可信代码的安全沙箱。
- 只加载应用明确提供的可信 plugin artifact；路径校验并不等同于签名验证或隔离。
- 不反射 plugin 私有状态，不读取或传递 legacy `_session`。
- `consumer-smoke`、Axinyp 公共 API 和可发布 NuGet 包不得引用此模块。

## 相关文档

- [设计文档](DESIGN.md)
- [模块边界](../../docs/development-boundaries.md)
- [模块工作说明](CLAUDE.md)
