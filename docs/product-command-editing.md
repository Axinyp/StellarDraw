# 产品命令式笔迹编辑（P6 最小切片）

## 目的

在正式产品运行时（`WhiteBoard.Client` + `WhiteBoard.Client.LegacyAdapters`）上验证第一项真实编辑能力：**手写笔迹输入**。所有写入必须经过产品 facade 命令，不得让 UI 直接接触 legacy Session、PageModel 或 plugin View。

本文档是 P6 的需求与边界收敛稿。批准后才进入实现。

## 现状基线

| 能力 | 位置 | 状态 |
|---|---|---|
| 产品 facade（快照/保存/新建/选页/撤销/重做） | `src/WhiteBoard.Client.Application.Contracts/IWhiteboardApplicationFacade.cs` | 只读 + 工作区命令 |
| legacy runtime 串行门闩 | `src/WhiteBoard.Client.LegacyAdapters/LegacyBoardRuntime.cs` | 已有，`_lifecycleGate` 串行全部调用 |
| 产品操作协调器（FIFO + generation + sequence） | `src/WhiteBoard.Client/Application/Operations/ProductOperationCoordinator.cs` | 已有 |
| 只读画布预览 | `src/WhiteBoard.Client/Controls/ProductCanvasPreview.cs` | 纯 `DrawingContext` 渲染，无输入 |
| legacy 写入原语 | `legacy/src/WhiteBoard.Core/Domain/WhiteboardSession.cs` | `AddStrokeAsync`、`EraseAtAsync`，均进入可撤销历史 |
| 脏标记与内容标识 | `DocumentViewModel.ObserveContentMutation` + `ContentStamp` | 已有，靠 `ContentChanged` 驱动 |

P6 命令沿用现有管道：`ViewModel → IProductOperationCoordinator → IWhiteboardApplicationFacade → LegacyBoardRuntime → WhiteboardSession`，返回权威 `WorkspaceSnapshotDto` + `ContentStamp`。

## 本期交付（最小切片）

1. **facade 新命令**（`IWhiteboardApplicationFacade`）：
   - `CommitStrokeAsync(ProductStrokeInputDto stroke, CancellationToken)`：提交一条完整笔迹，返回 `ApplicationResult<WorkspaceOperationResultDto>`，`ContentChanged = true`。
2. **runtime 新方法**（`LegacyBoardRuntime`）：
   - `CommitStrokeAsync`：在 `_lifecycleGate` 内把产品输入映射为 `StrokeObject(points, style)`，调用 `session.AddStrokeAsync`，再走 `CaptureOperationResultAsync`。
3. **adapter 输入映射与校验**（`LegacyWhiteboardApplicationFacade`）：
   - 产品点 `(X, Y, Pressure)` → `PressurePoint(X, Y, Pressure, TimestampMs)`，时间戳由 adapter 单调生成；
   - 点数 2..`ProductDocumentLimits.MaxCanvasStrokePointCount`，坐标/压感必须有限，越界返回 `DocumentInvalid`；
   - 笔型固定 `PenType.Pen`，颜色、粗细由固定样式表给出（见决策点 D2）。
4. **输入采集与在途预览**（`ProductCanvasPreview`）：
   - 新增鼠标 + 触控笔（WPF Stylus）输入：`MouseLeftButtonDown/Move/Up` 与 `StylusDown/Move/Up` 二选一按设备进入；
   - 控件像素坐标经当前 render 变换（scale + offset）反算为文档坐标；
   - 采样抽稀：相邻点距离 < 0.5 文档像素丢弃；鼠标压感固定 0.5，触控笔取 0..1 归一化值；
   - 在途笔画只存在于控件内（本地 `DrawingContext` 预览层），**pen-up 时一次性提交**，不逐点跨层调用；
   - 提交期间存在在途命令时忽略新的 pen-down（最简线性策略，不做输入队列）。
5. **ViewModel 命令**（`ClientHomeViewModel`）：
   - 新增 `CommitStrokeAsync`，经协调器执行，应用返回快照，`ContentChanged` 为真时调用 `Document.ObserveContentMutation(stamp)`；
   - 失败只更新 `WorkspaceMessage`，不弹窗、不吞异常。
6. **视图接线**（`ClientHomeView.xaml(.cs)`）：
   - `ProductCanvasPreview.InkStrokeCompleted` 事件带产品点集，code-behind 转交 `ClientHomeViewModel.CommitStrokeAsync`；
   - 预览标题由「当前页预览（只读）」改为「当前页画布」。

## 明确不做

