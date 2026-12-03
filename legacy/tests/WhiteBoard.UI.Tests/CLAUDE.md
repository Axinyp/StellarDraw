[根目录](../../../CLAUDE.md) > [legacy](../../) > [tests](../) > **WhiteBoard.UI.Tests**

# WhiteBoard.UI.Tests

## 模块职责
冻结 WPF UI 回归测试，覆盖 InkRenderer、InkSurface/Toolbar/PageStrip 生命周期、插件视图句柄和 WhiteboardViewModel 生命周期/图片插入。

## 入口与关键符号
`ImageRendererTests.cs`、`InkSurfaceLifecycleTests.cs`、`InkToolbarLifecycleTests.cs`、`PageStripLifecycleTests.cs`、`WhiteboardPluginViewHandleTests.cs`、`WhiteboardViewModelImageInsertTests.cs`、`WhiteboardViewModelLifecycleTests.cs`；`Sta.cs` 管理 STA。

## 依赖与配置
`net10.0-windows`、WPF、不可打包；ProjectReference 到 WhiteBoard.UI，使用 xUnit/Test SDK。

## 测试策略与边界
UI 对象在 STA 上创建并清理；重点保护视觉树解绑、事件注销、渲染结果和 Session 生命周期。legacy 冻结规则优先，活跃 WPF 基础设施测试见 `tests/Axinyp.AppFramework.Wpf.Tests`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结测试文档。
