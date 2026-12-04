# 插件运行时生命周期状态机（Phase 1 设计稿）

> 状态：待评审（2026-12-03 已完成两轮 codex 审查整改，见 §12）。
> 本稿只定义实现边界与验收标准，不新增公共 API、不修改 `PluginManifest`、不实现热加载/热卸载。
> 上位文档：`docs/plugin-system-design.md` §6（目标生命周期）、`docs/architecture.md` 演进项 1/2/3。

## 1. 范围与非目标

本阶段目标：把现有「启动期加载 + Host 关闭时统一卸载」的隐式流程，显式化为每个插件一份的状态机，使状态迁移可断言、可观测、幂等，并为插件级 DI、资源清单、语言中立 runtime 提供挂载点。

本阶段明确不做：

- 不提供运行时热加载、热卸载、插件停用界面或 runtime refresh；
- 不把 `StartupPluginRuntime.Dispose()` 包装成公共卸载 API；
- 不修改插件发现、依赖排序、共享程序集白名单的现有语义；
- 不改变「插件是受信任代码、ALC 不是安全沙箱」的边界；
- 不新增模块实例的 `Dispose` 所有权，不承诺关闭插件对外工作入口、终止插件后台任务；
- 不新增 `StartAsync`/`StopAsync` 并发的额外保证，沿用 Generic Host 自身的串行语义。

## 2. 与现有实现的职责映射

| 现有组件 | 状态机职责 |
| --- | --- |
| `StartupPluginDiscoverer.Load` | 装载成功后创建句柄，状态初始化为 `Loaded`；装载失败不产生句柄，不进状态机 |
| `StartupPluginLoadHandle` | 持有状态机；`Dispose` 负责 `Disposed -> Unloaded`，保证 `AssemblyLoadContext.Unload()` 每句柄只调用一次 |
| `StartupPluginRuntime` | 反向遍历句柄执行 Dispose；不直接改状态 |
| `StartupPluginState` | 多目录发现的汇聚与去重；Host 构建失败时兜底 Dispose；决定哪些句柄参与宿主生命周期 |
| `PluginAwareHost` | 状态迁移的宿主侧触发点：`StartAsync`、`StopAsync`、`Dispose/DisposeAsync`；清理顺序的唯一所有者 |
| `FrameworkHostedLifecycleService` | 负责模块 `Initialize/StartupTask/Start/Stop` 的实际顺序；插件模块与其他模块同批处理，状态机只观察结果，不重复编排 |
| `ApplicationLifetime` | 不直接驱动插件状态；插件容器内的 `IApplicationLifetimeAware` 与宿主组件同批挂接（2026-12-04 起，迁移到独立容器后仍保留回调），订阅在正常停止（`Stopped` 广播后）、启动失败回滚与插件容器释放前确定性退订 |

关键不变量（Phase 1 只观察、不改变）：

1. **模块实例不由 DI 持有。** 模块由 `StartupPluginDiscoverer.Load` 通过 `Activator.CreateInstance` 创建，`ModuleRegistry` 只暂存并调用 `ConfigureServices`，模块对象本身不注册为 DI 服务。因此 `host.Dispose()` 只释放 DI 拥有的服务，**不会** Dispose 模块实例，也不会清空 `ModuleCatalog` 对模块的引用。
2. **模块引用由句柄清空。** `StartupPluginLoadHandle.Dispose` 清空 `_modules` 后调用 `LoadContext.Unload()`；`StartupPluginRuntime.Dispose` 反向遍历各句柄。
3. **清理顺序。** `PluginAwareHost` 必须先 `host.Dispose()/DisposeAsync()`、后释放插件资源，最后才允许 `Unload()`。该顺序是 PR2 的实施要求（现实现见 §5 的已知缺口），状态机不得改变它。
4. 状态机中的 `Disposed` 只表示「上述清理阶段已执行完毕」，不表示模块对象被 Dispose。

## 3. 状态模型

状态机以「插件句柄」为粒度，一个句柄对应一个插件（可含多个模块）。