- 选择、拖拽、变换、图片/文本/形状插入；
- 笔型工具栏（颜色、粗细、荧光笔切换）；
- 橡皮擦（本切片不做，已由后续「橡皮擦切片」补上）；
- 逐点实时压力曲线重采样、笔迹预测、惯性平滑；
- 协作、AI、MCP、plugin View，以及任何 legacy 编辑 UI（`InkSurface`）复用；
- 对 legacy `WhiteboardSession` 的任何修改。

## 数据契约

```csharp
internal sealed record ProductStrokeInputDto(
    IReadOnlyList<ProductStrokePointDto> Points);

internal sealed record ProductStrokePointDto(float X, float Y, float Pressure);
```

- 不改动现有 `WorkspaceSnapshotDto`/`CanvasSnapshotDto`；提交后的权威快照由既有映射产生，新笔画以 `CanvasStrokeDto` 出现在 `CurrentCanvas.Objects`。
- `ContentStamp` 语义不变：提交笔迹改变持久化内容，页面选择不改变。

## 关键流程

1. pen-down：控件记录起点，进入在途状态，`InvalidateVisual` 绘制预览折线。
2. pen-move：抽稀后追加点，本地重绘；不触碰 VM/facade。
3. pen-up：
   - 点数 < 2 直接丢弃（单击不成笔画）；
   - 控件置 `IsCommitting`，调用 VM 命令；
   - 成功：应用权威快照（含新笔画），控件清空在途层；失败：清空在途层并显示失败文案。
4. 撤销/重做：既有 `UndoCommand`/`RedoCommand` 不变，legacy 历史每笔一条记录（见决策点 D3）。

## 并发与失败

- 笔迹提交与保存、选页、撤销同处协调器 FIFO，天然串行；保存进行中画下的一笔会排队在保存之后。
- 运行时不可用（`RuntimeUnavailable`）、文档无效（`DocumentInvalid`）、取消、内部失败均按 facade 既有错误码返回；控件与 VM 不区分具体异常。
- 进程内取消：本期不提供「取消在途笔画」的 UI，仅 pen-up 前异常终端（窗口关闭）时丢弃在途点。

## 性能约束

- 一次笔迹 = 一次命令 = 一次全页快照 + 一次内容哈希；legacy 快照按页序列化，单笔规模下可接受。
- 采样点上限直接复用 `MaxCanvasStrokePointCount`（10000）；超出上限直接返回 `DocumentInvalid`，控件与 adapter 都不静默截断。
- 在途预览不触发快照、不分配 bitmaps；仅持有一个 `List<ProductStrokePointDto>`。

## 测试面

| 层 | 用例 |
|---|---|
| adapter 单测 | 点映射压力/时间戳单调；点数越界、NaN/Infinity → `DocumentInvalid`；成功返回经快照含新 `CanvasStrokeDto` |
| runtime 单测 | 提交后快照对象数 +1、`ContentStamp` 变化；撤销后恢复且可用性正确；已在 `_lifecycleGate` 内串行（并发提交不交叉） |
| ViewModel 单测 | 命令经协调器；`ContentChanged` 触发 `ObserveContentMutation`；失败只更新消息 |
| 控件单测（无 STA 纯函数） | 像素→文档坐标反算含 scale/offset 与边界裁剪；抽稀阈值 |
| 手工/走查 | 鼠标画一笔 → 出现笔迹、修订 +1、标题脏标记；撤销一次消失；保存重开仍在；触控笔压感不崩溃（压感值不参与渲染差异验收） |

## 验收标准

1. 鼠标或触控笔画一笔，笔迹出现在画布；`Revision` 递增，`ContentChanged` 为真。
2. 撤销一次，笔迹消失；重做一次恢复。
3. 保存 → 关闭 → 打开，笔迹仍在且 `ContentStamp` 与保存时一致。
4. 提交失败（模拟 `RuntimeUnavailable`）只更新状态文案，画布保持上一次权威快照。
5. 构建 0 警告；所有既有测试保持全绿。

## 待确认决策点

- **D1 橡皮擦（已确认）**：首个切片不纳入；已作为独立小切片落地，见下文「橡皮擦切片」。
- **D2 笔型（已确认）**：固定黑色圆笔 3px，常量在 `LegacyBoardRuntime`；工具栏留到后续切片。
- **D3 撤销粒度（默认采纳）**：每笔一条历史（legacy 原生），不做笔迹合并。
- **D4 输入设备（默认采纳）**：鼠标 + 触控笔；触摸按鼠标路径处理，不做掌拒/惯性。

## 实现记录（2026-12-05）

