# 插件生命周期闭环验收标准（设计稿）

> 状态：批次 1–3 已实施（2026-12-09 / 2026-12-10 / 2026-12-15），批次 4 的命令入口已按 Phase C 实现，实际契约与原稿的差异见 §4.5。§9 保留各批次当时的记录。本文定义「做到什么算完成」。
> 上位文档：`docs/plugin-system-design.md` §6（目标生命周期）、`docs/plugin-lifecycle-state-machine.md`（Phase 1 实现态）。
> 背景决策：框架层要提供**完整**的插件装配能力（内部受信、进程内），不接受「只做启动期装载」的半成品；但不做对外 SDK、不受信沙箱。

> 后续可靠性与消费验证按 [框架演进计划 V1.2](framework-evolution-plan.md#当前推进) 执行，本文不作为新任务队列。

## 1. 定位与边界

这套能力的定位是「框架内部的受信装配能力」，不是「插件平台」。

| 提供 | 不提供 |
| --- | --- |
| 运行期加载 / 卸载 / 重装（进程内 ALC） | 不受信沙箱、权限、代码签名 |
| 卸载结论（已释放 / 未确认）与残留引用诊断 | 独立进程 / WebView 插件、跨进程 IPC |
| 宿主向插件拉取贡献、宿主合并与路由 | 插件自注册进宿主容器、插件直接操作宿主控件 |
| 必需 / 可选插件的失败策略 | 对外稳定 SDK 与版本兼容承诺 |
| 生命周期诊断快照与事件 | 插件市场、依赖解析、安装器 |

完成定义：第 4 节七个验收项全部满足其「完成判据」，并以可执行测试为准，不以人工演示为准。

## 2. 术语

- **插件**：一个 `plugin.json` 清单描述的、装入独立可回收 ALC 的受信程序集集合。
- **模块**：插件内的 `IAppModule` 实现；一个插件可含多个模块（现状不变）。
- **贡献**：插件声明、宿主执行的入口元数据（本期仅命令入口）。
- **宿主拉取**：宿主在插件激活后主动索取一次纯数据快照，插件不向宿主注册任何对象。
- **已释放 / 未确认**：卸载后受控 GC 下弱引用全部失效 / 仍有存活引用。

## 3. 现状基线与缺口总表

| 验收项 | 现有资产 | 缺口 | 规模 |
| --- | --- | --- | --- |
| 4.1 停机单一所有权 | `PluginAwareHost.StopAsync` 直调 `StopCoreAsync`；阶段保护避免重复标记 | 并发 / 重复 Stop 无共享任务；调用方 token 可取消停止本身；Stop 与 Dispose 交错未定义 | S |
| 4.2 运行期加载 / 卸载 / 重装 | 启动期发现、`StartupPluginLoadHandle`、`StartupPluginRuntime`（仅 Host Dispose 释放） | 无按插件操作的公共入口；无「运行期进入 Active」路径 | M |
| 4.3 卸载回收证明 | 1048 已定义未发出；启动期弱引用测试（`AssertCollected`）证明 Dispose 后可回收 | 运行期卸载无弱引用验证、无结论输出 | S |
| 4.4 必需 / 可选失败策略 | 发现 / 清单失败「跳过并记录」；`ValidateOnBuild` 容器构建失败整体中止宿主构建 | 无 per-plugin 策略；核心启动阶段（`StartAsync`）仍整体回滚 | S |
| 4.5 贡献契约 | `IWpfUiContributionProvider` + `WpfUiContributionCatalog`（依赖 `IModuleCatalog`、记录携带 `Type`） | 仅适用于随宿主构建的模块；外置插件无法登记；目录 Lazy 一次性，运行期变化不可见 | L |
| 4.6 诊断与状态查询 | 事件 1041–1047 文本化；1048 预留 | 无公共快照；无法从进程内回答「为什么没加载 / 为什么没释放」 | S |
| 4.7 口径与文档 | Phase 1 已实现子集标注；PROGRESS 列了 1048 / 热卸载 / 运行期 API | README 仍称 legacy 插件桥承载白板视图；「能力 vs 平台」无单一口径 | S |

进度板映射：4.2 → `items[13]`（运行期插件 API 与 catalog snapshot refresh）；4.3 → `items` 中「1048 残留引用诊断与受控 GC 回收验证」；4.4 ~ 4.6 需在批准后新增板项；4.5 部分覆盖 `items[11]`（完整热卸载事务）与 `items[10]`（贡献协议，但本文不含 IPC）。

## 4. 验收项细则

### 4.1 停机单一所有权

**设计要点**

- `PluginAwareHost.StopAsync` 改为「首次调用创建停止任务，所有调用方 await 同一任务」：任务以 `CancellationToken.None` 执行，调用方 token 只影响自己等待，不中断停止操作（避免半停机）。
- 停止结论（成功或异常）对后续调用方重放，不重试、不覆盖首个失败。
- 交错规则：
  - 停止在途时 `Dispose`：等待在途停止结束后再进入清理；清理仍是引用释放的唯一所有者。
  - 未调用 `Stop` 直接 `Dispose`：保持现状（直接清理）。
  - `Dispose` 后 `Stop`：保持现状（`ObjectDisposedException`）。
  - `Start` 期间 `Stop`：沿用 Generic Host 串行语义，框架不新增编排，文档写明。

**测试方式**：测试夹具宿主计数 `StopCoreAsync` 调用；10 路并发 `StopAsync`；停止失败时多调用方收到同一异常；Stop/Dispose 交错。

**完成判据**

1. 并发 10 次 `StopAsync`，核心停止逻辑仅执行 1 次，全部调用方拿到同一结论；
2. 停止失败不被后续调用「刷成成功」；
3. 上述规则在 `plugin-lifecycle-state-machine.md` §5 有对应表述。

### 4.2 运行期加载 / 卸载 / 重装

**设计要点**

- 新增公共接口（`Abstractions.Plugins`，实现 internal）：

```csharp
public interface IPluginLifecycleService
{
    IReadOnlyList<PluginStateSnapshot> GetPlugins();
    Task<PluginOperationResult> LoadAsync(string pluginDirectory, CancellationToken cancellationToken = default);
    Task<PluginUnloadResult> UnloadAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default);
}
```

- 状态：启动期进入 `Loaded → Active`；运行期 `LoadAsync` 走同一条发现→容器构建→激活路径；`UnloadAsync` 走 4.3 的卸载事务，终态 `Unloaded`，快照保留结论与失败原因。
- 互斥：全部加载 / 卸载 / 重装共享宿主级单锁串行；同一插件 ID 已存在时 `LoadAsync` 返回 `Duplicate`，不并发装入两份。
- `ReloadAsync` = 先 `UnloadAsync` 且必须得到 `Released`，再装载；得到 `Unconfirmed` 时拒绝并提示「需重启应用」，不做覆盖式重载。
- 卸载期间：先从贡献路由与诊断快照摘除插件入口（拒绝新命令），再执行释放，避免「页面还在、代码已卸」。
- `LoadAsync` 只接受宿主配置根目录下的子目录（见 §7 Q3）。

**测试方式**：使用 `tests/fixtures/PluginDeployment` 同型夹具与部署探针；覆盖加载→执行命令→卸载→重装；重复卸载幂等；并发同 ID 加载；无效目录、缺失清单、容器构建失败。

**完成判据**

1. 运行期 `LoadAsync` 后插件可执行其贡献命令；`UnloadAsync` 后快照为 `Unloaded`、命令不可路由；
2. 同 ID 重复加载只有一个成功；
3. `ReloadAsync` 在 `Released` 后成功、`Unconfirmed` 后拒绝；
4. 上述路径有自动化测试，不依赖人工。

### 4.3 卸载回收证明

**设计要点**

- 运行期卸载事务固定顺序：摘除贡献路由与执行器引用 → 释放插件 Provider（异步）→ 清空句柄模块列表并 `Unload()` → 受控 GC（`GC.Collect(2, Forced, blocking)` + `WaitForPendingFinalizers` 两轮）→ 检查弱引用集合（入口程序集、ALC、首个模块实例）→ 结论 `Released` / `Unconfirmed`。
- `Unconfirmed` 时发出 1048 `PluginResidualReference`（含插件 ID，不阻塞卸载流程）；结论写入快照。
- 受控 GC 只在运行期显式卸载与卸载验证时执行；进程退出路径不额外强制 GC（无收益，沿用现状）。
- 已有启动期弱引用测试做法（`AssertCollected`）直接复用，不另造机制。

**测试方式**：连续 20 次 加载→卸载 循环断言弱引用全部失效且 1048 不发出；故意持静态引用的故障夹具断言 `Unconfirmed` 且 1048 发出。

**完成判据**

1. 正常夹具卸载后弱引用全部失效，结论 `Released`；
2. 残留夹具结论 `Unconfirmed` 且 1048 发出一次；
3. 循环 20 次无累积残留。

### 4.4 必需 / 可选失败策略

**设计要点**

- `plugin.json` 增加可选布尔字段 `required`，缺省 `true`（保持现行为）。
- 覆盖范围仅三个装配阶段：发现、清单装载、插件服务容器构建。
  - 必需插件失败 → 宿主构建抛出 `AggregateException`，列明插件 ID、阶段、异常类型；
  - 可选插件失败 → 快照记 `Failed`、发诊断事件，宿主继续启动，其余插件不受影响。
- **明确边界**：核心启动阶段（`IHostedService.StartAsync`）失败仍是整体回滚——Generic Host 没有 per-service 容错语义，不承诺「可选插件启动失败宿主继续」。
- 运行期 `LoadAsync` 失败永远只返回错误结果，不影响已运行宿主。

**测试方式**：两插件夹具（一坏一好）分别配置可选 / 必需；运行期加载坏插件。

**完成判据**

1. 可选场景：宿主启动成功、好插件可用、坏插件快照为 `Failed`；
2. 必需场景：构建失败并给出可定位的聚合异常；
3. 运行期坏插件失败不影响宿主；
4. 文档写明「可选仅覆盖三阶段」这一边界。

### 4.5 贡献契约：宿主拉取

> **实现差异（2026-12-16）**：下方为原始设计。实际 [Phase C](collaboration-and-contributions.md) 复用 Phase B 的 `ICommandRegistry`：插件在私有作用域登记，宿主激活后读取纯数据 `CommandContribution`，按 Order、ID 排序。重复 ID 或快捷键拒绝后登记方；未处理的冲突会触发该插件激活回滚。显示名由登记方提供，图标按 key 获取。不另建 handler 接口、带序号的快照或跨进程协议。

**设计要点**

- 数据层（`Abstractions`，纯数据、不含 `Type`、不含 WPF 类型）：

```csharp
public enum PluginContributionKind { Command }

public sealed record PluginContributionDescriptor(
    string ContributionId, string PluginId, PluginContributionKind Kind,
    string DisplayKey, int Order = 0, string? IconKey = null);
```

- 执行层宿主自持契约，插件实现、宿主从插件 Provider 解析并在 `Active` 期间持有：

```csharp
public interface IPluginCommandHandler
{
    Task ExecuteAsync(string contributionId, CancellationToken cancellationToken = default);
}
```

- 宿主在插件激活后拉取一次 → 合并为不可变 `PluginContributionSnapshot`（含序号）→ 宿主菜单 / 工具栏只认快照；点击按 `ContributionId` 路由。
- 合并规则：排序 = 插件目录顺序 + `Order`；`ContributionId` 重复首个生效，后者记失败诊断（对齐现有 duplicate 语义）；`DisplayKey` 由宿主本地化。
- 与现有实现的关系：编译期模块的 `IWpfUiContributionProvider` 路径保持不动；外置插件走快照路径，**不得**把宿主 `IModuleCatalog` 注入插件侧。两条路径在「命令入口合并点」统一。
- 本期贡献仅命令入口；外置插件的导航页 / 设置页贡献与非命令 WPF 视图明确不做。

**测试方式**：外置夹具插件（不引用宿主 WPF 实现）加载后命令出现并可执行；卸载后命令消失、旧 handler 弱引用失效；重复 ID 冲突；handler 抛异常只影响该次执行。

**完成判据**

1. 外置插件命令可被宿主菜单触发并落到插件 handler；
2. 卸载后入口消失且不可路由；
3. 冲突按既定策略处理；
4. 新路径不依赖 `IModuleCatalog` 注入插件。

### 4.6 诊断与状态查询

**设计要点**

- `GetPlugins()` 返回不可变快照：插件 ID / 名称 / 版本、来源（启动期 / 运行期）、状态、加载时间、停止结论、清理结论、卸载结论、失败（阶段 / 类别 / 异常类型）、贡献数量。
- 事件复用 1041–1048（运行期加载复用 `Loaded`，残留复用 1048），不新增事件码；文案包含插件 ID 与失败阶段，参数具名。
- 快照与事件必须互相印证：同一事实两处不得矛盾。

**测试方式**：事件序列断言（加载 → 激活 → 停止 → 卸载 → 残留）；快照字段断言；失败路径断言可回答「为什么没加载 / 为什么没释放」。

**完成判据**

1. 仅凭快照即可定位失败插件与阶段；
2. 事件序列与快照一致；
3. 事件码唯一性测试保持全绿。

### 4.7 口径与文档

**设计要点**

- 单一口径段落：「内部受信装配能力，不是插件平台」；给出 §1 的提供 / 不提供表。
- 各文档站位：`plugin-system-design.md`（目标态）、`plugin-lifecycle-state-machine.md`（实现态）、本文（验收判据）、README（使用说明）。
- 修正 README:184 关于 legacy 插件桥承载白板视图的过期表述。
- 批准实施后同步 `docs/progress/plan.json` 与 `PROGRESS.md`。

**完成判据**：三处文档口径一致；README 不再有与现状矛盾的描述；进度板与实现一致。

## 5. 非目标

- 不受信插件沙箱、权限模型、代码签名；
- 独立进程 / WebView 插件、跨进程 IPC、`protocolVersion` 运行时协商；
- 对外稳定插件 SDK 与语义化版本承诺（框架内部接口允许演进）；
- 外置插件的页面 / 设置页 / 任意 WPF 视图贡献；
- 不中断服务的热替换（`ReloadAsync` 允许短暂不可用）；
- 插件依赖解析、安装、市场。

## 6. 实施批次与顺序

| 批次 | 内容 | 依赖 | 验收门槛 |
| --- | --- | --- | --- |
| 1 | 4.1 停机所有权 + 4.6 快照/诊断最小版 | 无 | 并发停止测试 + 快照测试全绿 |
| 2 | 4.2 运行期 API + 4.3 回收证明 | 批次 1 | 加载/卸载/重装 + 20 次循环回收 |
| 3 | 4.4 失败策略 + 4.7 文档口径 | 批次 2 | 可选/必需场景 + 文档一致性 |
| 4 | 4.5 贡献最小契约 | 批次 2 | 外置插件命令端到端 |

每批完成后：全套测试全绿、进度板更新、文档同步；批次 4 因触及 WPF 侧合并点，实施前单独确认范围。

## 7. 待确认决策点

| 编号 | 问题 | 建议 |
| --- | --- | --- |
| Q1 | `required` 缺省值 | `true`，保持现行为；可选需显式声明 |
| Q2 | 卸载验证是否总是强制 GC | 运行期卸载总是验证（显式低频操作）；退出路径不验证 |
| Q3 | 运行期加载路径来源 | 仅限宿主配置根目录下的子目录，拒绝任意路径 |
| Q4 | 贡献类型范围 | 本期仅命令入口；页面/设置页留给内部模块 |
| Q5 | 公共 API 位置 | 放 `Abstractions`（框架能力承诺），实现 internal |
| Q6 | `ReloadAsync` 遇 `Unconfirmed` | 拒绝并要求重启应用，不做覆盖式重载 |

## 8. 与产品主线的关系

- 顺序不变：文档可靠性 → 本闭环 → 新引擎重写。本闭环只动 `src/Axinyp.AppFramework*`，不触碰产品与 legacy。
- 若产品主线需要先行，本文可作为冻结的验收契约延后实施，不影响产品批次。
- 批准本文 = 批准整体方向与 §7 建议；逐批实施时按批次确认范围。

## 9. 实施记录

### 批次 1（2026-12-09）

- **4.1 停机单一所有权**：`PluginAwareHost.StopAsync` 改为首次调用创建唯一停止任务，后到调用复用并重放结论；停止以 `CancellationToken.None` 执行，调用方取消只结束等待；停止与清理对 `_host` 的交接共用一把锁，清理先等在途停止；停止任务内重入立即返回。
- **4.6 快照最小版**：新增 internal `PluginStateSnapshot` 与 `StartupPluginState.CreateSnapshots()`，覆盖插件 ID、版本、阶段、是否被接受、启动结果、宿主启动失败、停止/清理结论；公共查询接口留给批次 2 与 `IPluginLifecycleService` 一并暴露。
- **测试**：新增 `tests/Axinyp.AppFramework.Tests/PluginStopOwnershipTests.cs`（并发停止仅执行一次、取消只影响等待、失败重放、停止内重入不死锁、Dispose 等待在途停止、Dispose 内重入不等待自己、停止后 Dispose 抛 `ObjectDisposedException`、快照字段）。框架 155 项、WPF 135 项全绿，0 警告。
- **未做**：`IPluginLifecycleService` 公共接口、运行期加载/卸载、1048 发出、可选插件策略、贡献契约（批次 2–4）。

### 批次 2（2026-12-10）

- **4.2 运行期 API**：新增公共 `IPluginLifecycleService`（`GetPlugins` / `LoadAsync` / `UnloadAsync` / `ReloadAsync`）与 `PluginStateSnapshot`、`PluginOperationResult`、`PluginUnloadResult`、`PluginUnloadConclusion`、`PluginRuntimeState`；实现 internal，仅在已配置插件根目录的宿主中注册。装载目录必须是某个已配置根目录的直接子目录（Q3）；写操作经同一信号量串行。
- **完整激活**：运行期插件与启动期插件走同一套生命周期——模块 `ConfigureServices` 写入独立容器，按序执行 `IAsyncModuleLifecycle.InitializeAsync`、插件容器内 `IStartupTask`、`StartAsync`；`IApplicationLifetimeAware` 按插件粒度挂接并补发当前状态；失败时逆序停止、退订、释放容器并卸载 ALC，句柄标记 Faulted。
- **目录一致性**：运行期装载/卸载同步维护 `IPluginCatalog`、`IModuleCatalog`、`IPluginResourceCatalog` 的快照（写时复制），既有启动期条目不受影响。
- **4.3 回收证明**：卸载事务依次停止模块、退订生命周期、移除目录条目、异步释放服务容器、卸载加载上下文；随后在独立方法中执行三次受控 GC + 终结器等待，以模块实例、入口程序集与加载上下文的弱引用判定 `Released` / `Unconfirmed`。`Unconfirmed` 发出 1048 并拒绝重装（Q6）；退出路径不做验证（Q2）。重装仅在上一次 `Released` 后执行。
- **测试**：新增 `tests/Axinyp.AppFramework.Tests/PluginLifecycleServiceTests.cs`（11 项：装载激活并刷新目录、卸载移除目录且目录可删除、Released 后重装、同目录/异目录重复 ID、越界路径、清单/依赖失败、激活失败回滚后可重试、20 次装载卸载每轮 Released、残留引用 1048、启动期插件拒绝单独卸载、释放后查询抛 `ObjectDisposedException`）。框架 166 项全绿，0 警告。
- **未做**：贡献契约（批次 4）。

### 批次 3（2026-12-15）

- **4.4 必需 / 可选失败策略**：`plugin.json` 新增可选布尔字段 `Required`（缺省 `true`，保持现行为）；显式 `"Required": false` 在字段校验前嗅探，使字段级无效清单也可声明可选，无法解析的 JSON、非对象根与缺失清单一律按必需处理，类型非法（如字符串 `"false"`）回退为必需。
- **覆盖范围**：仅发现、清单装载、插件服务容器构建（含 `ConfigureServices`）三个装配阶段。必需插件失败时宿主构建抛 `AggregateException`，消息列明插件 ID、阶段、异常类型，并整体回滚已装配状态；可选插件失败时句柄置 `Faulted`、从模块与插件目录撤除、发出 1047 `PluginFaulted` 诊断事件（含 `PluginId`/`Stage`/`ExceptionType`），宿主与其他插件继续。发现阶段失败仍走 1040 记录，并在 `IPluginCatalog.Failures` 与 `IPluginLifecycleService.GetPlugins()` 快照（合成 `Faulted` 项）中可见。
- **边界与快照**：核心启动阶段（`IHostedService.StartAsync`）失败仍是整体回滚，不按插件隔离；运行期 `LoadAsync` 失败始终只返回错误结果，不影响已运行宿主。阶段名统一为 `discovery` / `manifest` / `dependency` / `duplicate-id` / `configure-services` / `container`。
- **4.7 文档口径**：`docs/plugin-system-design.md`、`docs/plugin-lifecycle-state-machine.md`、本文与 `README.md` 统一采用「内部受信装配能力，不是插件平台」口径，并修正 README 中 legacy 插件桥承载白板视图的过期表述（正式 Client 为 Product Document Mode，经私有 `WhiteBoard.Client.LegacyAdapters` 访问遗留运行时，legacy compatibility 独立验证）。
- **测试**：新增 `tests/Axinyp.AppFramework.Tests/PluginFailurePolicyTests.cs`（9 项：可选发现 / 配置服务 / 容器失败跳过并保持好插件可用、必需三阶段失败阻断构建并可定位、可选插件 Start 失败仍回滚宿主、`Required` 缺省与显式 false、类型非法回退必需），并适配既有清单 / 发现 / 资源 / 运行期生命周期测试。框架 176 项全绿，0 警告。
- **未做**：贡献契约（批次 4，实施前单独确认范围）。