| 状态 | 含义 |
| --- | --- |
| `Loaded` | ALC 已创建、入口程序集已加载、模块实例已创建；尚未经过宿主生命周期 |
| `Active` | 本句柄的模块已被 `StartupPluginState.Add` 接受进入宿主生命周期，且 `Host.StartAsync` 成功返回 |
| `StopRequested` | 观察到宿主停止入口（`PluginAwareHost.StopAsync` 被调用）；**不承诺**入口已关闭或插件已拒绝新工作 |
| `Stopped` | 框架停止尝试流程已结束（模块 `StopAsync` 全部返回，或异常已记录），携带 `StoppedOutcome`（`Completed`/`Failed`）；**不表示**插件后台工作已退出 |
| `Disposed` | 清理尝试已结束：宿主 DI 释放流程执行完毕（如已构建）且插件级资源已释放；宿主释放本身可能失败，结果记入 `CleanupOutcome`；模块实例本身未被 Dispose（当前无所有权） |
| `Unloaded` | `AssemblyLoadContext.Unload()` 已调用，句柄不再对外暴露模块 |
| `Faulted` | **非终结的失败阶段**：**仅当框架启动阶段结果可归因为失败**（`FrameworkHostedLifecycleService` 的 `Initialize/StartupTask/Start` 失败并完成回滚）时标记；`Current` 仍可继续迁移到 `Disposed -> Unloaded` |

失败事实不依赖 `Current` 长期停留在 `Faulted`。每个句柄保存两组正交信息：

- **启动结果**（`StartupResult`）：`Pending` / `Succeeded` / `Failed(阶段, 异常类型)`，只描述框架启动阶段；
- **宿主级失败归因**（`HostStartFailure`）：无法归因到框架阶段时记录的异常类型，可为空；记录它**不改变** `StartupResult`，也不改变生命周期阶段。

`Faulted` 的触发范围限定为上述框架启动阶段失败。装配失败（`Build`/`ConfigureServices`）走 `Loaded -> Disposed -> Unloaded`；发现失败不产生句柄；**宿主级启动失败但无法归因到框架阶段**（例如其他 `IHostedService` 的 `StartAsync` 抛异常）只记录 `HostStartFailure`，不得标记 `Faulted`，也不得据此声称模块已回滚。三者不可互相冒充。

未被接受参与宿主生命周期的句柄（跨次发现 ID 重复时的副本，见 `StartupPluginState.Add`）只允许 `Loaded -> Disposed -> Unloaded`，不得标记 `Active`/`Stopped`。

`Collected` 不作为迁移状态，而是卸载后的诊断结果：`WeakReference` 在受控 GC 后仍存活时记录 `PluginResidualReference` 诊断，不阻塞卸载流程，也不承诺回收成功率。

## 4. 迁移表

| 从 | 触发 | 触发方 | 到 | 规则 |
| --- | --- | --- | --- | --- |
| — | 入口程序集加载与模块创建成功 | `StartupPluginDiscoverer` | `Loaded` | 构造句柄时写入初始状态 |
| `Loaded` | 已被接受且 `Host.StartAsync` 成功返回 | `PluginAwareHost` | `Active` | 只推进被接受的句柄；未接受句柄不得进入 |
| `Loaded` | 框架启动阶段失败（内部阶段结果为 `Failed`，`FrameworkHostedLifecycleService` 已回滚并上抛） | `PluginAwareHost` | `Faulted` | **先查询内部阶段结果再判定**；结果为 `Failed` 才标记，不吞异常 |
| `Loaded` | `Host.StartAsync` 抛出但内部阶段结果不是 `Failed`（如其他 `IHostedService` 失败） | `PluginAwareHost` | 不变 | 记录 `HostStartFailure`；`StartupResult` 保持 `Pending`；Host 内部会自行停止已启动服务，但包装器的 `StopAsync` 观察不到，**不伪造 `Stopped`/`Faulted`**；随后 Dispose 走清理路径 |
| `Active` | `Host.StopAsync` 进入 | `PluginAwareHost` | `StopRequested` | 与 `FrameworkHostedLifecycleService.StoppingAsync` 并行观察，不重复触发停止 |
| `StopRequested` | 模块停止流程返回（成功或聚合异常） | `PluginAwareHost` | `Stopped` | 记录 `StoppedOutcome`；先标记再上抛聚合异常 |
| `Active` | `Host.Dispose` / `DisposeAsync` 未经过 `StopAsync` | `PluginAwareHost` | `Disposed` | 现有路径：Dispose 不调用模块 `Stop`，**不得伪造 `Stopped`** |
| `Loaded` | `Host.Dispose` / `DisposeAsync`，或 `BuildModularHost` 兜底 | `PluginAwareHost` / `StartupPluginState` | `Disposed` | 未启动、装配失败均走此路径 |
| `StopRequested` / `Stopped` / `Faulted` | `Host.Dispose` / `DisposeAsync` | `PluginAwareHost` | `Disposed` | 清理路径，见 §5 的非法迁移处理 |
| `Disposed` | `AssemblyLoadContext.Unload()` 调用完成 | `StartupPluginLoadHandle.Dispose` | `Unloaded` | 每句柄恰好一次 |
| `Unloaded` | 受控 GC 后弱引用检查 | 诊断组件 | —（记录 `Collected` 结果） | 失败只记录，不回退状态 |

