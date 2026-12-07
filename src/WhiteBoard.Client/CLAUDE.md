[根目录](../../../CLAUDE.md) > [src](../../) > **WhiteBoard.Client**

# WhiteBoard.Client

## 模块职责
活跃的正式 WPF Client Shell，负责组装 Axinyp 宿主、主题、本地化、主窗口和正式 Product Document Mode；通过 `WhiteBoard.Client.Application.Contracts` 与 `WhiteBoard.Client.LegacyAdapters` 访问受控白板能力。当前产品能力包括工作区快照、页面/文档命令、保存 checkpoint、**画布编辑**（鼠标/触控笔笔迹提交、右键拖动擦除、选择工具下的单击/框选/Ctrl 加选、拖动移动、八向缩放与旋转、Delete/Backspace 删除选中、笔型/八色/连续笔宽样式工具栏且作用于新笔迹、从本地文件插入图片并等比居中放置、窗口内浮层输入后居中插入文本），以及**桌面交互基线**（Ctrl+Z/Y/N/O/S 快捷键、标题脏标记、未保存关闭确认层）。legacy plugin compatibility 不进入正式 Client 启动链，仅由独立 `WhiteBoard.Legacy.Compatibility` 测试和 Spike 验证。

## 入口与关键符号
- `App.xaml.cs`：`App.OnStartup` 调用 `WpfApplicationLifecycle.RunAsync`；注册产品 facade、文档存储和文件选择器，启动后仅报告正式 Product Document Mode 状态。
- `MainWindow.xaml.cs`：注册 `WhiteBoard.Client.Main` Region、导航到 `ClientHomeViewModel`、仅保留正式产品 Region 槽位及 Shell-ready 异步信号；挂接文档状态刷新标题，并在未保存关闭时显示窗口内确认层（保存并关闭/放弃更改/取消）。
- `Views/ClientHomeView.xaml`：工具栏按钮 + 快捷键 `InputBindings`；`Controls/ProductCanvasPreview` 的笔迹/擦除提交器在 code-behind 接线。
- `../WhiteBoard.Client.Application.Contracts`：P3 产品 facade 的内部稳定 DTO、内容 checkpoint 和错误码边界。
- `../WhiteBoard.Client.LegacyAdapters`：P3 私有 runtime 和 legacy public snapshot adapter；Shell 不直接引用 `WhiteBoard.Core`。
- `ViewModels/MainWindowViewModel.cs`、`ClientHomeViewModel.cs`、`Application/Operations/ProductOperationCoordinator.cs`：Shell 状态、按 `PageId` 驱动的页面选择、单一 FIFO 产品操作域、document generation 与保存 checkpoint 状态。
- `Controls/ProductCanvasPreview.cs`（含 `.Selection.cs` 分部）：只消费产品画布 DTO 的渲染控件；设置 `StrokeCommitter` 后接受鼠标/触控笔输入，在控件内绘制在途笔画，pen-up 时整笔提交；设置 `EraseCommitter` 后支持右键拖动擦除；`Tool=Select` 时按 `SelectedObjectIds` 绘制选择框与手柄，单击/框选/Ctrl 加选、拖动移动、八向缩放与旋转均本地预览、释放时调用对应 committer。
- `Application/Input/ProductInkPoint.cs`：控件与 ViewModel 之间的笔迹采样点（文档坐标、压感 0..1）。

## 依赖与配置
`net11.0-windows` WinExe，依赖 Hosting/Hosting.Wpf、Microsoft Generic Host、CommunityToolkit.Mvvm、Application.Contracts 和 LegacyAdapters。正式 Client 不引用或复制 legacy plugin、Compatibility 或 legacy Contracts。环境变量 `WHITEBOARD_CLIENT_AUTOCLOSE_SECONDS` 仅用于无人值守验证。

## 测试
`tests/WhiteBoard.Client.Tests` 覆盖正式 Shell 激活、首次导航 Shell-ready 信号、失败时安全状态、产品 facade、按 `PageId` 的最小工作区命令、P4 共享产品操作串行化、保存 checkpoint 竞态与文档命令、笔迹提交与擦除（权威快照/撤销恢复/无效输入拒绝/坐标换算）、笔迹样式（笔型/颜色/粗细落盘与非法样式拒绝）、删除选中（撤销恢复/空选择无变更）、图片插入（资产落库/等比居中/自动选中/非法输入拒绝）、文本插入（浮层输入/默认样式/居中/非法输入拒绝）、窗口标题脏标记；WPF 测试需 STA。快捷键、关闭确认层与选择/变换真实交互回归待统一补。Compatibility 的详细生命周期由独立测试项目和 Spike trusted artifact smoke 覆盖。

## 边界与导航
- Client 是 Axinyp 的正式消费者，不把白板领域能力下沉到框架。
- 正式 Client 只运行 Product Document Mode；Axinyp Region 是唯一 Shell 内容槽位，legacy `IWhiteboardWpfPlugin` 不进入 Client 启动链，也不是 Axinyp `IModule`。
- Compatibility host、plugin view 和 trusted artifact 只属于独立兼容测试/Spike 通道；正式 Client 不接收或公开 `IPluginViewHandle`，不得同时激活 plugin runtime 与 Product runtime。
- `Application.Contracts` 只能传递产品 DTO 和稳定错误码；不得传递 Session、plugin、ViewModel、WPF view、`Type`、`Assembly`、delegate 或原始异常。
- 不导出 Session、plugin、View、Type 或 Assembly；不反射 plugin 私有状态。
- 详细边界见 [`docs/development-boundaries.md`](../../../docs/development-boundaries.md)。