- 契约：`IWhiteboardApplicationFacade.CommitStrokeAsync` + `ProductStrokeInputDto/ProductStrokePointDto`。
- 运行时：`LegacyBoardRuntime.CommitStrokeAsync` 在既有 `_lifecycleGate` 内调用 `WhiteboardSession.AddStrokeAsync`。
- 适配：`LegacyWhiteboardApplicationFacade` 校验点数 2..10000、坐标/压感有限且压感 0..1，映射为单调时间戳的 `PressurePoint`。
- 输入：`ProductCanvasPreview` 增加鼠标/触控笔采集、0.5 文档像素抽稀、在途笔画本地绘制、pen-up 整笔提交；提交期间拒绝新手势。
- 接线：`ClientHomeView` code-behind 把 `StrokeCommitter` 指向 `ClientHomeViewModel.CommitInkStrokeAsync`。
- 测试：`tests/WhiteBoard.Client.Tests/ProductInkCommitTests.cs`（权威快照、stamp 变化、撤销/重做恢复、无效输入不落库、坐标换算），套件 45 项全绿。
- 未做：真实鼠标/笔交互的人工画布验证（见验收标准第 1 条需人工确认）；选择、变换、图片/文本插入。

## 橡皮擦切片（2026-12-05）

在笔迹切片之上补一条最小擦除通路，仍不新增工具栏。

1. **facade 新命令**：`EraseAtAsync(float x, float y, CancellationToken)`，坐标非有限值时返回 `DocumentInvalid`。
2. **runtime**：`LegacyBoardRuntime.EraseAtAsync` 在 `_lifecycleGate` 内调用 `WhiteboardSession.EraseAtAsync`（legacy 8 文档像素容差、命中即删、按对象入撤销历史），`ContentChanged` 取 legacy `Changed`。
3. **输入**：`ProductCanvasPreview` 增加右键拖动擦除——`EraseCommitter` 为空时不响应；采样 4 文档像素抽稀；单次擦除提交在途时丢弃后续采样（不做队列）；右键释放或丢失捕获即结束。
4. **接线**：`ClientHomeView` 把 `EraseCommitter` 指向 `ClientHomeViewModel.EraseAtAsync`，与笔迹共用同一协调器 FIFO。
5. **测试**：`ProductInkCommitTests` 增加命中删除 + 撤销恢复、未命中 `ContentChanged=false`、非有限坐标 `DocumentInvalid` 不落库、VM 应用权威快照。
6. 已知语义：擦除未命中不产生历史、不改变 `ContentStamp`；一次擦除命中多个对象时每个对象一条撤销记录。

## 快捷键与关闭保护切片（2026-12-05）

不新增工具栏，只补齐桌面客户端基本交互：

1. **快捷键**：`ClientHomeView` 声明 `InputBindings`（Ctrl+Z 撤销、Ctrl+Y 重做、Ctrl+N 新建、Ctrl+O 打开、Ctrl+S 保存）；视图加载后 `Focus()` 使绑定生效，按钮 ToolTip 标注快捷键。
2. **标题**：`MainWindowViewModel.Title` 由文档显示名与脏标记派生（`名称 * · 星绘白板 · 正式客户端`），无文档时回退基础标题；`MainWindow` 在 Region 内容就绪后挂接 `DocumentViewModel.PropertyChanged` 刷新标题。
3. **关闭保护**：文档有未保存更改时 `OnClosing` 取消关闭，显示窗口内确认层（保存并关闭 / 放弃更改 / 取消）；选择保存后文档仍为脏则保持打开。不使用系统 MessageBox——远程桌面/安全管控环境下模态框会不可见地阻塞。
4. **本地化**：`Close.UnsavedMessage`、`Close.Save`、`Close.Discard`、`Close.Cancel` 入中英 resx，确认层通过 `{loc:Loc}` 绑定。
5. **测试**：`MainWindowShellTests.Title_ReflectsDocumentNameAndUnsavedState`；快捷键与关闭确认层的真实交互验证待统一回归时补。

## 选择与变换切片（2026-12-05）

在笔迹/擦除之上接入选择与变换，新增「选择」工具开关（默认「笔」）。