`Loaded -> Disposed -> Unloaded` 的短路路径覆盖三种场景：`BuildModularHost` 装配失败、构建成功但从未启动、跨次发现的重复 ID 副本。

## 5. 并发与幂等

每个句柄用一个整型状态字段，通过 `Interlocked.CompareExchange` 推进；每次迁移声明合法源状态集合。非法迁移按调用性质分开处理：

- **生命周期入口**（`StartAsync`/`StopAsync` 观察点）：非法迁移视为编程错误，记录诊断后抛 `InvalidOperationException`，不静默继续。
- **清理路径**（`Dispose`/`DisposeAsync`/`Unload`）：非法迁移只记录诊断并继续执行清理；清理不因状态断言失败而漏释放，也不重复执行声明为一次性的动作。

**单一清理所有者。** 现实现 `PluginAwareHost.Dispose/DisposeAsync` 分别 `Interlocked.Exchange` `_host` 与 `_pluginResources`，两个并发调用可能：A 取得 host 尚未取得资源、B 取得资源立即 `Unload()`、A 此后才释放 DI——「先 DI 后插件资源」的顺序不被保证。PR2 必须改为：清理由单一所有者执行（例如用一个清理状态 + 完成信号，让后续调用等待同一次清理结束），并保证所有调用在清理完成后才返回。这是实施要求，不声称现状已满足。

**清理失败不阻断卸载。** 宿主 DI 释放抛异常时，插件资源仍必须在 `finally` 中释放（现实现已如此），`Disposed` 只表示「清理尝试已结束」。单一清理所有者负责把结果广播给全部等待者：`CleanupOutcome=Success/Failed(阶段, 异常类型)`；发起调用方重抛原始异常，等待方等到同一结果后再返回/重抛，不得提前返回，也不得因宿主释放失败而跳过 `Unload()`。句柄级清理中，插件服务容器释放与 ALC 卸载的异常分别捕获后统一上抛：只有一处失败保留原异常，两处都失败时聚合。

`StopAsync`、`Dispose`、`DisposeAsync` 重复调用必须幂等：第二次调用不得重复停止模块、重复释放资源或重复 `Unload()`；并发调用必须等到同一次清理完成，不能提前返回。

**清理回调重入。** 若 DI 释放回调（同步或异步）在清理执行期间再次调用本包装器的 `Dispose`/`DisposeAsync`，必须立即返回，不得等待「自己」的完成信号，否则停止流程自锁；独立并发调用者仍按上一段等待同一清理结果。

状态机不持有锁等待异步工作；所有等待发生在宿主生命周期调用内，状态标记只做无阻塞迁移。启动与卸载的互斥沿用 Generic Host 顺序，本阶段不新增保证。

## 6. 失败语义

