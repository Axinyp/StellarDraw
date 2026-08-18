[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Contracts.Wpf**

# WhiteBoard.Contracts.Wpf

## 模块职责
冻结 legacy WPF 插件契约层，定义宿主与插件之间的 `IWhiteboardWpfPlugin`、`IPluginViewHandle` 等 UI 生命周期边界。

## 入口与关键符号
`IWhiteboardWpfPlugin.cs`：初始化、创建视图、启动、停止和释放协议；视图句柄负责根 `FrameworkElement` 的挂载/Detach/Dispose。

## 依赖与配置
`net10.0-windows`、启用 WPF；ProjectReference 到 `WhiteBoard.Contracts`。

## 测试
由 `legacy/tests/WhiteBoard.Host.Demo.Tests`、`WhiteBoard.UI.Tests` 和活跃 Client/Spike 的 bridge 测试间接验证。

## 边界与导航
这是冻结 legacy 模型，不是 Axinyp `IModule` 或 startup plugin contract。任何新消费者只能在私有 bridge 中使用，不能导出为 Axinyp 公共 API。

## 相关文件清单
`IWhiteboardWpfPlugin.cs`、`WhiteBoard.Contracts.Wpf.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
