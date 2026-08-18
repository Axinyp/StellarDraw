# WhiteBoard.Client.LegacyAdapters

应用侧的私有 legacy 产品适配器。它是 P2 产品层的一部分，不是 Axinyp 框架能力，也不是 plugin compatibility host。

## 依赖方向

```text
WhiteBoard.Client Shell
        ↓
Application.Contracts
        ↓
WhiteBoard.Client.LegacyAdapters
        ↓
公开 WhiteboardSession snapshot API
```

`LegacyBoardRuntime` 私有拥有单一 `WhiteboardSession`，通过 `CaptureUiSnapshotAsync` 获取执行器一致快照，并映射为产品 DTO。不得通过 plugin View、DataContext、VisualTree、反射或私有字段获取领域状态。

项目不可打包；它只引用冻结 `WhiteBoard.Core` 和产品 contracts，不引用 `WhiteBoard.Legacy.Compatibility`，也不把 Session 暴露给 Shell。