| 失败点 | 处理 | 状态结果 |
| --- | --- | --- |
| 清单、依赖、入口、程序集解析 | 记录 `PluginLoadFailure`，不产生句柄 | 不进状态机 |
| 模块 `ConfigureServices` 失败导致 `Build` 失败 | `BuildModularHost` 兜底 `Dispose` 已装载句柄 | `Loaded -> Disposed -> Unloaded` |
| `Build` 成功、取 `ILoggerFactory`/写失败日志抛异常 | 现实现只释放插件 ALC，未先释放已创建的 Host；PR2 必须先释放 Host 再释放插件资源 | `Loaded -> Disposed -> Unloaded`，且顺序受测 |
| 模块 `Initialize` 失败 | 失败模块未加入回滚列表；宿主对已初始化模块反向 `Stop`，保留原始异常上抛 | 被接受句柄 `Faulted`，Dispose 后 `Unloaded` |
| `StartupTask` 失败 | 回滚全部已初始化模块（含未执行 `Start` 的模块），保留原始异常 | 被接受句柄 `Faulted`（`StartupResult=Failed(StartupTask, 类型)`），Dispose 后 `Unloaded` |
| 模块 `Start` 失败 | 回滚全部已初始化模块（含未 `Start` 者），保留原始异常 | 被接受句柄 `Faulted`（`StartupResult=Failed(Start, 类型)`），Dispose 后 `Unloaded` |
| 回滚过程中 `Stop` 失败 | 只记 warning，继续回滚，保留原始启动异常 | 同 `Initialize` 失败行 |
| 其他 `IHostedService` 的 `StartAsync` 失败 | 内部阶段结果不是 `Failed`；Host 内部停止已启动服务，包装器观察不到 Stop | 不标记 `Faulted`/`Stopped`，阶段保持 `Loaded`，`StartupResult` 保持 `Pending`，记 `HostStartFailure` |
| 正常停止中模块 `StopAsync` 失败 | 记录后继续，结束聚合为 `AggregateException` 上抛 | 先 `Stopped(Failed)`，再 `Disposed`、`Unloaded` |
| 宿主/DI 释放抛异常 | `finally` 中仍释放插件资源；单一清理所有者广播结果 | `Disposed` + `CleanupOutcome=Failed`，原异常上抛 |
| 插件服务容器构建中途失败 | `ValidateOnBuild` 在宿主构建阶段暴露缺失依赖；已构建容器在宿主存活时逆序释放，根 DI 不先于容器释放；原异常独立上抛，清理也失败时聚合 | `Loaded -> Disposed -> Unloaded` |
| 插件服务容器释放失败 | 记 `plugin.runtime.services-dispose-failed`，继续根 DI 清理与 ALC 卸载；装配回滚阶段释放的失败留存在句柄上 | `CleanupOutcome=Failed`（含回滚阶段失败），原异常上抛；与卸载异常同时出现时聚合 |
| `Unload()` 后仍有强引用 | 记录 `PluginResidualReference`，包含插件 ID 与句柄存活时长 | 保持 `Unloaded` |

`Initialize`、`StartupTask`、`Start` 三类失败的回滚集合不同（失败模块自身是否在回滚列表、是否包含未 Start 模块），测试必须分别覆盖，不得合并为一个「模块启动失败」。

原始异常只进入 `ILogger`，状态机诊断只使用插件 ID、状态名和稳定诊断代码。

## 7. 可观测性

新增内部 `PluginRuntimeEventIds`，与 `PluginDiscoveryEventIds`（1040）分区间，不复用发现事件：

| EventId | 名称 | 时机 |
| --- | --- | --- |
| 1041 | `PluginLoaded` | 句柄创建完成 |
| 1042 | `PluginActivated` | 被接受句柄的 `Host.StartAsync` 成功 |
| 1043 | `PluginStopRequested` | 进入停止入口 |
| 1044 | `PluginStopped` | 模块停止流程返回（附 `StoppedOutcome`） |
| 1045 | `PluginDisposed` | DI 释放与资源释放完成 |
| 1046 | `PluginUnloaded` | `Unload()` 调用完成 |
| 1047 | `PluginFaulted` | 框架启动阶段失败标记（不含宿主级失败） |
| 1048 | `PluginResidualReference` | 卸载后弱引用仍存活 |

1041–1048 已全仓核对无占用（现有区间：1000–1003、1010–1012、1020、1030–1033、1040、1051、1060–1061）。新增 `EventId` 稳定性测试：ID 与名称唯一、不重复定义、不与已有区间相交。

Phase 1 只发出 1041–1047；1048 `PluginResidualReference` 只定义、不发出，受控 GC 回收验证属于完整热卸载事务（见 `docs/plugin-system-design.md` §6）。

