# StellarDraw 双主线重构路线图

> 本文描述长期目标与边界；各分期的完成度、证据与待办以 [PROGRESS.md](../PROGRESS.md) 为准（由 `docs/progress/plan.json` 生成）。

**当前执行版：[框架演进计划 V1.2](framework-evolution-plan.md#当前推进)**（2026-12-19）。D1-0 和 D1-1 已通过 Windows 与 Linux 的适用验收。当前推进 D1-2，已处理回调自等待，下一步验证停止超时与延迟清理。下文 P0 等编号描述双主线历史分期，不替代框架执行顺序。

## 当前目标

StellarDraw 同时承担两条主线：

1. **Axinyp 基础设施**：可复用的 Generic Host、模块、WPF Window/Region/Navigation/Dialog/Theme/Localization 和应用启停能力。
2. **StellarDraw / WhiteBoard 产品**：以 AI 智能白板为目标的真实消费者，当前仍通过受控兼容边界承载冻结的 legacy 白板插件。

三 个活动 solution 提供不同视图：

- `Axinyp.AppFramework.slnx`：基础设施、BasicHost 和框架测试。
- `WhiteBoard.slnx`：活跃 Client、Client 测试以及 frozen legacy 源/测试。
- `StellarDraw.slnx`：上述两条主线的联合开发视图。

`legacy/StellarDraw.Legacy.slnx` 继续是冻结基线的专用验证入口；`consumer-smoke` 和 Spike 继续在 solution 外验证本地 NuGet 包边界。

## 分期

### P0：工程入口收敛

- solution 名称与内容一致；
- 活跃、冻结、包消费者边界在文档和 CI 中一致；
- BasicHost 与 package consumer 复用 `WpfApplicationLifecycle`；
- 保留现有 pack、Spike、Client 和 legacy 的细粒度 CI 阶段。

**退出标准**：三个活动 solution 能独立 restore/build，联合 solution 能完成 no-restore build smoke，legacy solution 未被改动。

### P1：产品侧 legacy 兼容层收敛

已建立 non-packable 的 `WhiteBoard.Legacy.Compatibility`，统一 Client 与 Spike 的 collectible ALC 加载、视觉树 detach、Dispatcher idle、Stop/Dispose/Unload 时序，并通过独立 WPF/STA 测试和 trusted artifact smoke 验证；发布形态（`deps.json` + 完整依赖闭包）由 `tools/verify/trusted-artifact.sh` 验证。

**硬边界**：该项目只属于产品/消费者侧，只引用 `WhiteBoard.Contracts` 与 `WhiteBoard.Contracts.Wpf`，不引用 Axinyp、不进入公共 NuGet 或 `consumer-smoke`、不暴露 `WhiteboardSession`、plugin instance、View、Type 或 Assembly；不能把 legacy plugin 改造成 `IModule`。

### P2：可选 Axinyp Shell

以独立的 `Axinyp.AppFramework.Shell.Abstractions`、`Axinyp.AppFramework.Shell` 和 `ModularShell` sample 提供 workspace/menu/toolbar/status/settings/command contracts 及可替换 renderer。`Hosting.Wpf` 保持通用底座，不塞入产品视觉策略，不承诺 runtime hot reload。

### P3：白板产品 Application 回接

先建立不依赖 legacy 私有类型的产品 Application contracts、domain executor、immutable snapshot 和 compatibility tests，再逐项接入本地保存、协作、AI、MCP。所有写入都必须进入应用/领域 executor；MCP transport 不直接持有领域 Session。

只有产品主路径、渲染行为、保存/协作/AI/MCP 合同以及关闭释放测试均通过后，才评估退役 legacy plugin slot、复制 target 和兼容层。

## 不做事项

- 不把 legacy `WhiteBoard.Plugin` 转成 Axinyp `IModule`。
- 不用 Demo 对 `_session` 的私有字段反射实现正式 Client 能力。
- 不将 package-only consumer 或 Spike 当作普通框架 solution 项目。
- 不因 solution 重组移动 `legacy/` 项目。
- 不在没有产品 Application 证据时宣称 Client 已完成 AI、MCP、协作、远端保存或完整企业 Shell。
