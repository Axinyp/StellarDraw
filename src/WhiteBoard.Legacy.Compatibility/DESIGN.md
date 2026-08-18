# WhiteBoard.Legacy.Compatibility 设计文档

## 设计概述

### 目标

消除 `WhiteBoard.Client` 与 `StellarDraw.Axinyp.Spike` 各自维护的 legacy WPF plugin bridge，使可信 plugin artifact 的加载、WPF 视觉树解绑、资源释放和 collectible ALC 卸载遵循同一套可测试顺序。

### 非目标

- 不将 legacy `IWhiteboardWpfPlugin` 改造成 Axinyp `IModule`。
- 不提供不可信插件沙箱、签名验证、权限隔离或 runtime hot reload。
- 不导出 plugin、view、view handle、Session、`Type`、`Assembly` 或 ALC。
- 不实现保存、协作、AI、MCP 或产品 Application Facade。

## 架构设计

### 整体架构

```text
WhiteBoard.Client / StellarDraw.Axinyp.Spike
       │  ContentControl + trusted DLL + contract adapters
       ▼
LegacyWhiteboardPluginHost (internal)
       │
       ├── LegacyWhiteboardPluginLoadContext (collectible)
       ├── IWhiteboardWpfPlugin
       └── IPluginViewHandle
       ▼
frozen WhiteBoard.Contracts / WhiteBoard.Contracts.Wpf
```

Compatibility 是应用侧本地模块：它可被两个产品消费者项目引用，但不得进入 Axinyp 基础设施的引用图、公共 API、包产物或 `consumer-smoke`。

### 核心组件

- **`LegacyWhiteboardPluginHost`**：以 `SemaphoreSlim` 串行化单 plugin 生命周期；验证输入和 Dispatcher；拥有 visual attach/detach、尽力清理和状态复位。
- **`LegacyWhiteboardPluginLoadContext`**：使用 `AssemblyDependencyResolver` 加载 plugin 依赖；只共享 WPF、Contracts、Contracts.Wpf、`System.Text.Json` 和 `System.Runtime`。
- **friend assemblies**：只开放 internal API 给 Client、Spike 和相应测试程序集，避免形成可消费的运行时公共 API。

## 生命周期

### 加载

```text
validate path / Dispatcher / empty ContentControl
→ create collectible ALC
→ locate exactly one public concrete IWhiteboardWpfPlugin
→ InitializeAsync
→ CreateView
→ StartAsync
→ ContentControl.Content = view
→ atomically commit active state
```

加载任一步失败时，宿主不会提交 active state，并继续执行可用的 Stop、Detach、handle dispose、plugin dispose、CTS dispose 和 ALC unload。

### 卸载与回滚

```text
extract active references and clear host state
→ clear owned ContentControl content, UpdateLayout, wait ApplicationIdle
→ cancel
→ StopAsync
→ IPluginViewHandle.DetachAsync
→ IPluginViewHandle.DisposeAsync
→ IWhiteboardWpfPlugin.DisposeAsync
→ dispose CTS
→ ALC.Unload
```

每一步单独捕获错误，确保后续清理仍可发生。正常卸载中的清理错误作为聚合错误向协调生命周期报告；加载时的清理错误与原始加载错误聚合。Dispatcher 已关闭时，不排队新的视觉树操作，但仍继续非视觉资源释放。

## 设计决策

| 日期 | 决策 | 理由 | 影响 |
|------|------|------|------|
| 2026-08-17 | 采用本地、不可打包的 Compatibility 模块 | 统一两个 WPF consumer 的生命周期语义，且不向 Axinyp 泄漏 legacy 依赖 | Client 与 Spike 仅保留各自的消息总线、host capabilities 和用户状态 |
| 2026-08-17 | ALC 只共享 WPF 和 contracts | 防止 Core/UI/Protocol 被默认上下文固定，从而扩大卸载残留 | plugin 仍须自行解析其私有依赖 |
| 2026-08-17 | WPF 视觉树由 host 独占管理 | 避免调用方持有 `IPluginViewHandle` 导致解绑顺序漂移 | 调用方只暴露内部 ContentControl 槽 |

## 权衡取舍

### 已知限制

- collectible ALC 的回收由 GC 决定；弱引用只能报告「仍待回收」，不能保证即时回收。
- WPF Dispatcher 关闭时无法安全调度 visual detach，因此该路径只继续非视觉释放。
- 插件执行于当前进程，属于受信代码边界而非安全隔离。

### 技术债务

- 生命周期失败注入由独立 WPF/STA fixture 与 Spike 的真实 trusted artifact smoke 共同验证；不复制 frozen plugin 的领域行为。
- P2 将另建 Product Application Facade；Compatibility 不得作为 Session 或文档 API 的来源。

## 安全考量

### 威胁模型

- 错误的 DLL 路径、非托管文件、多个 plugin type 或已占用的视觉槽可能破坏宿主状态。
- plugin、WPF 视觉树或 ALC 引用泄漏会阻止 collectible context 回收。
- 如果未限制依赖，框架或公共包可能意外获得 legacy 领域耦合。

### 安全措施

- 仅接受存在的绝对 `.dll` 路径，并预先验证为 managed assembly。
- 只激活唯一的公开、非抽象 `IWhiteboardWpfPlugin` 实现。
- 不返回或缓存领域 Session，也不反射 plugin 私有成员。
- 清理过程始终将状态先复位，随后尽力释放每个资源，并只在 Debug 诊断中记录 ALC/Dispatcher 状态。

## 变更历史

### 2026-08-17 - 初始版本

**变更内容**：建立 shared Compatibility host、窄共享 collectible ALC、WPF/STA 生命周期测试和 Client/Spike 迁移。

**变更理由**：收敛产品侧 legacy WPF plugin 生命周期，维持 Axinyp 与 frozen legacy 的架构边界。