1045/1046 必然在 DI 与宿主日志管线释放之后发出（「先释放 DI、后卸载 ALC」的顺序约束），因此属于 best-effort：provider 已关闭时允许丢弃或抛异常，由日志隔离吞掉，不得改变清理结果，也不得以提前卸载换取日志完整性。

宿主级启动失败（`HostStartFailure`）不是生命周期迁移，不单独占 `EventId`，只以诊断代码 `plugin.runtime.host-start-failed` 记录；如需独立事件，PR3 再评估。

诊断代码沿用 `plugin.runtime.<event>` 命名，与 `plugin.discovery.<kind>` 保持同一风格。状态机输出不得包含插件内部对象、路径以外的业务数据或异常 `ToString()`。

## 8. 测试矩阵（Phase 1）

| 类别 | 场景 | 验收 |
| --- | --- | --- |
| 状态单测 | `Loaded -> Active -> StopRequested -> Stopped -> Disposed -> Unloaded` 全链路 | 每步 `Current` 正确，事件按序 |
| 状态单测 | 非法迁移（如 `Loaded -> Stopped`） | 入口路径：抛异常、状态不变、记录诊断 |
| 状态单测 | 清理路径非法迁移 | 不抛异常、状态不变、清理继续 |
| 状态单测 | 重复 `Dispose` / `Unload` | 卸载回调只执行一次 |
| 状态单测 | 并发 `Dispose` 与 `Unload` | 无重复卸载、无状态回退，且各调用都在清理完成后返回 |
| 状态单测 | 抽象动作幂等与诊断代码 | 迁移集合、失败阶段、`StoppedOutcome` 正确 |
| 状态单测 | 宿主级启动失败与启动结果正交 | 阶段不变、`StartupResult` 保持 `Pending`/`Succeeded`，`HostStartFailure` 单独记录 |
| 集成 | 正常启动后关闭宿主 | 状态依次 `Active`、`Stopped`、`Unloaded`；断言 **DI 释放完成先于 `Unload`** |
| 集成 | 构建成功但从未启动 | `Loaded -> Disposed -> Unloaded` |
| 集成 | 重复 ID 副本句柄 | 接受者走 `Active -> Stopped -> Unloaded`；副本只走 `Loaded -> Disposed -> Unloaded` |
| 集成 | 模块 `Initialize` 失败 | `Faulted`、宿主上抛、原始异常保留，Dispose 后 `Unloaded` |
| 集成 | `StartupTask` 失败 | 回滚全部已初始化模块，原始异常保留 |
| 集成 | 模块 `Start` 失败 | 回滚全部已初始化模块（含未 Start 者） |
| 集成 | 回滚中 `Stop` 失败 | 只记 warning，原始启动异常保留 |
| 集成 | 正常停止多模块失败 | 聚合异常上抛，卸载不受阻，`Stopped(Failed)` |
| 集成 | `BuildModularHost` 装配失败 | 已装载句柄直接 `Unloaded` |
| 集成 | `Build` 成功但失败日志写入抛异常（PR2） | 先释放 Host 再卸载 ALC |
| 集成 | 其他 `IHostedService` 的 `StartAsync` 失败（PR2） | 不标记 `Faulted`/`Stopped`，`StartupResult` 保持 `Pending`，记 `HostStartFailure`，Dispose 后 `Unloaded` |
| 集成 | 宿主释放抛异常（PR2） | 插件资源仍释放、`CleanupOutcome=Failed`、原异常上抛 |
| 集成 | 插件服务容器隔离（容器阶段） | 被接受句柄持独立 provider、副本无容器；`host.Services` 解析不到插件服务，插件之间也解析不到对方服务；白名单（`ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`）与宿主为同一实例，宿主其他服务（如 `IHost`）在插件侧不可解析；插件 `IStartupTask` 在宿主任务之后执行；`ModuleContext.Services` 指向插件容器 |
| 集成 | 白名单契约由宿主独占（容器阶段） | 插件对 `ILoggerFactory`、封闭 `ILogger<T>` 等同名注册被构建前剔除，解析结果始终来自宿主实例/宿主工厂 |
| 集成 | 插件 `IApplicationLifetimeAware`（容器阶段） | 插件容器内组件按 `Starting/Started/Stopping/Stopped` 顺序收到回调；未走 `Stop` 的释放路径在容器释放前退订，外部保留 `lifetime` 再推进状态不会回调已清理插件对象 |
| 集成 | 插件服务容器构建失败（容器阶段） | `ValidateOnBuild` 缺失依赖在宿主构建阶段失败；两个已建容器后接一个失败容器时，已建容器在根 DI 释放前**逆序**释放（另以记录型容器单测固定顺序），全部句柄 `Unloaded` 且无残留服务入口 |
| 集成 | 插件服务容器释放失败（容器阶段） | 不阻断卸载，`CleanupOutcome=Failed`，记录 `plugin.runtime.services-dispose-failed`（含插件 ID 与异常类型） |
| 集成 | 清理顺序（容器阶段） | 插件服务容器 → 根 DI → ALC；异步释放挂起时根 DI 不先释放，第二个清理调用不提前返回 |
| 集成 | 真实 `PluginAwareHost` 并发 `Dispose`/`DisposeAsync`（PR2，用屏障暂停释放过程） | 释放完成前不得 `Unload`，所有调用不得提前返回，卸载仅一次 |
| 回归 | 现有插件发现与目录去重测试 | 全部保持通过，`IPluginCatalog` 语义不变 |

