[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.AI**

# WhiteBoard.AI

## 模块职责
冻结白板基线的 AI 层，包含 LLM/图像生成/语音/MCP 抽象、Agent 工具调用循环、对话上下文、白板动作工具、数学渲染和设置/凭据存储。

## 入口与关键符号
- `Session/AgentLoop.cs`：以 `IAsyncEnumerable<AgentLoopEvent>` 流式运行 LLM、工具调用、破坏性操作确认和结果归一化。
- `Tools/WhiteboardToolRegistry.cs` 与 `Tools/Catalogs/`：工具能力注册和按领域分组。
- `Providers/`、`Abstractions/`：LLM、图像、STT、TTS、唤醒词和数学渲染扩展点。
- `Services/WhiteboardAiActionsImpl.cs`：面向 Session 的业务动作实现。

## 依赖与配置
`net10.0-windows`、启用 WPF；依赖 legacy Core、Contracts、Protocol，以及 Microsoft.Extensions.AI/OpenAI、Whisper.net、NAudio、System.Speech、TinyPinyin 等显式版本包。凭据使用 `ISecretStore`/Windows Credential Store，不应写日志。

## 测试
对应 `legacy/tests/WhiteBoard.AI.Tests`，覆盖 Agent 事件、场景分析、设置、工具注册和白板 AI 动作。

## 边界与导航
整个 `legacy/` 目录冻结，只读参考、CI 持续验证；新 AI 能力不得回写此模块。工具执行必须尊重确认模式、取消令牌和 Session 执行器边界。

## 相关文件清单
`Session/`、`Tools/`、`Providers/`、`Services/`、`Settings/`、`Voice/`、`WhiteBoard.AI.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
