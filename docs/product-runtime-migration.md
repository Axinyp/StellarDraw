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

## 后续演进顺序

后续产品切片应继续沿 facade 边界推进：

1. 新建文档、选页、增删改页和 Undo/Redo 产品用例；
2. 由同一 Product runtime 提供只读画布快照和渲染模型；
3. 基于产品命令实现笔迹、擦除、选择、变换和图片插入；
4. 由真实 mutation 事件建立 dirty tracking、关闭确认和恢复机制；
5. 最后接入协作、AI 与 MCP，并且只调用产品用例，不直接持有 WPF 或 Domain Session。

每一步都必须保持正式 Client 与 Compatibility 验证轨互斥。若需要诊断 frozen plugin，使用独立测试/Spike 和固定受信 artifact 路径，不将诊断路径作为产品功能发布。