状态机为 internal 类型，测试通过 `InternalsVisibleTo("Axinyp.AppFramework.Tests")` 访问；IVT 与状态机同批引入（PR1），否则单测无法编译。

插件 fixture 只复制入口程序集，不带 `.deps.json` 与依赖 DLL；「部署包自带 `Logging.Abstractions`/`Hosting.Abstractions` 时共享表优先于目录解析」需要真实发布形态，留待部署集成用例验证（手工拼装的 deps.json 会在 hostpolicy 组件解析阶段原生崩溃，不放入单测）。

PR1 的幂等单测只验证抽象回调与迁移规则，不能证明真实 ALC 卸载或宿主释放顺序；后者由 PR2 集成测试验收。

## 9. 与演进项 1/2/3 的挂载点

| 演进项 | 挂载位置 | 约束 |
| --- | --- | --- |
| 1. 插件级 ServiceProvider | 已接入（容器级隔离）：宿主构建后为每个被接受句柄构建独立 ServiceProvider；模块服务写入插件集合；白名单契约由宿主独占（构建前剔除插件同名注册，再追加宿主实例）；清理时先释放容器，再进入 `Disposed` | 插件服务不进入宿主根容器、插件之间互不可见（跨插件服务共享留给贡献协议阶段）；容器按根容器使用（默认不校验 scope），scoped 注册实际按单例生命周期释放；白名单共享依赖 `Logging.Abstractions`/`Hosting.Abstractions` 默认落在共享程序集边界；插件容器内 `IApplicationLifetimeAware` 与启动任务同样接入；`Disposed` 语义已扩展为「插件服务容器已释放」；行为变化：宿主无法再从根容器解析插件服务，插件 `IStartupTask` 在宿主任务之后执行 |
| 2. `IResourceProvider` 与资源清单 | 已接入（启动期）：发现阶段按 `resources` 清单校验并绑定句柄；句柄清理开始后拒绝新访问 | 资源入口与插件生命周期绑定，宿主不直读插件目录；入口不持有长驻流，Process IPC 未实现 |
| 3. runtime 与 `protocolVersion` | 已接入（启动期）：发现阶段解析 `schemaVersion`/`runtime`/`protocolVersion`；非 `dotnet-inprocess`、未知 schema、未知顶层字段按 `ManifestUnsupported` 拒绝 | 状态机与句柄实现解耦；当前只有 `dotnet-inprocess` 一种实现，`protocolVersion` 只校验透传 |

三项都要求状态机先存在。第 1 项已于 2026-12-03 按 §11 审批接入 scope 生命周期，并于 2026-12-04 升级为独立容器与白名单转发；第 2 项的启动期内进程资源清单同批接入（`IPluginResourceCatalog`/`IResourceProvider`），第 3 项的 schema 与执行形态字段已接入启动期解析；Process IPC 与非 `dotnet-inprocess` 形态仍未实现。

## 10. 分步落地计划

