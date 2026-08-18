[根目录](../../../CLAUDE.md) > [legacy](../../) > [tests](../) > **WhiteBoard.AI.Tests**

# WhiteBoard.AI.Tests

## 模块职责
冻结 AI 层回归测试，验证 Agent 事件、场景分析、设置、工具注册和 AI 动作。

## 入口与关键符号
`AgentLoopEventTests.cs`、`SceneAnalysisTests.cs`、`SettingsTests.cs`、`ToolRegistryTests.cs`、`WhiteboardAiActionsTests.cs`。

## 依赖与配置
`net10.0`，不可打包；ProjectReference 到 WhiteBoard.AI，使用 xUnit/Test SDK。

## 测试策略与边界
重点保护工具能力、事件流和设置行为；属于 legacy 冻结验证，新增功能不得优先回写此处。AI 主循环详见 [WhiteBoard.AI](../../src/WhiteBoard.AI/CLAUDE.md)。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结测试文档。
