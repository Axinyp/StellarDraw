# WhiteBoard.Client.LegacyAdapters 设计

## 生命周期

- runtime 按首次 facade capture 懒启动一个 `WhiteboardSession`。
- `CaptureUiSnapshotAsync` 在生命周期门闩内调用 Session 的公开异步快照 API。
- runtime 释放时先摘取并 `DisposeAsync` Session；Session 由 runtime 私有拥有。
- facade 将取消、runtime 不可用和内部异常映射为稳定 `ProductErrorCode`。

## 不变量

- Shell 永远只拿到产品 DTO。
- 页面、History、Selection 和渲染数据不跨 adapter 边界；当前只映射页面元数据、画布、当前页和 Undo/Redo。
- P1 plugin compatibility mode 与该 runtime 不共享 Session，也不能作为产品状态来源。