1. **PR 1**：新增 internal 状态机类型、迁移与幂等单测、`InternalsVisibleTo("Axinyp.AppFramework.Tests")`。纯新增不接线，行为零变化；生产代码暂不可达，属有意暂存。
2. **PR 2**：接入 `PluginAwareHost`（单一清理所有者、Host 先于插件资源的顺序保证、清理结果广播）、`StartupPluginLoadHandle`、`StartupPluginRuntime`、`StartupPluginState`（被接受句柄筛选）、`BuildModularHost`（Host 所有权交接前的清理），并在 `FrameworkHostedLifecycleService` 记录**内部**启动阶段结果供 `Faulted` 归因（不新增公共 API）；补集成测试，含真实 `PluginAwareHost` 并发清理验收。此 PR 触及 `plugin-system-design.md` §9 冻结面，实施前需单独批准。
3. **PR 3**：新增 `PluginRuntimeEventIds`（含稳定性测试）与日志，更新 `docs/plugin-system-design.md` §6；「已实现」标注只覆盖 Phase 1 子集，不得把完整热卸载事务标为已实现。
4. **后续**：按 §9 顺序接入插件 scope（已完成）、资源清单（启动期已完成）与 runtime 字段（启动期解析已完成）；2026-12-04 已把 scope 升级为独立容器，随后评估 Process IPC 与非进程内形态。

每一阶段都保持现有公共 API 与 `IPluginCatalog` 行为不变，且以现有启动期插件测试全绿为回归门槛。

## 11. 审批清单

评审结论（已按 2026-12-03 codex 审查确定）：

1. **`Faulted` 不作为独立终态**：保留为非终结失败阶段；框架阶段失败记入 `StartupResult`，宿主级失败另记 `HostStartFailure`（不改变阶段与 `StartupResult`）；范围限定为 `Initialize/StartupTask/Start` 失败，装配失败与发现失败不经过它。
2. **`Stopped` 判定**：以「框架停止尝试流程已结束」为准，携带 `Completed`/`Failed` 结果；不要求每个模块成功，也不代表后台工作已退出。
3. **EventId 1041–1048**：同意；已全仓核对无冲突，新增唯一性与区间测试。
4. **`InternalsVisibleTo`**：接受，放 PR1 与状态机同批引入；仅授予测试程序集，不新增公共 API。

用户确认（2026-12-03 已批准）：

1. PR2 触及 `plugin-system-design.md` §9 冻结面（`StartupPluginRuntime` 等）：批准解冻实施，仅限内部重构，公共 API 与 `IPluginCatalog` 语义不变；
2. PR2 在 `FrameworkHostedLifecycleService` 增加内部启动阶段结果记录（`FrameworkStartupResult`，不改公共 API、不新增公共类型）：接受；
3. 接入插件级 ServiceProvider scope（演进项 1 的 scope 部分）：批准；`Disposed` 语义扩展为「插件 scope 已释放」，仅为内部实现，公共 API 与 `IPluginCatalog` 语义不变；服务注册仍留在宿主根容器，容器级隔离不在本阶段范围。

用户确认（2026-12-04 已批准）：

1. 演进项 1 升级为**容器级隔离**（选项 B：每个插件独立 ServiceProvider + 显式白名单）：批准；白名单取「最小集 + 宿主生命周期」——`ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`；白名单契约由宿主独占：构建前剔除插件对同名服务（含封闭 `ILogger<T>`）的注册，再追加宿主实例。
2. 行为变化确认：宿主根容器不再能解析插件服务，插件之间互不可见；插件模块的 `ModuleContext.Services` 指向插件容器；插件 `IStartupTask` 在宿主启动任务之后执行，失败与宿主任务同等回滚；插件容器内 `IApplicationLifetimeAware` 继续收到宿主状态回调，并在正常停止、启动失败回滚与插件容器释放前确定性退订；`Logging.Abstractions` 与 `Hosting.Abstractions` 纳入默认共享程序集边界。
3. 范围约束：仅内部实现（`IPluginServiceContainer`/`PluginModuleContainer`/`PluginServiceRegistry`），公共 API 与 `IPluginCatalog` 语义不变；日志诊断代码由 `plugin.runtime.scope-dispose-failed` 更名为 `plugin.runtime.services-dispose-failed`。

## 12. 修订记录

