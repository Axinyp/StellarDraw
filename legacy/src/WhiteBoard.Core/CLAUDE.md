[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Core**

# WhiteBoard.Core

## 模块职责
冻结白板领域核心：页面/对象模型、单执行器 Session、空间索引、命令撤销重做、序列化、图片资产、OCR、笔迹预测和几何算法。

## 入口与关键符号
- `Domain/WhiteboardSession.cs`：Channel 单读者执行器，所有状态变更串行化，暴露 UI/文档快照。
- `Domain/SpatialIndex.cs`：RBush R*Tree；几何变更必须用 `Update(obj, mutate)` 原子维护索引。
- `Commands/IWhiteboardCommand.cs`、`UndoRedoStack.cs`：命令历史。
- `Domain/Objects/`：Stroke、Shape、Path、Text、Image、Table、MindMap 等对象。
- `Services/WhiteboardDocumentSerializer.cs`、`PageSerializer.cs`：文档与图片资产持久化。

## 依赖与配置
`net10.0`；依赖 Contracts、Protocol、RBush 3.1.0 和 System.IO.Hashing。采用行向量六元素变换约定，旋转顺时针为正。

## 测试
`legacy/tests/WhiteBoard.Core.Tests` 覆盖序列化、图片校验、几何边界、Undo/Redo、Session 边界与并发。

## 边界与导航
legacy 冻结，不承载新功能或迁移补丁。所有 Session 操作必须进入执行器；不要从 UI 线程直接修改领域对象。渲染层见 [WhiteBoard.UI](../WhiteBoard.UI/CLAUDE.md)。

## 相关文件清单
`Domain/`、`Domain/Objects/`、`Commands/`、`Algorithms/`、`Services/`、`InkForecast/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
