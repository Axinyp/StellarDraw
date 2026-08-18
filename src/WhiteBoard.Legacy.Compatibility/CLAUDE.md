[根目录](../../CLAUDE.md) > [src](../) > **WhiteBoard.Legacy.Compatibility**

# WhiteBoard.Legacy.Compatibility

## 模块职责
应用侧本地 legacy WPF plugin compatibility 层，统一 Client 与 Spike 对冻结 `IWhiteboardWpfPlugin` 的加载、视觉树承载、失败清理、可回收 ALC 卸载和弱引用诊断。它不是 Axinyp 模块，也不构成安全隔离边界。

## 入口与关键符号
- `Internal/LegacyWhiteboardPluginHost.cs`：单插件生命周期门闩，以及 `InitializeAsync → CreateView → StartAsync → attach` 和容错卸载顺序。
- `Internal/LegacyWhiteboardPluginLoadContext.cs`：collectible ALC；只共享 WPF、Contracts、Contracts.Wpf、System.Text.Json 和 System.Runtime。
- `AssemblyInfo.cs`：仅向 Client、Spike 和对应测试程序集开放内部实现。

## 依赖与配置
`net10.0-windows`、WPF、不可打包。只 ProjectReference 冻结的 `WhiteBoard.Contracts` 与 `WhiteBoard.Contracts.Wpf`；禁止依赖 Axinyp、Core、UI、Protocol、AI、MCP 或 `WhiteBoard.Plugin`。

## 测试
`tests/WhiteBoard.Legacy.Compatibility.Tests` 覆盖输入边界、容器占用、非所属 Dispatcher、失败清理与重试。Spike 的 `LegacyCompatibility` 类别测试使用受信 plugin artifact 验证真实 attach/detach/unload 路径。

## 边界与导航
- 不向调用方返回 plugin、view handle、ALC、`Type`、`Assembly` 或领域 Session。
- 视觉树归 host 所有；卸载前仅在 Content 仍属于当前 view 时清空并等待 Dispatcher idle。
- Dispatcher 已开始关闭时不排队视觉树操作，但继续释放 cancel、Stop、Detach、Dispose 和 ALC。
- 详细权威边界见 [`docs/development-boundaries.md`](../../docs/development-boundaries.md)。
