[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.UI**

# WhiteBoard.UI

## 模块职责
冻结白板 WPF UI：InkSurface 输入/手势与多层 DrawingVisual、InkRenderer 对象绘制、选择/工具栏/分页控件、白板 ViewModel 和 AI 设置/对话视图。

## 入口与关键符号
- `Controls/InkSurface.cs`：触摸绘图、双指平移缩放、鼠标兜底、湿墨迹/预测/选择/延迟分层。
- `Rendering/InkRenderer.cs`：Stroke、Shape、Path、Text、Image 等对象的 DrawingContext 渲染及图片解码。
- `ViewModels/WhiteboardViewModel.cs`：连接 Session、命令、页面和 UI 快照。
- `Controls/SelectionController.cs`、`InkToolbar.cs`、`PageStrip.cs`：选择与工具交互。

## 依赖与配置
`net10.0-windows`、WPF；依赖 Contracts、Contracts.Wpf、Core、AI。坐标变换和空间索引必须遵循 Core 的行向量与 `SpatialIndex.Update` 规则。

## 测试
`legacy/tests/WhiteBoard.UI.Tests` 覆盖渲染、InkSurface/Toolbar/PageStrip 生命周期、插件视图句柄和 ViewModel 图片插入/生命周期；使用 STA 测试。

## 边界与导航
冻结 UI，不再承载新功能。UI 线程不得直接修改 Session 领域对象，必须通过异步 Session API；Unload 前必须断开事件、命令、DataContext 和预测器引用。

## 相关文件清单
`Controls/`、`Rendering/`、`ViewModels/`、`Views/`、`WhiteBoard.UI.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