1. **facade 命令**：`SetSelectionAsync`（替换/清空选择，不产生内容变更）、`MoveSelectionAsync(dx, dy)`、`ResizeSelectionAsync(bounds[])`、`RotateSelectionAsync(angle, pivotX, pivotY)`；坐标/尺寸非有限或非法 ID 返回 `DocumentInvalid`。
2. **runtime**：选择走 `SetSelectedObjectIdsAsync`；移动/缩放/旋转先读当前选择再调用 `MoveObjectsAsync`/`ResizeBoundsAsync`/`RotateObjectsAsync`，内容变更走 legacy 历史，选择变化 `ContentChanged=false`。
3. **快照**：`CanvasSnapshotDto` 增加 `SelectedObjectIds`，adapter 只保留当前页仍可显示的对象标识。
4. **交互**：选择工具下单击选中/空白清空、空白拖动框选（Ctrl 加选）、拖动选中对象移动、八向手柄缩放、顶部旋转手柄；拖动过程只做本地预览，释放时提交一条命令；选择命中按对象边界（legacy 空间索引语义，容差 4 文档像素），无需新增 legacy API。
5. **`ContentStamp` 语义**：选择不写内容标识；移动/缩放/旋转进入撤销历史并触发脏标记。
6. **测试**：facade 假实现已同步；真实交互与产品级读写回归待统一补。

## 删除选中切片（2026-12-05）

1. **facade 命令**：`DeleteSelectionAsync()` 删除当前选择并清空选择；空选择返回 `ContentChanged=false`。
2. **runtime**：读取当前选择后调用 `DeleteObjectsAsync`，每个对象进入 legacy 撤销历史。
3. **交互**：选择工具下按 `Delete`/`Backspace` 或点击工具栏「删除」。
4. **测试**：真实 runtime 覆盖删除、撤销恢复与空选择无变更；VM 命令覆盖权威快照应用。

## 笔迹样式切片（2026-12-05）

1. **facade 契约**：`ProductStrokeInputDto` 增加可选 `ProductStrokeStyleDto(PenKind, ColorArgb, Thickness)`；未提供时按画笔、黑色、3 像素提交；`PenKind=Eraser`、粗细非有限、超出 `ProductDocumentLimits.MaxStrokeThickness` 返回 `DocumentInvalid`。
2. **runtime**：`CommitStrokeAsync` 接受 `StrokeStyle` 构造 `StrokeObject`，样式随页面序列化持久化。
3. **交互**：样式工具栏提供笔型（画笔/荧光笔/马克笔）、八色板与 1–24 连续笔宽；在途预览使用当前样式（荧光笔显示半透明）；样式只作用于之后提交的新笔迹，legacy 无修改已有对象样式的命令。
4. **测试**：真实 runtime 覆盖样式落盘与非法样式拒绝；VM 覆盖所选样式进入提交 DTO。

## 图片插入切片（2026-12-05）

1. **facade 契约**：`InsertImageAsync(ProductImageInputDto(Bytes, CenterX, CenterY))`；空字节、超过 `ProductDocumentLimits.MaxCanvasImageBytes`（20 MB）、中心点非有限值返回 `DocumentInvalid`。
2. **runtime**：`ImageAssetValidator` 验证格式与像素预算取得原始宽高；按画布 80% 上限等比适配（不放大）后，以中心点放置并夹紧到画布内；`RawImageAssetStore` 按内容哈希去重存储资产，`AddImageAsync` 写入当前页，新对象自动选中并进入撤销历史。
3. **交互**：工具栏「插入图片」经 `IWhiteboardFilePicker.PickImageFileAsync` 选择 png/jpg/jpeg/gif/bmp，读取前先按文件大小预检；插入后可用选择工具移动/缩放/旋转。
4. **测试**：真实 runtime 覆盖资产落库、等比居中放置与自动选中、非法输入不落库；VM 命令覆盖从选择文件到权威快照应用。

## 插入文本切片（2026-12-05）

1. **facade 契约**：`InsertTextAsync(ProductTextInputDto(Content, CenterX, CenterY, Style?))`；空白内容、长度超过 `ProductDocumentLimits.MaxCanvasTextCharacters`、中心点非有限值、样式非法（空字族、字号 ≤0 或超过 `MaxCanvasTextFontSize`）返回 `DocumentInvalid`。
2. **runtime**：按全角 1em、半角 0.55em、行高 1.35em 估算选择框（适配层无字体度量），中心点夹紧画布后 `AddTextObjectAsync` 写入当前页，新对象自动选中并进入撤销历史。
3. **交互**：工具栏「插入文本」打开窗口内浮层输入（多行，取消/插入），插入时取当前笔色、微软雅黑 24 像素；插入后可用选择工具移动/缩放/旋转，legacy 无修改已有文本内容的命令，当前版本不支持再次编辑文字。
4. **测试**：真实 runtime 覆盖内容/默认样式/居中/自动选中与非法输入不落库；VM 覆盖浮层打开、空白内容不插入、确认后应用权威快照。
