# 正式产品运行时迁移边界

## 目的

`WhiteBoard.Client` 已进入正式 Product Document Mode。该模式的目标不是把冻结 legacy 画布插件继续嵌入 Shell，而是建立单一、可审计的产品状态路径：Shell 只通过产品 facade 访问由 `LegacyBoardRuntime` 私有持有的白板运行时。

## 运行时所有权

正式 Client 的数据流为：

```text
WhiteBoard.Client
  -> ClientHomeViewModel / DocumentViewModel
  -> IWhiteboardApplicationFacade
  -> LegacyWhiteboardApplicationFacade
  -> LegacyBoardRuntime
  -> private WhiteboardSession
```

- Shell 只接收产品 DTO、`ApplicationResult<T>` 和稳定 `ProductErrorCode`。
- `WhiteboardSession`、legacy `PageModel`、plugin instance、WPF View、`Type`、`Assembly` 和原始异常不跨越产品边界。
- 文档打开、保存、另存为和工作区刷新都经过同一个 facade/runtime。
- 当前首页展示工作区页面与文档状态，但不宣称已经具备完整画布编辑器。

## 从双 runtime 到单 runtime

旧的验证形态可能同时包含：

1. Compatibility host 加载 frozen `WhiteBoard.Plugin`，插件自己拥有一份 Session 并提供 legacy WPF View；
2. Product facade 通过 `LegacyBoardRuntime` 拥有另一份 Session。

这两份 Session 不共享状态。将 plugin View 放入正式 Shell 会造成画布可见状态与文档命令读写状态不一致，因此正式 Client 不得同时激活这两条路径。

当前正式策略：

- Client 不加载、复制或卸载 `WhiteBoard.Plugin` artifact；
- Client 不引用 `WhiteBoard.Legacy.Compatibility`、legacy Contracts 或 legacy UI/plugin 项目；
- MainWindow 只拥有 Axinyp Main Region；
- Compatibility 生命周期只在独立测试项目和 Spike 中验证；
- Compatibility 不是正式 Client 的 Preview 开关，也不是 Axinyp `IModule`。

## 明确禁区

禁止通过以下方式重新建立双 runtime 或绕过产品边界：

- 从 plugin View、`DataContext` 或反射访问 `_session`；
- 将 `IWhiteboardWpfPlugin` 改造成或注册为 Axinyp `IModule`；
- 向公共 API 导出 Session、plugin handle、View、`Type`、`Assembly` 或 delegate；
- 在正式 Client 中增加 plugin DLL 搜索、复制、动态加载或 ALC 回收路径；
- 使用 UI 快照伪造尚未实现的编辑 mutation 或 dirty tracking。

## P3：最小工作区交互与保存状态

当前正式 Client 仅提供以下受控用例：

- 新建空白文档；
- 添加页面；
- 按稳定 `PageId` 选择页面；
- 调用当前 Session 的 Undo/Redo；
- 打开、保存与另存为。

每个工作区操作都由 facade 返回完整的权威 `WorkspaceSnapshotDto` 和不透明 `ContentStamp`。`ContentStamp` 从规范化的可持久化文档内容计算，刻意排除当前页面索引、UI revision、选择集和 history cursor。因此页面选择不会标记文档为已修改；Undo 恢复到保存 checkpoint 的内容时会恢复 clean 状态。

保存先捕获同一版本的 package 与 `ContentStamp`，再执行原子文件写入，最后重新确认当前 stamp。若保存期间有内容 mutation，磁盘仍保留已写入的旧版本，但 Client 会继续保持 dirty，绝不把旧保存误标为当前 clean。新建与成功打开会建立新的 clean checkpoint。

P3 不提供页面删除、重命名、背景修改、重排、复制或“撤销添加页面”：冻结 Session 未提供可验证的产品级页面管理历史。`AddPageAsync` 不会进入 legacy Undo history。P3 同样不包含画布编辑、协作、AI、MCP、plugin View 或 Compatibility Preview。

## P4：产品操作域与保存确认协议

