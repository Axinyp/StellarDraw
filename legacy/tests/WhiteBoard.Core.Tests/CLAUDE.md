[根目录](../../../CLAUDE.md) > [legacy](../../) > [tests](../) > **WhiteBoard.Core.Tests**

# WhiteBoard.Core.Tests

## 模块职责
冻结 Core 回归测试，保护文档/页序列化、图片资产校验、命令撤销重做、几何算法、Session 边界和并发串行化。

## 入口与关键符号
`WhiteboardSessionBoundaryTests.cs`、`WhiteboardSessionConcurrencyTests.cs`、`WhiteboardDocumentSerializerTests.cs`、`PageSerializerObjectTests.cs`、`UndoRedoStackTests.cs`、`ResizeBoundsCommandTests.cs`、`SvgPathBoundsTests.cs`、`ImageAssetValidatorTests.cs`。

## 依赖与配置
`net10.0`，不可打包；ProjectReference 到 WhiteBoard.Core，使用 xUnit/Test SDK。

## 测试策略与边界
重点验证单执行器和数据完整性；所有测试服务于冻结基线，不能以测试需求推动 Axinyp 框架引用 legacy Core。领域规则见 [WhiteBoard.Core](../../src/WhiteBoard.Core/CLAUDE.md)。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结测试文档。
