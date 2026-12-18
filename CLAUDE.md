# StellarDraw — 智能白板独立仓库

> 本仓库从 ConferenceAIO 主仓（Gitee）的 `SignalR Demo/WhiteBoard/` 子目录迁出，
> 独立维护于 GitHub：https://github.com/Axinyp/StellarDraw

## AI 上下文索引

- **最近扫描**：2026-08-14 15:45:50
- **范围**：活跃框架与 Client Shell、冻结 legacy 基线、样例、消费者验证及测试；共 27 个模块级说明。
- **阅读顺序**：先读本文件和 `docs/development-boundaries.md`，再进入目标模块的 `CLAUDE.md`；模块文档中的边界约束优先于通用说明。
- **机器索引**：`.claude/index.json`（模块路径、入口、测试与已知缺口）。

### 实施进度看板

- `PROGRESS.md` 由 `docs/progress/plan.json` 生成，是唯一的进度事实源；不要手改 `PROGRESS.md`。
- 每个阶段提交前更新 `plan.json` 中对应项的状态与证据（文件/符号/提交主题），再运行 `node tools/progress/status.mjs --write`；漂移告警必须为 0。
- `node tools/progress/status.mjs --strict` 在存在漂移告警时返回非零；`--check` 校验 `PROGRESS.md` 是否与 `plan.json` 渲染结果一致（忽略生成时间等易变行），两者可组合用于本地或 CI 校验。

### 架构导航

```mermaid
graph TD
    R[StellarDraw] --> S[src：活跃演进]
    R --> L[legacy：冻结基线]
    R --> T[tests：活跃测试]
    R --> C[consumers：包边界验证]
    R --> P[samples：样例]
    R --> M[consumer-smoke：最小消费验证]

    S --> SA[Hosting.Abstractions]
    S --> SH[Hosting]
    S --> SW[Hosting.Wpf]
    S --> SC[WhiteBoard.Client]
    L --> LS[legacy/src：领域、渲染、AI、MCP、插件]
    L --> LT[legacy/tests：基线回归]
    T --> TH[Hosting Tests]
    T --> TW[Hosting.Wpf Tests]
    T --> TC[Client Tests]
    T --> TS[Spike Tests / TestSupport]

    click SA "src/Axinyp.AppFramework.Abstractions/CLAUDE.md"
    click SH "src/Axinyp.AppFramework/CLAUDE.md"
    click SW "src/Axinyp.AppFramework.Wpf/CLAUDE.md"
    click SC "src/WhiteBoard.Client/CLAUDE.md"
    click LS "legacy/src/WhiteBoard.Core/CLAUDE.md"
    click LT "legacy/tests/WhiteBoard.Core.Tests/CLAUDE.md"
    click TH "tests/Axinyp.AppFramework.Tests/CLAUDE.md"
    click TW "tests/Axinyp.AppFramework.Wpf.Tests/CLAUDE.md"
    click TC "tests/WhiteBoard.Client.Tests/CLAUDE.md"
    click TS "tests/StellarDraw.Axinyp.Spike.Tests/CLAUDE.md"
```

### 模块导航

| 范围 | 模块 | 模块说明 |
|---|---|---|
| 活跃框架 | Hosting 稳定契约 | [`src/Axinyp.AppFramework.Abstractions`](src/Axinyp.AppFramework.Abstractions/CLAUDE.md) |
| 活跃框架 | Generic Host、模块、插件、设置、本地化 | [`src/Axinyp.AppFramework`](src/Axinyp.AppFramework/CLAUDE.md) |
| 活跃框架 | WPF presentation | [`src/Axinyp.AppFramework.Wpf`](src/Axinyp.AppFramework.Wpf/CLAUDE.md) |
| 活跃应用 | Client Shell | [`src/WhiteBoard.Client`](src/WhiteBoard.Client/CLAUDE.md) |
| 样例 / 消费者 | BasicHost、最小消费、Axinyp Spike | [`samples/BasicHost`](samples/BasicHost/CLAUDE.md)、[`consumer-smoke`](consumer-smoke/CLAUDE.md)、[`Spike`](consumers/StellarDraw.Axinyp.Spike/CLAUDE.md) |
| 活跃测试 | Hosting、WPF、Client、Spike、TestSupport | [`tests/`](tests/Axinyp.AppFramework.Tests/CLAUDE.md) |
| 冻结基线 | AI、Contracts、Contracts.Wpf、Core、Host.Demo | [`legacy/src/`](legacy/src/WhiteBoard.Core/CLAUDE.md) |
| 冻结基线 | Mcp.Core、McpHost、Plugin、Protocol、UI | [`legacy/src/`](legacy/src/WhiteBoard.Mcp.Core/CLAUDE.md) |
| 冻结测试 | AI、Core、Host.Demo、Protocol、UI | [`legacy/tests/`](legacy/tests/WhiteBoard.Core.Tests/CLAUDE.md) |

---

## 项目定位

可插拔白板组件库，面向 Windows 智能会议平板场景。支持：
- 多页白板 / 实时协同（SignalR）
- AI 助手对话（多 LLM 接入 + Tool Use）
- MCP Server/Client 双向集成（Claude Desktop / Cursor 可直接调用白板工具）
- 插件化架构（AssemblyLoadContext 热卸载）

---

## 目录结构

> 2026-08 重组：冻结代码物理隔离到 `legacy/`，`src/` 只保留活跃演进代码。
> 详细边界规则见 `docs/development-boundaries.md`（权威文档）。