P4 在承载 `ClientHomeViewModel` 的 Client 产品 Region scope 内新增单一的 `ProductOperationCoordinator`。文件选择、打开、新建、保存/另存为、工作区 mutation、刷新与按页选择都经过该 FIFO 产品操作域；它维护单调 operation sequence 和 document generation，禁止独立 ViewModel 门闩造成操作丢失或旧快照回写。

- 成功 Open/Replace、New 以及内容 mutation 会推进 document generation；旧 generation 的保存不能再更新当前路径、显示名、checkpoint 或状态文案。
- 保存采用 `CapturePackageSnapshotAsync → WriteAtomicAsync → CaptureContentStampAsync`。只有写后 stamp 仍等于捕获 stamp 的 `SavedCurrent` 才能建立 clean checkpoint；内容变化是 `WrittenButContentChanged`，无法确认是 `WrittenButUnverified`，已被替换的文档写入是 `WrittenForSupersededDocument`，后三者都保守保持 dirty。
- 页面选择使用 latest-wins 的待处理 `PageId` 意图；重复 refresh 和选择不会绕过协调器或以未观察的 fire-and-forget 回写状态。成功 Open 直接应用返回的权威 workspace snapshot，不再以异步 `DocumentReplaced` refresh 旁路恢复状态。

`ContentStamp` 继续刻意排除当前页面索引、UI revision、选择集和 history cursor。因此页面选择不会标记文档为已修改；冻结 legacy package 持久化的 `CurrentPageIndex` 只用于非内容的导航恢复。当前没有页面重排或删除，打开后必须满足 `CurrentPageId == Pages[CurrentPageIndex].Id`。一旦引入重排、删除或协作，产品必须以带 schema version、与主文件一起原子写入的 document envelope 持久化稳定 `PageId`，不能用 sidecar 文件。

P4 仍不能把磁盘写入与 frozen `WhiteboardSession` 做成跨层原子事务，也不能协调未来协作远端事件、未受控 legacy 调用方或跨进程写同一路径；这些情形只能通过写后 stamp 检测保守保持 dirty。

## P5：只读画布快照与正式 Client 预览

P5 由同一个 Product runtime 输出当前页的只读 `CanvasSnapshotDto`，并由正式 `WhiteBoard.Client` 的 `ProductCanvasPreview` 负责显示。画布快照只包含经过 adapter 过滤、排序和脱敏的产品 DTO：页面标识、revision、逻辑尺寸、背景、对象边界、行向量六元变换，以及 stroke、shape、path、text、image 或 placeholder 的显示数据。

- `WhiteboardSession`、`PageModel`、plugin View、WPF legacy renderer、文件路径和原始异常不会跨越 facade；`PageModel` 如需反序列化，只在 private adapter 内短暂存在。
- 对象按 `ZIndex` 排序；图片 bytes、路径、文本、字体和对象数量受 `ProductDocumentLimits` 限制。无法验证或不支持的内容降级为 placeholder，不能中断工作区快照或 UI 渲染。
- `ProductCanvasPreview` 是非交互 `FrameworkElement`，只通过 `DrawingContext` 绘制产品 DTO。非法 transform、path、text 或 image 会跳过或显示占位边框，不恢复编辑、选择、拖拽、变换、协作、AI、MCP 或 plugin View。
- `ClientHomeViewModel.CurrentCanvas` 只接受 refresh、open/new、页面选择及其他 workspace mutation 返回的权威快照，并继续受产品操作 sequence 和 latest-wins 选择规则保护。

## 后续演进顺序

后续产品切片应继续沿 facade 边界推进：

1. 新建文档、选页、增删改页和 Undo/Redo 产品用例；
2. 由同一 Product runtime 提供只读画布快照和渲染模型；
3. 基于产品命令实现笔迹、擦除、选择、变换和图片插入（笔迹、擦除、选择/移动/缩放/旋转、图片插入已落地，见 `docs/product-command-editing.md`；文本插入待后续）；
4. 由真实 mutation 事件建立 dirty tracking、关闭确认和恢复机制；
5. 最后接入协作、AI 与 MCP，并且只调用产品用例，不直接持有 WPF 或 Domain Session。

每一步都必须保持正式 Client 与 Compatibility 验证轨互斥。若需要诊断 frozen plugin，使用独立测试/Spike 和固定受信 artifact 路径，不将诊断路径作为产品功能发布。