| 审查项 | 问题 | 修订位置 |
| --- | --- | --- |
| H1 | 「模块释放归 DI」与实现不符（模块非 DI 持有） | §2 不变量 1–4、§3 `Disposed` |
| H2 | 双 `Interlocked.Exchange` 无法保证「先 DI 后资源」与并发幂等 | §5 单一清理所有者、§8 并发与顺序测试 |
| H3 | `StopRequested`/`Stopped` 超出可保证范围；`Active -> Disposed` 绕过 Stop | §1 非目标、§3 定义、§4 迁移表、§6 |
| H4 | Build 成功、取日志服务失败时先卸 ALC 未释放 Host | §6 失败表、§8 集成测试、§10 PR2 |
| M1 | 未区分被接受与被拒绝的副本句柄 | §3 末段、§4 短路路径、§8 集成测试 |
| M2 | 失败表未区分 Initialize/StartupTask/Start 与回滚失败 | §6、§8 |
| M3 | `Faulted`「终态」与「仍须迁移」矛盾，范围含装配失败 | §3、§4、§11 决策 1 |
| M4 | IVT 与 PR1 单测冲突 | §8、§10 PR1 |
| 二轮 H1 | 任意 `Host.StartAsync` 异常被映射为 `Faulted`，使限定范围失效 | §3 启动结果与范围、§4 两条迁移、§6、§8、§10 PR2 |
| 二轮 M2 | DI 释放抛异常时 `Disposed` 成功语义与卸载路径未闭合 | §3 `Disposed`、§5 清理失败不阻断卸载、§6、§8 |
| 二轮 M3 | 缺少真实 `PluginAwareHost` 并发清理验收 | §8 并发集成测试、§10 PR2 |
| 二轮 H1 复核 | 启动结果混入 `HostStartFailed`，与实现字段不一致；§4 将 `Active` 列为 `Host.StartAsync` 抛出源（不可达）；§6 两处「同上」指向错误行 | §3 两组正交信息、§4 迁移源改为 `Loaded` 并明确判定依据、§6 重排、§7 事件边界、§8 正交用例 |
| 三轮 H1 | 单句柄/单运行时卸载异常中断其余清理，已清理结果被缓存为永久失败 | §5（聚合语义沿用失败表）、`StartupPluginRuntime`/`StartupPluginState` 循环内聚合、§8 聚合用例 |
| 三轮 M1 | `Failed` 在回滚前发布，日志异常可致「未回滚却标记 `Faulted`」 | `FrameworkHostedLifecycleService` 先隔离日志与回滚再记录阶段、§6 |
| 三轮 M2 | 清理回调重入 `Dispose` 会等待自身完成信号而自锁 | §5 清理回调重入规则、`PluginAwareHost` 重入标记、§8 同步/异步重入用例 |
| 插件 scope | 演进项 1 未接入，`Disposed` 语义未覆盖插件 scope | §9 挂载点、§11 用户确认 3、`PluginAwareHost`/`StartupPluginLoadHandle` scope 创建与先序释放、§8 新增 scope 用例 |
| 插件容器 | scope 与宿主共享服务集合，插件服务仍可从根容器解析，隔离名不符实 | §6 失败表、§8 容器用例、§9 挂载点、§11 2026-12-04 审批、`PluginModuleContainer`/`PluginServiceRegistry`/白名单 |
| 插件容器（codex 复审） | 白名单契约程序集未入共享边界、封闭 `ILogger<T>` 可绕过宿主优先、插件 `IApplicationLifetimeAware` 静默失联、回滚测试未进入逆序释放分支 | `StartupPluginLoadContext` 共享表补 `Logging.Abstractions`/`Hosting.Abstractions`；`PluginModuleContainer` 构建前剔除宿主独占契约；`FrameworkHostedLifecycleService` 枚举插件容器；§8 新增容器回滚逆序单测与集成用例 |
| 插件容器（codex 二次复审） | 生命周期订阅使用匿名委托且未退订，外部保留 `IApplicationLifetime` 时继续持有插件对象 | `FrameworkHostedLifecycleService` 保存订阅并新增 `DetachLifetimeAwareServices`（`Stopped`、启动失败回滚、`Dispose` 调用）；`PluginAwareHost` 在释放插件容器前退订；§8 新增退订集成用例 |