```
StellarDraw/
├── src/                              活跃演进代码
│   ├── Axinyp.AppFramework.Abstractions/  框架稳定契约层
│   ├── Axinyp.AppFramework/               框架：Generic Host/模块/插件/设置/本地化
│   ├── Axinyp.AppFramework.Wpf/           框架：窗口/导航/对话框/主题/WPF 本地化
│   └── WhiteBoard.Client/                正式 Client Shell（业务回接进行中）
├── legacy/                           冻结的白板基线（只读参考，CI 持续验证）
│   ├── src/WhiteBoard.*/                 领域/渲染/AI/MCP/插件/Demo 宿主
│   ├── tests/WhiteBoard.*/               基线行为验证测试
│   └── StellarDraw.Legacy.slnx
├── consumers/StellarDraw.Axinyp.Spike/   包边界消费者验证
├── samples/BasicHost/                    框架样例
└── tests/                            活跃代码测试
    ├── Axinyp.AppFramework(.Wpf).Tests/
    ├── WhiteBoard.Client.Tests/
    ├── StellarDraw.Axinyp.Spike.Tests/
    └── TestSupport/
```

---

## 技术栈

- **运行时**：.NET 11, WPF (net11.0-windows)
- **渲染**：WPF DrawingVisual 分层（committed / wetInk / predicted / selection）
- **空间索引**：RBush R\*Tree（`WhiteBoard.Core/Domain/SpatialIndex.cs`）
- **对象变换**：`float[6]` Matrix3x2（行向量约定：x'=x·M11+y·M21+OffsetX）
- **撤销/重做**：Command 模式（`IWhiteboardCommand` → `UndoRedoStack`）
- **AI 接入**：OpenAI / Azure / 自定义 LLM，通过 `ILlmProvider` 抽象
- **MCP**：`ModelContextProtocol` NuGet，支持 stdio + SSE 双传输

---

## 关键文件速查

| 文件 | 职责 |
|------|------|
| `src/Axinyp.AppFramework/Extensions/HostApplicationBuilderExtensions.cs` | 框架入口：AddModule / AddStartupPlugins / BuildModularHost |
| `src/Axinyp.AppFramework.Wpf/Internal/NavigationService.cs` | 区域导航（门闩串行化 + 重入检测） |
| `src/Axinyp.AppFramework.Wpf/Internal/WindowManager.cs` | 窗口生命周期与 DI scope 管理 |
| `src/WhiteBoard.Client/App.xaml.cs` | Client 宿主入口（协调停机模式） |
| `legacy/src/WhiteBoard.Core/Domain/WhiteboardSession.cs` | Session 主入口，操作经执行器串行化 |
| `legacy/src/WhiteBoard.Core/Domain/SpatialIndex.cs` | R\*Tree 空间索引，HitTest / LassoSelect |
| `legacy/src/WhiteBoard.UI/Controls/InkSurface.cs` | WPF 画布，事件路由，分层 DrawingVisual |
| `legacy/src/WhiteBoard.UI/Rendering/InkRenderer.cs` | 所有对象类型的 DrawingContext 渲染 |
| `legacy/src/WhiteBoard.AI/Session/AgentLoop.cs` | LLM 多轮工具调用主循环 |
| `legacy/src/WhiteBoard.Mcp.Core/Hosting/EmbeddedMcpServerHost.cs` | MCP Server 嵌入宿主 |

---

## 构建 & 运行

```bash
# 基础设施（Axinyp 三层 + BasicHost + 框架测试）
dotnet build Axinyp.AppFramework.slnx
dotnet test Axinyp.AppFramework.slnx

# 白板主线（Client + Client.Tests + frozen legacy 全景）
dotnet build WhiteBoard.slnx
dotnet test WhiteBoard.slnx

# 联合开发视图（不替代 CI 的分阶段验证）
dotnet build StellarDraw.slnx

# 冻结基线验证
dotnet test legacy/StellarDraw.Legacy.slnx

# 运行 Client Shell
dotnet run --project src/WhiteBoard.Client

# 运行旧演示宿主（冻结参考）
dotnet run --project legacy/src/WhiteBoard.Host.Demo

# 包边界验证（先 pack，再由 consumer-smoke clean restore/build）
dotnet restore consumer-smoke/consumer-smoke.csproj --configfile consumer-smoke/NuGet.Config
```

`consumer-smoke` 和 `consumers/StellarDraw.Axinyp.Spike` 不加入默认 solution；它们专门验证离开源码 `ProjectReference` 后的包消费边界。

---

## CCG 任务 & 计划

- 进行中任务：`.ccg/tasks/`
- 当前路线图：[`docs/refactor-roadmap.md`](docs/refactor-roadmap.md)
- 设计与历史记录：`.claude/plan/`（仅作为历史参考，不作为当前 solution 边界的权威来源）

---

## 编码约定

- 所有 Session 操作通过 `PostOperationAsync` 在执行器线程运行，禁止直接从 UI 线程修改领域对象
- 几何变更必须通过 `SpatialIndex.Update(obj, mutate)` 原子更新，保持索引同步
- Transform 矩阵采用行向量约定，旋转角顺时针为正
- 新增命令类实现 `IWhiteboardCommand`，通过 `_history.Execute(cmd)` 注册到撤销栈

---

## .context 项目上下文

> 项目使用 `.context/` 管理开发决策上下文。

- 编码规范：`.context/prefs/coding-style.md`
- 工作流规则：`.context/prefs/workflow.md`
- 决策历史：`.context/history/commits.md`

**规则**：修改代码前必读 prefs/，做决策时按 workflow.md 规则记录日志。
