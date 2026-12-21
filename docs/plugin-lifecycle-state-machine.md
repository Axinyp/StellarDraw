# 插件运行时生命周期状态机（Phase 1 设计稿）

> 状态：已实施（2026-12-03 完成两轮、2026-12-04 完成三轮 codex 审查整改，见 §12）。
> 本稿只定义实现边界与验收标准，不新增公共 API、不修改 `PluginManifest`、不实现热加载/热卸载。
> 上位文档：`docs/plugin-system-design.md` §6（目标生命周期）、`docs/architecture.md` 演进项 1/2/3。
> 后续补齐范围（运行期加载/卸载、回收证明、贡献契约、失败策略等）见 `docs/plugin-lifecycle-completion.md`。

## 1. 范围与非目标

本阶段目标：把现有「启动期加载 + Host 关闭时统一卸载」的隐式流程，显式化为每个插件一份的状态机，使状态迁移可断言、可观测、幂等，并为插件级 DI、资源清单、语言中立 runtime 提供挂载点。

本阶段明确不做：

- 不提供运行时热加载、热卸载、插件停用界面或 runtime refresh；
- 不把 `StartupPluginRuntime.Dispose()` 包装成公共卸载 API；
- 不修改插件发现、依赖排序、共享程序集白名单的现有语义；
- 不改变「插件是受信任代码、ALC 不是安全沙箱」的边界；
- 不新增模块实例的 `Dispose` 所有权，不承诺接管插件自行创建的入口或后台任务；后续 [Phase B / C](collaboration-and-contributions.md) 仅撤销通过协作服务登记的入口，并取消、等待受跟踪的工作；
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
| `ApplicationLifetime` | 不直接驱动插件状态；插件容器内的 `IApplicationLifetimeAware` 与宿主组件同批挂接到 `LifetimeSubscriptionRegistry`（2026-12-04 起的统一订阅所有权），订阅在正常停止（`Stopped` 广播后）、启动失败回滚、宿主启动失败（其他 `IHostedService` 抛异常、Generic Host 不回滚）与插件容器释放前确定性退订 |

关键不变量（Phase 1 只观察、不改变）：

1. **模块实例不由 DI 持有。** 模块由 `StartupPluginDiscoverer.Load` 通过 `Activator.CreateInstance` 创建，`ModuleRegistry` 只暂存并调用 `ConfigureServices`，模块对象本身不注册为 DI 服务。因此 `host.Dispose()` 只释放 DI 拥有的服务，**不会** Dispose 模块实例。模块引用的切断分两层：句柄 `Dispose` 清空自身模块列表并把容器交给 ALC；框架在宿主终结路径（`PluginAwareHost` 清理时直接清空模块目录——覆盖从未启动、框架协调器未被创建的宿主；`FrameworkHostedLifecycleService.Dispose`；`BuildModularHost` 装配失败与 `ModuleRegistry` 终结性失败）主动清空 `ModuleCatalog`/暂存注册/服务注册表对模块的引用——调用方保留 builder 时，builder 的服务描述符仍持有这些容器，仅靠句柄清空不足以让插件 ALC 可回收（2026-12-04 接入，弱引用测试覆盖）。
2. **模块引用由句柄清空。** `StartupPluginLoadHandle.Dispose` 清空 `_modules` 后调用 `LoadContext.Unload()`；`StartupPluginRuntime.Dispose` 反向遍历各句柄。
3. **清理顺序。** 退订生命周期订阅 → 逆序释放插件服务容器 → 宿主根 DI 释放 → 请求 `Unload()`；`PluginAwareHost` 是该顺序的唯一所有者（2026-12-04 已接入，见 §5）。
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
| `Loaded` | `Host.StartAsync` 抛出但内部阶段结果不是 `Failed`（如其他 `IHostedService` 失败） | `PluginAwareHost` | 不变 | 记录 `HostStartFailure`；`StartupResult` 保持 `Pending`。已核对 .NET 11 `Host.StartAsync`：失败分支只记录并重抛，**不会**进入 `StopAsync`/`StoppedAsync`，也不会停止已启动的托管服务；包装器在该路径退订生命周期订阅，**不伪造 `Stopped`/`Faulted`**，也不得声称已启动服务已被停止；随后 Dispose 走清理路径 |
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

**停止入口单一所有权（2026-12-09）。** `PluginAwareHost.StopAsync` 首次调用在锁内创建唯一停止任务，后到调用复用同一任务并以同一异常实例重放结论，不重试、不改写首次失败。停止操作以 `CancellationToken.None` 执行：调用方取消只结束自己的等待（`WaitAsync`），不取消停止本身，避免半停机。宿主内托管服务在 `StopAsync` 中重入包装器时立即返回（`_stopReentry`），不等待自身。停止与清理对 `_host` 的交接共用 `_lifecycleSync`：清理要么看到已创建的停止任务并先等其结束再释放，要么在停止任务创建前就摘走宿主，不存在「清理已开始、停止才刚启动」的交错；清理路径内重入的停止等待按 `_stopReentry` 跳过，避免自锁。

**清理回调重入。** 若 DI 释放回调（同步或异步）在清理执行期间再次调用本包装器的 `Dispose`/`DisposeAsync`，必须立即返回，不得等待「自己」的完成信号，否则停止流程自锁；独立并发调用者仍按上一段等待同一清理结果。

**生命周期订阅所有权（2026-12-04）。** 宿主与插件容器内的 `IApplicationLifetimeAware` 统一经 `LifetimeSubscriptionRegistry` 单例挂接与退订：挂接中途失败时回滚已挂接订阅再走启动失败路径；`PluginAwareHost` 在宿主启动失败与释放插件容器前**直接解析该注册表**退订，不枚举 `IHostedService`（枚举会触发宿主/用户注册的工厂，对从未启动的宿主产生副作用）。

**运行期装载与卸载（2026-12-10）。** `IPluginLifecycleService` 的写操作经同一信号量串行，装载目录必须是已配置插件根目录的直接子目录。运行期插件复用启动期同一套状态机与激活步骤（模块 `InitializeAsync` → 容器内 `IStartupTask` → `StartAsync`，随后按插件粒度挂接 `IApplicationLifetimeAware` 并补发当前 `Started`）；任何一步失败都在同一阶段内逆序停止已启动模块、退订、释放容器并卸载 ALC，句柄迁移到 `Faulted`，目录与模块条目撤除。卸载事务的顺序固定为「停止模块 → 退订 → 移除 `IPluginCatalog`/`IModuleCatalog`/资源目录条目 → 异步释放服务容器 → `Dispose`（`Disposed` → `Unloaded`）」，随后执行受控 GC 与弱引用检查：`Released` 才允许重装，`Unconfirmed` 发出 1048 并要求重启宿主；宿主退出路径不做回收验证。加载期与卸载期不再枚举 `IHostedService`。运行期插件由宿主在停止启动期插件之前排空，不依赖根 DI 的释放顺序。

**运行期写入与停机边界（2026-12-16）。** 宿主启动成功后开放写入口，`StopApplication`、`StopAsync` 或直接释放后不再接收新写入（`host-state`）。排队操作获得写门闩后复核，已准入的操作允许完成。停止任务等待排空，随后按逆激活顺序释放运行期插件；某个插件失败仍继续清理其他插件并停止宿主，错误由共享停止任务重放。未调用停止就释放时由释放路径接管。

运行期装载只接受已激活的依赖。模块完成初始化、启动与生命周期挂接后才发布模块、资源和插件目录条目；启动过程中不发布临时条目。依赖方仍活动时拒绝单独卸载依赖项（`dependency`），不级联。执行过卸载事务后，只有 `Released` 允许重新装载；`Unconfirmed` 或清理失败同时封锁原目录与 ID（`restart-required`），普通加载也不能绕过。重装时校验原目录清单 ID 未变，准入检查先于模块构造。

**必需 / 可选插件的失败边界（2026-12-15）。** `plugin.json` 的 `Required` 缺省为 `true`，仅作用于发现、清单装载、插件服务容器构建（含 `ConfigureServices`）三个阶段。必需插件失败时宿主构建抛出 `AggregateException`（消息含插件 ID、阶段、异常类型），已装配状态整体回滚；`Required=false` 的插件失败时句柄迁移为 `Faulted`、从模块与插件目录撤除并记录 1047 事件，宿主与其他插件继续。核心启动阶段（`IHostedService.StartAsync`）失败仍整体回滚，不承诺按插件隔离；运行期 `LoadAsync` 失败只返回错误结果，不影响运行中的宿主。

**同步释放的异步语义（2026-12-04）。** 插件容器 `Dispose()` 委托 `DisposeAsync()` 完成（与 Generic Host 的 `Host.Dispose` 同语义）。默认 DI 的同步 `Dispose` 遇到仅实现 `IAsyncDisposable` 的已解析服务会抛出，并中断该容器内剩余服务释放；此处句柄已清空容器引用，后续异步路径无法补做，因此不能在同步入口退化为 `provider.Dispose()`。WPF 侧：优雅停机与停机失败后的二次关闭都端到端 `await host.DisposeAsync()`；只剩 `Application.Exit` 同步事件无法等待，采用**有界等待**（释放放线程池，超时记录告警后继续退出）。依赖 `Dispatcher.InvokeAsync` 的释放实现在阻塞的 UI 线程上仍可能无法完成，该兜底不宣称已消除死锁风险，只保证进程能够退出。

**WPF 协调停机状态闭包（2026-12-04，第七轮）。** 窗口关闭与可控退出共享同一个在途停机任务：`ShutdownAsync` 在 `Stopping`/`Disposing` 时等待该任务而不是提前返回，调用方据此可在 `Application.Shutdown()` 前确保释放完成；后台线程调用会先调度到 UI Dispatcher，停机状态与业务收尾回调在 UI 线程推进（第十三轮起宿主停止与释放移出 UI 线程，见后文）。二次关闭进入 `Disposing` 后，重复关闭继续取消；`Completed` 只在释放结束（成功、失败或超时）后置位，不存在「已标记完成但宿主仍在释放」的窗口。二次关闭在优雅停机仍处于 `Stopping`（在途未返回）时同样有界：不重复调用释放，计时未到时再次关闭保持窗口打开，超过等待上限才放行关窗，在途任务转入后台继续并保留失败观察。**放行关闭（`_closeAllowed`）与强制退出计时（`_forceCloseRequested`）是两个独立标记**，避免计时未到的再次关闭被误放行。强制退出路径有界且离开 UI 线程执行：同步阻塞的 `Dispose` 不会拖住计时与关窗，超过 `ForceExitTimeout`（默认 10s，启动时校验为 `(0, uint.MaxValue - 1 ms]`，对齐 `Task.Delay` 可接受范围）即记录告警、跳过剩余等待并关闭窗口；超时后的后台释放仍保留失败观察，进程级 Exit 不再重复释放。停机路径的日志全部经安全封装：日志提供程序抛异常不得改变停机结论，也不得让共享任务悬挂。`Application.Exit` 兜底对 `Wait` 抛出的 `AggregateException`（释放失败或被取消）只记录日志，不向退出回调上抛。需要可控退出时调用公共 `WpfApplicationLifecycle.ShutdownAsync(Application)`：业务收尾、停止宿主与异步释放全部完成后再返回，调用方随后执行 `Application.Shutdown()`；只有清理真正完成才成功返回——优雅阶段失败先尝试强制释放，释放成功即视为停机完成（原始异常只进日志与超时异常的 `Data`），释放失败或超时以异常告知调用方（「允许退出」与「清理完成」不是同一结论，共享任务不共用成功信号）。`Application.Exit` 兜底若遇到在途停机（`Stopping`/`Disposing`），释放所有权属于该任务：兜底只做有界等待、不另起释放（模块可能仍在 `StopAsync`，并发释放会让停止逻辑访问已释放服务）；等待额度按强制退出计时的**剩余量**计算，已到期（已放行关窗）才跳过，不重复计算完整窗口。**「停机已结束」与「清理已完成」是两个独立结论**：`Completed` 状态只表示停机结束，强制释放超时或失败后再次调用 `ShutdownAsync` 会重放同一条异常，不会误报成功；`_hostDisposed` 只在释放成功结束后置位，失败后强制路径仍会重试。首次关闭遇仅实现 `IDisposable` 的宿主时同步释放在线程池执行，避免冻结 Dispatcher 使二次关闭的强制退出计时无从启动（这类宿主需自行保证释放线程安全）。插件容器的同步 `Dispose` 仍阻塞等待异步释放，其线程契约是「不得在 UI 线程同步调用」，WPF 宿主停机路径不经过该入口。

**WPF 释放线程契约与失败结论（2026-12-04，第十轮）。** 优雅停机对所有宿主（含 `IAsyncDisposable`，如 Generic Host 与插件宿主）都经线程池执行释放：默认 DI 的 `DisposeAsync` 会在首次挂起前内联执行同步服务的 `Dispose()`，在 UI 线程执行同样会冻结 Dispatcher。由此线程契约为**释放实现不得依赖 UI 线程亲和**——需要 UI 线程的资源必须自行经 `Dispatcher.InvokeAsync` 调度（UI 线程同时在等待，消息泵仍会处理这些续体）。释放尝试本身失败（`_disposeFailure`）是独立结论：默认 DI 在首个服务抛错后已把作用域标记为已释放并中断遍历，对同一宿主的强制重试可能只是空操作，因此重试返回不视为「清理补齐」，`ShutdownAsync` 保留首次失败结论。二次关闭启动计时后，若在途优雅停机先失败（例如 `BeforeHostStopAsync` 抛错而释放尚未发生），在**剩余额度**内尝试一次强制释放后再放行关窗，避免「停机失败」直接退化为「不清理就关窗」。`Application.Exit` 同步等待上限按 `ExitDisposeTimeout`（10s）截断：剩余额度可能来自远大于 `Task.Wait(TimeSpan)` 可接受范围的 `ForceExitTimeout`，同步兜底不接受无限等待。

**WPF 停机结论共享与构建重入（2026-12-04，第十一轮）。** 强制关窗的期限先到时，`PublishDeadlineTimeout` 把 `TimeoutException` 发布到共享的优雅停机完成信号：等待 `ShutdownAsync` 的调用方不再永久挂起，且 `_deadlineTimeoutPublished` 保证状态仍为 `Stopping`——清理所有权留在在途任务，Exit 兜底据此只等待、不另起释放，迟到的优雅完成也不得改写该结论。`ShutdownAsync` 在停机/释放回调内重入调用改为抛出 `InvalidOperationException`（重入不是清理成功，静默返回会让推荐的 `await ShutdownAsync(); Application.Shutdown();` 在宿主停止前退出）。模块回调（`GetDescriptor`/`ConfigureServices`）内重入 `BuildModularHost` 在构建入口、进入拥有清理责任的 `try` 之前被拒绝：否则内层可能先返回可用的插件宿主，外层随后失败并在清理分支释放内层正在使用的插件状态。释放线程契约同步写入公共 API 文档（`WpfApplicationLifecycleOptions`）：依赖 UI 线程的释放实现需显式调度或在 `BeforeHostStopAsync` 中完成。

**WPF 统一截止时间与已装配 builder（2026-12-04，第十二轮）。** 二次关闭的强制计时中，若在途优雅停机先失败，强制释放只用**剩余窗口**：`ForceCloseAfterDeadlineAsync` 把剩余量传给 `DisposeAfterFaultAsync`，与关窗共用同一个截止时间，不再为共享释放任务重开完整 `ForceExitTimeout`；期限先到时在放行关窗前调用 `PublishForcedDeadlineTimeout`，把 `TimeoutException` 发布到强制释放的完成信号（`_forcedDisposeCompletion`），等待 `ShutdownAsync` 的调用方在窗口关闭时即可观察到超时，而不是再等一个完整窗口（期间 Dispatcher 可能已结束，任务永远无法发布）。`BuildModularHost` 在进入拥有清理责任的 `try` 之前同时调用 `EnsureNotMaterializing` 与 `EnsureNotMaterialized`：已装配 builder 的二次构建不是可重试的装配失败，进入清理分支会释放首个宿主正在使用的同一份插件状态（容器与服务映射失效）；拒绝发生在获取任何清理责任之前。新增对应框架与 WPF 组合用例。

**WPF 停止线程契约与迟到失败（2026-12-04，第十三轮）。** 宿主停止（`BeforeHostStopAsync` 之后的 `StopModularHostAsync`，含模块 `StopAsync`）移入线程池执行：同步阻塞的 `StopAsync` 若留在 UI 线程，第二次关闭永远无法进入，强制退出计时也无从启动；`BeforeHostStopAsync` 仍在 UI 线程执行，公共文档要求其中不得同步阻塞。强制关窗的期限已发布后，若在途停机迟到失败（例如 `BeforeHostStopAsync` 抛错），窗口已放行、Exit 兜底只负责进程退出，已无接管者：在途任务在停止确认失败后发起一次尽力释放（停止已结束，不与 `Stop` 并发）。超时结论一经发布即为最终结论：之后的实际清理结果（含成功）只完成该次释放，不改写共享结论，`ShutdownAsync` 在 `Disposing` 等待后也重放该超时。启动失败清理与协调停机遵循同一释放线程契约（线程池释放），避免首个服务同步 `Dispose` 冻结 Dispatcher 使失败提示与退出无法进行。插件发现会在扫描阶段执行插件构造函数：发现返回后、把运行时转入插件状态前重新校验 builder，已失效/已装配时先释放本轮运行时再上抛，避免「已登记但没有宿主负责释放」。

**WPF 清理续体与重入关窗（2026-12-04，第十四轮）。** 宿主停止与释放放在同一个不回到 UI 线程的工作任务中执行：强制关窗后 Dispatcher 可能已经结束，任何经 `SynchronizationContext.Post` 回到 UI 线程的续体都会被丢弃，迟到的 `StopAsync` 就永远走不到宿主释放；业务收尾回调仍在 UI 线程启动，其完成后的续体切到线程池。`RunGracefulShutdownAsync` 退出时恢复重入标记，避免同步执行段把标记泄漏给调用方的首次关闭栈。关闭处理器识别该重入标记：释放回调经 `Dispatcher` 请求关窗时取消关闭但不启动强制退出计时——不得把清理重入当成用户二次关闭。强制关窗期限已发布后不再弹出「请再次关闭」提示（用户已经发出第二次关闭请求），只保留日志与调用方可观察的异常。

**WPF 启动期退出与停机结论统一（2026-12-04，第十五轮）。** `RunAsync` 在首次异步等待前登记 `ApplicationStartupGate`：宿主已启动、协调器尚未注册时到达的 `ShutdownAsync` 等待启动结果（注册协调器则接管停机；启动失败则启动路径已完成停止与释放、直接返回），不再把「启动尚未完成」误报成「清理完成」；启动回调内部等待会与 `RunAsync` 互锁，经 `StartupActive` 异步本地标记显式拒绝。停机结论统一以释放结果为准：优雅阶段的原始异常存为 `_gracefulFailure`（只进日志与最终超时异常的 `Data`），`ShutdownAsync` 在 `Stopping`/`Faulted`/`Disposing` 下都等待同一份强制释放结论，先来后到的等待方看到同一结果；释放成功即视为停机完成，失败或超时以该异常告知。启动失败回滚的宿主停止与释放一并移出 UI 线程：同步阻塞的模块 `StopAsync` 不再冻结 Dispatcher，失败提示与退出保持可派发。

**WPF 清理结论的接管与截止时间统一（2026-12-04，第十六轮）。** 启动失败路径的宿主释放结果随 `ApplicationStartupGate` 一并发布：等待中的 `ShutdownAsync` 收到释放异常时抛出，不再把「启动失败 + 释放失败」报告成清理完成；启动失败路径的生命周期日志经安全封装，日志提供程序抛异常不会跳过清理，门闩在 `finally` 中发布，所有终结路径都会放行等待方。优雅停机失败的状态转换与在途结论发布放进同一临界区：期限计时器要么看到超时已发布、要么看到 `Faulted`，不会出现「窗口已按期限放行、等待方却收不到结论」；用户已请求强退（或期限已发布）时，在途任务立即按强制退出的剩余额度发起一次尽力释放，与关窗共用同一截止时间。`ShutdownAsync` 的各接管路径同样使用该剩余额度，不在窗口关闭后再多等一个完整窗口。`Application.Exit` 在途等待结束后若宿主仍未被释放（例如 `StopAsync` 失败且没有等待方接管），由兜底按有界预算补一次释放，结束时置「已尝试」防止并发。

**WPF 释放所有权与结论重放（2026-12-04，第十七轮）。** 宿主释放改为单一共享任务（`_disposeTask`）：优雅停机、强制释放与 `Application.Exit` 兜底都在同一把锁下认领，已有在途尝试时返回同一任务，绝不并发释放同一个宿主；只有上一次尝试已明确失败结束，强制路径才允许发起新的尝试（重试语义不变）。启动失败回滚取日志器失败（解析 `ILoggerFactory` 或 `CreateLogger` 抛异常）回退到 `NullLogger`，清理不再依赖日志路径成功。后台调用 `ShutdownAsync` 时，若 UI Dispatcher 已经结束（调度被取消），直接在调用线程推进停机——已发布的结论（完成、释放失败或强制关窗超时）不依赖 UI 线程，不能因为调度取消就变成 `TaskCanceledException`。

**WPF 停机结论的属主与同一截止时间（2026-12-04，第十八轮）。** 协调器与启动门闩改存与 `Application` 弱关联的 `ConditionalWeakTable`：`Application.Exit` 之后 WPF 会清空 `Application.Properties`，停机结论（释放失败或强制超时）不能因此丢失——退出后的公开 `ShutdownAsync` 仍重放同一结论，而不是按「从未启动」静默成功。`ShutdownAsync` 等待共享完成信号时一律 `ConfigureAwait(false)`：它可能由后台调用方经 Dispatcher 派发后在 UI 线程执行，Dispatcher 在停机期间结束时回到 UI 的续体会被丢弃，共享任务明明已经完成，调用方却永久挂起。`Application.Exit` 兜底的等待额度同样截断到在途强制关窗与在途强制释放的剩余期限：强制释放已经超时后不再追加一个完整窗口，进程不被拖住。协调器注册即清理所有权边界：注册后后置初始化的异常（含其日志抛错）不再落回启动失败分支停止/释放宿主，避免与关窗、可控退出并发释放。

**WPF 结论发布顺序与强制释放等待（2026-12-04，第十九轮）。** 超时结论改为「先落定状态与结论、再唤醒等待方」：`PublishDeadlineTimeout` 在同一临界区写入 `_deadlineTimeoutPublished`/`_shutdownFailure` 后才 `TrySetException`，等待方的线程池续体不会读到未发布的标志，把超时误判成优雅失败并在 `StopAsync` 仍在途时另起释放；`DisposeAfterFaultAsync` 在持有锁时复核所有权（优雅任务仍在途则只等待），强制释放结果的发布也与同一把锁共用，迟到的结果不会覆盖超时结论。强制释放的等待不再捕获 UI 上下文：`ForceCloseAfterDeadlineAsync`/`RunForcedDisposeAsync` 的 `WhenAny`/`await dispose` 一律 `ConfigureAwait(false)`，从关窗处理器在 UI 线程启动的强制释放在 Dispatcher 结束后仍能发布成功或超时。`Application.Exit` 的直接释放结束后发布可重放终态（成功、失败或超时）：Dispatcher 已关闭后的公开 `ShutdownAsync` 只重放结论，不再在后台推进一次停机（`BeforeHostStopAsync`/`StopAsync` 不得在已释放的宿主上重跑）。

**WPF 启动期退出接管与 Exit 等待结论（2026-12-04，第二十轮）。** `RunAsync` 的 Exit 兜底先于任何异步等待订阅：协调器要等宿主启动与 Shell 创建之后才能构造，这期间到达的 `Application.Exit`（程序化退出、关闭最后一个窗口）由此处理器登记退出请求并把 `TimeoutException`（清理未确认）发布到启动门闩，等待 `ShutdownAsync` 的调用方不再永久挂起；它不停止或释放宿主——启动续体若仍被推进（看到 `StartupExitSignal` 标记）负责停止与释放，Dispatcher 已结束时续体不再运行，宿主随进程终止回收，避免与启动中的宿主并发释放。启动路径在宿主启动后、Shell 创建后各复核一次标记，命中即转入启动失败清理，并且不再弹失败提示、不重复发起退出。`Application.Exit` 在额度内等不到在途停机时发布可重放的超时结论（`PublishExitWaitTimeout`），而不是只记日志后静默返回：等待同一停机的调用方与退出后的重放调用方都收到同一 `TimeoutException`，清理所有权仍留在在途任务，不另起释放。Exit 的两次等待（等在途停机 + 兜底接管释放）共用同一绝对截止时间（`BudgetRemaining`），未启动强制退出计时时预算上限为 `min(ExitDisposeTimeout, ForceExitTimeout)`，单次退出不再可能阻塞近两倍窗口。`ShutdownAsync` 的 `Stopping`/`Disposing`/`Faulted` 分支统一经 `ReplayTaskFailureAsync` 返回：期限/Exit 超时（`GetPublishedFailure`，在锁内读取）优先于在途任务自身抛出的异常，先来后到的等待方不会再出现「一个收到原始停机异常、另一个收到超时」。

**WPF 实际工作与退出结论分离、启动退出后台交接（2026-12-04，第二十一轮）。** 优雅停机的「对外结论」（给等待方的结果任务）与「实际工作」（业务收尾、停止与释放）拆成两个任务：期限超时或 Exit 兜底只结束对外结论，`_gracefulWork` 仍记录实际工作是否在途。`DisposeAfterFaultAsync`、`OnShellClosing` 的接管判断与 `DisposeHostOnce` 的 Exit 等待都以实际工作为准——对外结论已失败不代表 `StopAsync` 已结束，此前按结论判断会在 `StopAsync` 仍在运行时另起释放；停机管线内部（停止已确认失败）调用时显式跳过该守卫，由调用方保证不并发。启动期真实退出不再依赖 UI 续体：Exit 处理器发现宿主已创建时在后台接续清理（先等启动工作结束、再与启动路径共享同一清理任务，第二十二轮细化为 `CleanupStartupHostAsync` + `StartupSettled`），有界阻塞 Exit 事件等待清理结束或发布未确认结论，Dispatcher 已结束时停止与释放仍会执行。启动回调内部触发的退出仍交给启动路径（后台清理会与未完成的启动逻辑并发操作宿主）。清理所有权（`StartupExitSignal.ScheduleCleanupAsync`，第二十二轮取代一次性认领）保证启动路径与退出兜底只有一个执行停止与释放并发布门闩结论。协调器所有权以 `ApplicationStartupGate.Register` 成功为移交条件而非对象构造：`ShellFactory` 返回 `null` 直接按启动失败处理，挂接处理器中途失败先撤销已挂接的处理器再进入启动失败清理，等待门闩的调用方不再悬挂。

**WPF 启动清理共享任务与关窗等待释放结论（2026-12-04，第二十二轮）。** 启动期退出的后台清理不再以「有界等待启动任务」为前置：`StartupExitSignal.StartupSettled` 只在启动工作真正结束（成功注册、失败清理或终结路径）后发布，后台清理无界等待它再停止与释放宿主——Exit 事件的有界等待只约束事件阻塞时长，不取消启动任务，也不允许与仍在启动的宿主（含未完成的 `ShellFactory`）并发清理。清理任务是启动路径与退出兜底的唯一共享任务（`ScheduleCleanupAsync`），由任务自身发布启动门闩结论：无论启动续体还是 Exit 处理器的续体被 Dispatcher 丢弃，等待方都能在额度内拿到结论；额度耗尽时由 Exit 处理器发布可重放的「清理未确认」`TimeoutException`，清理继续在后台推进，首个结论不被迟到结果改写。关窗侧不再以「停机任务是否 faulted」判断清理是否完成（`_gracefulWork` 在 `finally` 中始终以成功完成，优雅失败不会被它暴露）：实际工作结束后改看 `IsHostDisposed()`，宿主未释放时在强制退出的剩余额度内等待接管后的释放任务，释放未完成绝不提前放行关窗。

**WPF 启动清理不依赖 UI 续体、首次终态不可改写（2026-12-04，第二十三轮）。** 启动期退出的清理不再把 `StartupSettled` 当作唯一前置：`RunAsync` 把宿主启动与 Shell 创建的实际任务登记进 `StartupExitSignal.TrackStartupWork`，后台清理先等这些任务在线程池上结束（任务以失败结束也继续停止与释放），再等「启动续体发布 `StartupSettled`」或「Dispatcher 已结束（`HasShutdownFinished`）」二者之一——Dispatcher 已关闭时续体被丢弃、`StartupSettled` 永远不会发布，但此时启动不再推进，清理可以安全地停止与释放宿主；Exit 事件的有界等待照旧只约束阻塞时长。停机终态改为「首次对外发布即提交」（`_conclusionCommitted`）：释放失败、期限超时与 Exit 兜底结论都在同一临界区内落定并提交，之后经 `ClaimDisposeAttemptLocked` 看到 `_hostDisposed` 已置位的 Exit 兜底即使释放任务以成功返回，也不得把已告知等待方的首次释放失败改写为成功（反之亦然）——重试返回不代表补齐清理。启动期 Exit 的同步等待预算统一经 `ClampSynchronousWait` 截断到 `Task.Wait(TimeSpan)` 可表示的 `int.MaxValue` 毫秒，配置允许的更大 `ForceExitTimeout` 不再让退出回调抛出越界异常、跳过门闩结论发布。

**WPF 公开停机不捕获 UI 上下文、启动清理放弃孤儿任务、已提交结论优先重放（2026-12-04，第二十四轮）。** 公开入口 `ShutdownAsync` 与 `RunOnUiDispatcherOrReplayAsync` 的 `CheckAccess()` 真分支改为 `ConfigureAwait(false)`：调用方可能就在 UI 线程，若停机完成前 Dispatcher 结束，回到 UI 的续体会被丢弃——协调器即使已在线程池发布结论，调用方手里的任务也不会完成。启动期清理的等待合并为 `WaitStartupIdleOrDispatcherShutdownAsync`：同时观察登记任务与 `StartupSettled`，Dispatcher 一旦结束立即返回——依赖已关闭 Dispatcher 的孤儿任务（如异步 `ShellFactory` 被丢弃的续体）永远不会完成，继续等它只会让宿主永不停止；不依赖超时猜测，只在该证据下放弃等待。强制重试超时/失败与 Exit 等待超时的发布经 `PreferCommittedConclusion` 优先返回已提交的首次结论，`ReplayTaskFailureAsync` 在任务异常之前检查 `GetCommittedFailure()`：同一次停机里，在途等待方与退出后的重放方不再一个收到 `TimeoutException`、另一个收到首次释放失败。

**WPF 启动清理分区等待、残留启动上下文与退出路径清理交接（2026-12-04，第二十五轮）。** 启动退出的清理把登记的启动任务分成两类：宿主启动（线程池、不依赖 Dispatcher）在任何情况下都要等完才停止与释放——Dispatcher 结束只说明 UI 续体不再被推进，不代表宿主启动已结束，不能与仍在启动的服务并发清理；Shell 创建可能依赖 UI 续体，只在 Dispatcher 存活时等待，Dispatcher 结束后作为孤儿放弃（`TrackStartupWork` / `TrackUiStartupWork`）。Exit 兜底不再依据 `StartupActive` 跳过清理登记：WPF 会把 `Shutdown()` 排入 Dispatcher 并恢复入队时的执行上下文，回调里看到的标记可能只是残留，而清理任务本身会等宿主启动任务结束，交接是安全的；携带该上下文时只登记清理、不同步等待（不在启动调用栈上等自己），以「清理未确认」结论先行。业务收尾 `BeforeHostStopAsync` 与停止、释放一并移入线程池：真实应用退出（`Application.Shutdown()`）会忽略窗口取消并在同步阻塞的 Exit 回调中等待清理，若收尾在 UI 线程启动，其 `await` 续体排进 Dispatcher 后永远不会被推进，宿主一次 Stop/Dispose 都不会执行；线程契约相应改为「业务收尾也不得依赖 UI 线程亲和」。

**WPF 宿主启动脱离 UI 上下文、消费者 UI 收尾迁移与 Shell 后台阶段宽限（2026-12-04，第二十六轮）。** 宿主启动（`StartModularHostAsync`）移入线程池执行：此前在 UI 线程调用 `IHost.StartAsync`，启动逻辑一旦捕获 UI 上下文，续体就需要 Dispatcher 派发；真实应用退出会把 Exit 回调同步阻塞在 Dispatcher 线程上，启动任务可能永远不完成，而清理必须等它结束才停止与释放，宿主便永远得不到清理（`HostFactory` 仍在调用线程构建容器，选项文档同步「启动不得依赖 UI 线程亲和」）。业务收尾在线程池执行后，UI 亲和的收尾（legacy 插件卸载要求视图所属 Dispatcher、状态文字更新）必须由消费者自行经 `Dispatcher.InvokeAsync` 调度，并在 Dispatcher 已开始关闭时跳过：Spike（`UnloadLegacyPluginAsync`）与 WhiteBoard.Client（`ShowStatus`）两个消费者已迁移，新增「业务收尾经 Dispatcher 调度仍在 UI 线程执行并完成停止」用例。Shell 创建等 UI 启动任务在 Dispatcher 结束后不再立即放弃，而是再等待 `UiStartupGrace`（1 秒）：工厂可能在返回前用后台线程解析数据并访问宿主，立即释放容器会与其并发；宽限期过后孤儿任务仍按放弃处理，Exit 的同步等待不受影响。等待循环改为轮询完成标志，不再每 25ms 为挂起任务重建 `Task.WhenAll`（避免在永不完成的任务上积累等待续体）。

**WPF Exit 观察放弃 UI 收尾、启动分区放弃与结论先于日志发布（2026-12-04，第二十七轮）。** 先澄清 WPF 的真实退出顺序：`Application.Shutdown()` 只把 `DoShutdown` 排入 Dispatcher（Normal 优先级）后立即返回，`Exit` 事件在 `Application.OnExit` 的基类实现中同步触发，之后 Dispatcher 才关闭。因此 Exit 回调阻塞期间，排回 Dispatcher 的 UI 续体不会再被推进，而回调返回前的清理（线程池上的停止与释放）仍能落地。协调器据此直接观察 Exit（`_processExitObserved`）：优雅管线开始等待 `BeforeHostStopAsync` 时同时观察该信号，Exit 已开始时放弃等待收尾（继续观察其异常，避免未处理异常拖垮进程），直接停止与释放——二者不依赖 UI 线程，Exit 的有界等待因而能等到清理完成。启动期退出同理：`HandleExitDuringStartup` 在宿主已创建、Dispatcher 存活、启动尚未发布 `StartupSettled` 时调用 `StartupExitSignal.AbandonUiStartup()`，把 UI 启动分区视为被 Exit 冻结（未登记的启动代码全部在 UI 线程上，与 Exit 互斥）；清理只等不依赖 Dispatcher 的宿主启动任务，保证停止与释放发生在 Exit 返回之前。停机结论（成功或失败）改为与状态提交在同一临界区发布、日志在后：等待方不再因日志提供程序阻塞而推迟看到结论。新增真实子进程探针 `tests/Axinyp.AppFramework.Wpf.LifecycleProbe`（真实消息循环）与三个进程级用例，覆盖 `Application.Shutdown()` / Shell 启动期退出 / 正常关窗的清理先后顺序；探针在 `base.OnExit` 返回后记录「app-exit」，事件顺序即代表清理是否早于退出返回。

**WPF Exit 同步等待泵消息、Legacy 宿主尽力释放与超时分支结论先行（2026-12-04，第二十八轮）。** 前一轮的「放弃」策略覆盖了消费者在 Exit 期间排回的 UI 收尾，但漏掉了一类启动期依赖：宿主启动任务本身可能在等待排回 Dispatcher 的续体（例如本地化绑定初始化 `WpfLocalizationStartupTask`），而清理必须等宿主启动结束——Exit 阻塞 Dispatcher 时若不泵消息，启动永远不结束，清理只能等满额度再放弃。新增 `DispatcherSynchronousWait`：同步等待时若当前线程是存活的 Dispatcher，用嵌套 `DispatcherFrame` + 25ms `DispatcherTimer` 轮询完成标志（阻塞等待保留给线程池调用方与已关闭的 Dispatcher），接入 `HandleExitDuringStartup` 与 `WaitForInFlightShutdown`；被排队的启动续体与消费者 UI 收尾因此在 Exit 返回前真正执行，探针的 `application-shutdown` 场景由「跳过收尾」变为 `teardown-enter → teardown-ui → teardown-done → host-stop → disposed → app-exit`。`LegacyWhiteboardPluginHost.DisposeAsync` 改为尽力卸载：Dispatcher 已无法派发时不再抛「未先 UnloadAsync」，而是等生命周期门闩后完成非 UI 清理（停插件、释放视图句柄与 ALC），Spike 跳过卸载的 Exit 路径因此不会让 DI 释放失败波及停机。结论先于日志的范围补齐到全部超时/失败分支：Exit 兜底等待在途停机超时、Exit 兜底直接释放的三个分支、强制释放超时与失败均在锁内发布结论后再写日志。探针新增 `exit-during-host-startup` 场景（启动期 Dispatcher 亲和宿主服务），并新增「退出等待超时结论先于阻塞日志」用例。

**Exit 不再宣布所有权移交、启动/收尾持续等待与 Legacy 跨线程视图脱离（2026-12-04，第二十九轮）。** 前两轮给 Exit 做了两件事：观察到 Exit 即放弃等待 UI 收尾，以及同步等待时泵消息推进被排队的 UI 续体。二者放在一起自相矛盾：Exit 只是阻塞了 Dispatcher 线程，消息泵仍会推进 UI 续体，被「放弃」的收尾与启动实际上仍可与宿主停止、释放并发执行，而 Exit 已把它们当成交出清理。本轮统一契约为「超时可以结束等待，但不能把仍在访问宿主的任务视为已交出清理所有权」：`RunGracefulShutdownAsync` 不再观察 `_processExitObserved` 放弃业务收尾，只有 `Shell.Dispatcher` 开始/完成拆除（`HasShutdownStarted`/`HasShutdownFinished`）时才按孤儿放弃；`StartupExitSignal` 删除 `AbandonUiStartup`/`UiStartupAbandoned`，`WaitStartupIdleOrDispatcherShutdownAsync` 在 Dispatcher 存活时始终等待登记任务并等 `StartupSettled`（Dispatcher 拆除后的 1 秒 `UiStartupGrace` 保持不变）。Exit 的等待超时只发布可重放结论，停止与释放仍由在途任务独占。防止消息泵重入再启动停机：`OnShellClosing` 在 `_processExitObserved` 已置位时直接放行关闭，不再启动停机或强制计时；`ShutdownAsync` 在 `Idle` 且 Exit 已认领释放时只认领同一释放任务并重放结论。Exit 兜底直接释放与在途等待统一改用 `DispatcherSynchronousWait.Wait`：释放实现经 `Dispatcher.InvokeAsync` 回到 UI 时不再与阻塞的 Exit 互等到预算耗尽。二次关窗期限到期的分支改为先提交超时结论、标记放行并投递 `CloseShellSafely`，最后才写诊断日志。`LegacyWhiteboardPluginHost` 的视图脱离把 `Content` 的读取与清空都派发到控件所属 Dispatcher（同线程直接执行，跨线程 `InvokeAsync(ApplicationIdle)`，Dispatcher 拆除时跳过整个 UI 分支），后台线程释放不再触发跨线程访问，停插件、释放句柄与 ALC 等非 UI 清理始终继续。探针新增 `exit-during-stop-failure` 场景（`StopAsync` 失败 + Dispatcher 亲和释放），进程级验证释放完成先于 `OnExit` 返回。

**Exit 直接释放的对外结论、退出路径日志与收尾拆除感知（2026-12-04，第三十轮）。** 上一轮让 Exit 直接认领释放，但等待方仍挂在共享释放任务上：释放超时后只有状态与结论落定，任务本身可能永远不结束，退出期间经消息泵重入的 `ShutdownAsync` 因此永久挂起。本轮把「实际释放任务」与「Exit 直接释放的对外结论」拆开：`DisposeOnExitBounded` 认领释放时创建 `_exitConclusion`，超时、失败或成功都在发布结论后完成该信号；`ShutdownAsync` 在 `Idle` 且 Exit 已置位时等待结论（`Task.WhenAny(释放任务, 结论)`），释放任务已完成时仍按原路径重放。直接释放路径补上与停机管线相同的重入保护：`DisposeHostOnProcessExit` 在释放期间设置 `_shutdownReentry`，释放实现重入 `ShutdownAsync` 立即抛 `InvalidOperationException`，不会等待自身。退出路径上的诊断日志（Exit 等待超时、直接释放超时/失败、在途停机失败）改经线程池投递：Exit 在 Dispatcher 线程同步执行，日志提供程序同步阻塞（文件/网络 IO）不得把进程退出无限拖住，日志延后写出或随进程终止丢失优先于退出悬挂。业务收尾的等待也收紧：`AwaitTeardownAsync` 在等待期间持续观察 `Shell.Dispatcher`，一旦开始/完成拆除（收尾续体不会再被推进）即按孤儿放弃等待并继续停止与释放，不再把整条管线挂在永远不会结束的收尾任务上；Dispatcher 存活时行为不变（Exit 泵消息推进续体，继续等待）。`LegacyWhiteboardPluginHost` 把视图句柄的 `DetachAsync`/`DisposeAsync` 也与 `Content` 一起派发到控件所属 Dispatcher（无法派发记为清理失败），`DisposeAsync` 在清理错误非空时抛异常——真实句柄改控件不再跨线程，失败也不再被报告成「尽力卸载完成」。

**Exit 阻塞期间按调用栈判定而非上下文标记、进程退出兜底与取消即失败（2026-12-04，第三十一轮）。** 之前 `HandleExitDuringStartup` 看到 `StartupActive` 为真就只登记清理、不做有界等待，依据是「回调在启动调用栈上」。实测 WPF 的 `Dispatcher.InvokeAsync`（以及 `Shutdown` 排入的 `DoShutdown`）会恢复入队时的执行上下文：启动期设置的 `AsyncLocal` 会随回调流进 Dispatcher 线程，即便回调并不在启动调用栈上，标记也为真——过早返回会让退出在清理完成前继续，而真正同步重入的那条路径反而得不到同等保障。本轮删除该分支：`HandleExitDuringStartup` 一律「登记共享清理 → 在有界预算内泵消息等待」。真正的启动调用栈重入（`Shutdown()` 在启动回调内同步执行）里，清理任务会等宿主启动任务结束，而启动任务正是等待方自身，泵消息不可能让它完成；为此新增 `AppDomain.ProcessExit` 兜底（`StartupExitSignal.FlushCleanupOnProcessExit`）：进程退出时若有未完成的共享清理，同步再等一次预算——此时 Dispatcher 已拆除，清理会走 1 秒 `UiStartupGrace` 后完成停止与释放，不再有启动续体可等。探针新增 `shutdown-during-startup-context` 场景（`Task.Run` + 未抑制 ExecutionContext 的 `InvokeAsync(Shutdown)`），进程级验证携带启动上下文时清理仍先于 `app-exit`。退出路径的两个日志点后移：`RunGracefulShutdownAsync` 的「协调停机开始」从 UI 同步段移入线程池工作任务，`RunForcedDisposeAsync` 强制重试分支先完成结论再写日志——日志提供程序同步阻塞时不得推迟停机管线与强制退出计时的启动。`DispatcherSynchronousWait` 的失败判定统一为 `ThrowIfFailed`：取消与失败一样抛 `AggregateException`，两条等待分支（泵消息、阻塞）语义一致，取消不再被当成「清理完成」。`LegacyWhiteboardPluginHost` 在挂接视图时把 `View` 引用读到本地字段（此后 `Content` 清洗也复用该副本），避免卸载/释放阶段再读取可能已被消费者改写的 `Content` 属性。

**期限计时改用线程池计时器、工厂期退出不启动宿主与门闩释放不依赖 Dispatcher（2026-12-04，第三十二轮）。** 三处「等待方自己也被卡住」的遗漏：其一，`DispatcherSynchronousWait` 用 Background 优先级的 `DispatcherTimer` 结束嵌套帧，而 Background 定时器只有在 Normal 及更高优先级队列为空时才会触发——持续重投递 Normal 工作的 Dispatcher 会让 `ForceExitTimeout` 与 Exit 等待预算都失去意义；本轮改为线程池 `System.Threading.Timer` 轮询任务完成状态与期限，到期后以 `DispatcherPriority.Send` 投递 `frame.Continue = false`，停止条件不再排在被占满的队列后面。其二，`HostFactory` 内部可能运行嵌套消息循环（如模态窗口），期间到达的 `Exit` 看到的宿主仍为 `null`，只发布未确认结论；工厂返回后启动路径如果照常启动宿主，退出后排回 Dispatcher 的启动续体被丢弃，ProcessExit 也没有共享清理任务可等——本轮在 `HostFactory()` 之后立即复核退出信号，命中则走启动失败清理（不启动宿主；从未启动的宿主 `StopAsync` 只通知生命周期，随后在线程池释放）。其三，`LegacyWhiteboardPluginHost.UnloadAsync` 在持有生命周期门闩期间等待 UI 亲和的停止与视图清理，Dispatcher 拆除会丢弃这些续体，门闩永不释放、后续 `DisposeAsync` 与 DI 释放一起挂死；本轮清理链全部 `ConfigureAwait(false)`，并新增 `AwaitUiOperationAsync` 拆除看门狗：等待期间发现 Dispatcher 已结束即记为清理失败、放弃等待（继续观察任务异常）并释放门闩，插件停止/释放同视图句柄一样派发回所属 Dispatcher，Dispatcher 已拆除时直接调用（仍受同一看门狗约束）。另外 `CoordinatedShutdown.HandleGracefulFailure` 改为先认领强制释放再写失败日志：日志提供程序同步阻塞时，实际工作任务不能因此迟迟不结束，否则退出兜底仍把它当清理所有者、既不接管也无人释放。

**Exit 已认领时的优雅失败释放、Legacy 卸载线程无关与门闩放弃观察（2026-12-04，第三十三轮）。** 三处「无人接管」与一处边界澄清。其一，`HandleGracefulFailure` 此前只在期限超时或强退已请求时发起尽力释放；但 `Application.Exit` 已认领退出时也没有其他接管者——Exit 只等待在途工作、不另起释放，优雅任务以失败结束而宿主未释放时，实际工作结束后就再没有人释放宿主。本轮把 `_processExitObserved` 已完成并入自动释放条件，并保持「先认领 `DisposeAfterFaultAsync` 再写失败日志」，退出期间日志提供程序阻塞不再是释放的阻碍；回归用例在失败日志仍被阻塞时断言容器已被释放。其二，`UnloadAsync` 不再在入口要求 UI Dispatcher 亲和：业务收尾已在线程池执行，要求调用线程必须是 UI 线程会让「退出/收尾期间卸载」只能靠消费者自己派发；插件的停止与释放、视图句柄的脱离与释放逐个经 `RunPluginOperationAsync` 派发回所属 Dispatcher，非 UI 清理（CTS、ALC）直接在调用线程完成，清理错误仍以异常暴露。其三，生命周期门闩的等待识别「加载被 Dispatcher 拆除放弃」：`LoadAsync` 登记 `_loadInProgress` 与所属 Dispatcher，`TryEnterLifecycleGateAsync` 在门闩被占用、加载仍在途且其 Dispatcher 已结束（`HasShutdownFinished`）时不再等待——该加载的提交点是最后一句、其后没有 await，被拆除后永远不会提交，持有门闩的加载也就不会释放它；此时 `LoadAsync` 抛「上一次加载已被拆除中断」，`UnloadAsync`/`DisposeAsync` 静默返回（没有已提交的状态需要清理），后续 DI 释放不再挂死。其四，嵌套帧等待是协作式上限：`DispatcherFrame` 无法抢占正在执行的 UI 回调，期限计时到时只能等回调返回后才结束帧；该边界以契约测试固化（同步阻塞的 UI 回调执行期间不返回，回调返回后等待结束），不宣称等待能在任意 UI 负载下精确到期。

**二次关闭快照、被中断加载的资源接管、加载回投与有界内联释放（2026-12-04，第三十四轮）。** 四处「状态已变但拿到的仍是旧结论」的缺口。其一，`OnShellClosing` 在 `Stopping`/`Disposing` 分支分两次读取状态与在途任务：后台恰在此刻完成释放把状态置为 `Completed` 时，第二次读取可能取到尚未创建的强制释放任务，「强制退出已请求」被置位却没有任何路径放行关窗，窗口再也关不掉；本轮在同一个 `_gate` 临界区内一次性判定状态与在途任务，`Completed` 直接放行（不启动强制计时），`Faulted` 或没有可等待任务时回退到故障释放后关闭。其二，加载被 Dispatcher 拆除中断时，此前只返回「无状态可清理」，但加载前半程已创建的插件、视图句柄、取消源与加载上下文无人接管；本轮登记待定加载资源，`UnloadAsync`/`DisposeAsync` 在门闩等待识别放弃后由 `ThrowIfAbandonedLoadUnclean` 接管——取消加载令牌、请求卸载 ALC 可跨线程执行，插件停止与视图清理属于 UI 亲和操作，无法确认完成时如实抛「未确认清理」并保留首次失败结论供后续重放。其三，门闩等待会让加载续体离开所属 Dispatcher，视图挂接与插件生命周期不得因此被判为跨线程调用：加载主体改为显式派发回控件所属 Dispatcher（`ApplicationIdle`）执行，派发失败包装为「加载开始前 Dispatcher 已拆除」。其四，Dispatcher 已拆除时的插件停止/释放改为在线程池内联执行并有界等待（5 秒）：超时如实记为清理失败并跳过后续插件释放，避免仍在运行的停止与释放并发操作插件状态。

**未启动宿主的引用切断（2026-12-04）。** Generic Host 只在 `StartAsync` 时实例化托管服务，`FrameworkHostedLifecycleService` 可能从未被创建。`PluginAwareHost` 清理时直接解析 `IModuleCatalog` 单例并清空模块目录，不依赖协调器的 `Dispose`；构建成功但从未启动的宿主同样能让插件模块可回收。

**Legacy 清理结论重放、门闩持有者接管与同步阶段有界等待（2026-12-05，第三十五轮）。** 四处「报告成功但实际未完成」的缺口。其一，卸载/释放的清理失败只存于局部变量：活动状态已清空，后续调用看到「没有可清理内容」就返回成功，一次失败被下一次调用静默覆盖；本轮把结论保存在 `_unconfirmedCleanupFailure`，`UnloadAsync`/`DisposeAsync` 在 `!IsLoaded` 时重放同一异常（同一实例），只有新插件完整提交状态（`CommitActiveState`）才清除。其二，门闩放弃判断此前只看「有加载在途」（`_loadInProgress` + 等待方自己看到的 Dispatcher），卸载正持有门闩执行清理、另有加载排队时，等待方也可能放弃并绕过仍在运行的清理；本轮改为登记门闩持有者（`_gateHolder`/`_gateHolderDispatcher`，`_gateStateLock` 保护），只有持有者为「加载」且其 Dispatcher 已结束、或中断接管已经发生时才放弃。接管是原子的：`ThrowIfAbandonedLoadUnclean` 在锁内认领唯一一次接管（`_abandonedLoadTakenOver`），并发等待方共享同一次清理与同一结论，后续调用重放。其三，Dispatcher 已拆除分支的五秒上限此前只约束 `await`，插件在返回 `Task` 前同步阻塞时上限不生效，调用线程会被拖到插件自己返回；本轮把调用本身放入线程池任务（`Task.Run(operation)`），上限覆盖同步阶段，超时同样记为清理失败并跳过后续释放。其四，`DispatcherSynchronousWait` 分开读取「是否完成」与「失败/取消」：期限为零的分支先抛错再按 `IsCompleted` 返回，泵消息分支在帧结束后同样两读，任务恰在读取间失败/取消时会被当成成功；本轮统一为单次终态读取 `IsCompletedSuccessfully`（先确认完成，再观察失败/取消），两条分支语义一致。新增用例：「卸载失败后释放重放同一异常」「卸载持门闩时排队的释放等待清理完成且不重复执行」「返回 `Task` 前同步阻塞的停止被五秒上限截断且跳过插件释放」（夹具新增 `StopBlocking` 阶段）。

**Legacy 接管结论共享、回滚交接与短退出额度宽限（2026-12-05，第三十六轮）。** 三处「并发与时序窗口里给出了不该有的结论」。其一，中断加载的接管此前是布尔标记加首个调用者执行清理：清理在途时到达的第二个卸载/释放看到「已认领」就直接当作成功返回，失败被吞掉；本轮改为在锁内认领唯一共享清理任务（`_abandonedLoadCleanup`），并发等待方等待同一次清理、拿到同一异常实例，清理本身放到线程池执行——取消回调与 ALC 卸载可能耗时，不得在持有状态锁时执行。其二，加载失败回滚与中断接管可能清理同一批资源：回滚进入 `catch` 时在锁内登记回滚信号（`_loadRollbackCleanup`）并一次性收走待定资源，接管路径发现回滚已登记就等它结束再判定结论，不再重复取消/卸载；回滚清理未确认时先保存 `_unconfirmedCleanupFailure`，由接管路径原样返回（`ThrowIfAbandonedLoadUncleanAsync`）。其三，退出触发的启动清理此前固定使用 1 秒 `UiStartupGrace` 等待孤儿 UI 启动任务：`ForceExitTimeout` 短于宽限时宽限会吃掉全部退出额度，`StopAsync`/`DisposeAsync` 甚至来不及开始；本轮由 `StartupOrphanGrace` 按退出预算收缩宽限（预算低于默认宽限时取一半），剩余额度留给停止与释放；启动失败路径的固定宽限不变。新增用例：「并发接管等同一清理、拿同一异常实例」「回滚在途时拆除 Dispatcher 并并发释放，不重复停止或卸载」（夹具新增 `StartFailureGatedStop` 阶段）「短退出预算下清理在宽限收缩后完成且结论为成功」。

**回滚信号绑定单次加载、宽限始终占预算一半（2026-12-05，第三十七轮）。** 两处「结论归属与时序」的缺口。其一，回滚信号此前只在成功提交时清除：首次加载失败但回滚成功，第二次加载被拆除中断时，接管取走第二次的待定资源，却看到第一次（已完成）的回滚信号而直接返回其结论（通常为成功）——第二次加载的取消源与 ALC 未被清理却报告成功；本轮把信号绑定到发起它的那一次加载：`_loadRollbackCleanup` 改为携带清理结论的任务（`Task<InvalidOperationException?>`），回滚结束时在锁内按引用清除，接管拿到的永远是本次加载（或在途回滚）的结论；同时补一个空状态分支——没有可接管资源时返回已记录的清理失败，不把「无资源可清理」当成成功。其二，回滚先完成信号、后记录失败：接管可能在两者之间读到 `null`，且成功结论会被共享接管任务缓存；本轮改为先记录结论、再由信号携带同一异常实例返回，顺序不再可能颠倒。其三，孤儿宽限此前在预算恰好等于默认宽限时返回完整 1 秒，加上轮询延迟会耗尽 `ProcessExit` 兜底预算；本轮宽限始终取 `min(默认宽限, 预算/2)`。新增用例：「首次回滚成功后重试加载被中断仍报告未确认清理」（复用夹具阶段切换）「1 秒预算下清理在 900ms 内完成且结论成功」；进程级探针不覆盖该边界——1 秒处新旧行为只差一个轮询间隔，进程级断言会依赖竞态，确定性由单测保证。

**启动孤儿有界放弃、清理所有权单次认领与加载轮次绑定（2026-12-05，第三十八轮）。** 三处「所有权与时序」的缺口。其一，Dispatcher 拆除后的启动清理此前只放弃 UI 亲和的孤儿，mandatory 分区（如宿主启动）无条件续等：宿主启动永远不返回时退出预算被耗尽，`StopAsync`/`DisposeAsync` 一次都没开始；本轮 Dispatcher 拆除且 UI 宽限到期后对所有启动分区一并放弃（`AbandonOrphanedStartupWork`），并取消启动侧 `CancellationTokenSource`——该令牌同时传给 `host.StartModularHostAsync`，仍在推进的启动因此可被协作式中止；已完成任务仍整体等待，只有未完成的孤儿被放弃并观察其异常。其二，协调器发布与退出兜底可能同时认为自己是清理所有者：自定义 `ILoggerFactory` 的 `CreateLogger` 可能在解析日志时泵消息并重入退出请求，`ApplicationStartupGate.TryRegister` 又忽略 `TrySetResult` 失败继续返回成功——退出兜底已认领清理后，启动路径仍发布协调器并把清理交叠到两条路径；本轮引入清理所有权 CAS（`NoOwner`/`CoordinatorOwner`/`ExitFallbackOwner`）：`TryRegister` 与 `TryClaimExitFallback` 只有一方能认领成功，日志与协调器构造移到最后一次退出检查之前（检查之后只做订阅与认领、不再运行自定义代码），认领失败时启动路径按启动失败清理并抛出 `OperationCanceledException`。其三，Legacy 中断接管可能偷走下一轮加载的资源：接管只按「有中断记录」判断，新的加载已登记待定资源但尚未提交时，卸载/释放会把新一轮的取消源与 ALC 当成上一轮残留清理；本轮引入 `LoadRound` 身份并绑定门闩持有者，`EnterLifecycleGateAsync` 在同一临界区内完成「观察中断轮次 + 认领接管」，被更新轮次取代的记录返回 `null`，`LoadAsync` 重新等待而不是误报终态。新增用例：「永不完成的 mandatory 启动在宽限后被放弃、清理仍完成」「退出兜底认领后协调器注册被拒」「协调器注册后退出兜底认领被拒」「结论已发布时注册被拒」「构造协调器期间重入退出只清理一次且不发布协调器」。

**取消回调异步化、同步停止失败不跳过释放与回滚诊断保留（2026-12-05，第三十九轮）。** 三处「清理被不该等待的东西挡住、或诊断被丢弃」的缺口。其一，孤儿放弃时在清理任务里同步调用 `CancellationTokenSource.Cancel()`：启动服务可以登记同步阻塞的取消回调（例如等待只有 `StopAsync` 才会发出的信号），`Cancel()` 不返回，`StopAsync`/`DisposeAsync` 就永远开始不了——外部退出等待可以超时，但宿主到进程结束都没尝试清理；本轮改用 `CancelAsync()`：回调投递到线程池、调用立即返回，回调异常经返回任务观察（`OnlyOnFaulted` 续体读取 `Exception`），清理不再被回调阻塞。其二，Legacy 插件操作在所属 Dispatcher 上同步抛错（插件在返回 `Task` 前失败）后返回 `false`，调用方按「停止可能仍在运行」跳过插件释放——但同步抛错意味着没有拿到在途任务、操作已经结束，跳过释放与并发清理无关；本轮把该分支改为「记录失败、按已确认结束返回」，`false` 只保留给「已派发但随 Dispatcher 拆除无法确认完成」。其三，加载回滚收集的清理错误只用于判定「有失败」，记录的结论与 `CreateLifecycleException` 都拿不到具体失败：停止、视图清理与 ALC 卸载的差异全部丢失；本轮把回滚错误作为 `AggregateException` 附在记录的结论内部，并传给 `CreateLifecycleException` 写诊断，对外消息保持通用。

状态机不持有锁等待异步工作；所有等待发生在宿主生命周期调用内，状态标记只做无阻塞迁移。启动与卸载的互斥沿用 Generic Host 顺序，本阶段不新增保证。

## 6. 失败语义

| 失败点 | 处理 | 状态结果 |
| --- | --- | --- |
| 清单、依赖、入口、程序集解析 | 记录 `PluginLoadFailure`，不产生句柄 | 不进状态机 |
| 模块 `ConfigureServices` 失败导致 `Build` 失败 | `BuildModularHost` 兜底 `Dispose` 已装载句柄 | `Loaded -> Disposed -> Unloaded` |
| `Build` 成功、取 `ILoggerFactory`/写失败日志抛异常 | 已按 PR2 接入：进入 `BuildModularHost` 兜底路径，先释放 Host 与插件容器、再卸载 ALC（顺序受测） | `Loaded -> Disposed -> Unloaded`，且顺序受测 |
| 生命周期订阅挂接中途失败（组件事件属性设置抛异常） | 回滚已挂接订阅，再走启动失败回滚；宿主与插件组件都不再收到后续状态回调 | 被接受句柄 `Faulted`，Dispose 后 `Unloaded` |
| 模块 `Initialize` 失败 | 失败模块未加入回滚列表；宿主对已初始化模块反向 `Stop`，保留原始异常上抛 | 被接受句柄 `Faulted`，Dispose 后 `Unloaded` |
| `StartupTask` 失败 | 回滚全部已初始化模块（含未执行 `Start` 的模块），保留原始异常 | 被接受句柄 `Faulted`（`StartupResult=Failed(StartupTask, 类型)`），Dispose 后 `Unloaded` |
| 模块 `Start` 失败 | 回滚全部已初始化模块（含未 `Start` 者），保留原始异常 | 被接受句柄 `Faulted`（`StartupResult=Failed(Start, 类型)`），Dispose 后 `Unloaded` |
| 回滚过程中 `Stop` 失败 | 只记 warning，继续回滚，保留原始启动异常 | 同 `Initialize` 失败行 |
| 其他 `IHostedService` 的 `StartAsync` 失败 | 内部阶段结果不是 `Failed`；已核对 .NET 11 源码：Host 失败分支只记录并重抛，不调用 `StopAsync`，已启动同伴服务不会被停止；包装器记录 `HostStartFailure` 并退订生命周期订阅 | 不标记 `Faulted`/`Stopped`，阶段保持 `Loaded`，`StartupResult` 保持 `Pending`，记 `HostStartFailure` |
| 正常停止中模块 `StopAsync` 失败 | 记录后继续，结束聚合为 `AggregateException` 上抛 | 先 `Stopped(Failed)`，再 `Disposed`、`Unloaded` |
| 宿主/DI 释放抛异常 | `finally` 中仍释放插件资源；单一清理所有者广播结果 | `Disposed` + `CleanupOutcome=Failed`，原异常上抛 |
| 插件服务容器构建中途失败 | `ValidateOnBuild` 在宿主构建阶段暴露缺失依赖；已构建容器在宿主存活时逆序释放，根 DI 不先于容器释放；原异常独立上抛，清理也失败时聚合 | `Loaded -> Disposed -> Unloaded` |
| 插件容器释放失败 | 记 `plugin.runtime.services-dispose-failed`，继续根 DI 清理与 ALC 卸载；装配回滚阶段释放的失败留存在句柄上 | `CleanupOutcome=Failed`（含回滚阶段失败），原异常上抛；与卸载异常同时出现时聚合 |
| 同步释放路径包含仅实现 `IAsyncDisposable` 的插件服务 | 容器同步 `Dispose` 转异步语义，异步服务与后续同步服务都完成释放，不中断；WPF 优雅停机与二次关闭端到端等待 `DisposeAsync`，`Application.Exit` 有界等待 | `CleanupOutcome=Success` |
| 二次关闭时宿主释放仍在进行 | `Disposing` 期间重复关闭继续取消窗口关闭；`Completed` 只在异步释放返回（成功或失败）后置位 | 释放结束后窗口才真正关闭 |
| 二次关闭时优雅停机在途未返回（`Stopping`） | 不重复调用释放；计时未到时再次关闭保持取消；超过 `ForceExitTimeout` 放行关窗，在途任务转后台继续并保留失败观察 | 窗口在上限后关闭，释放只执行一次 |
| `Application.Exit` 发生在在途停机期间 | 兜底识别释放所有权（`Stopping`/`Disposing`），只做有界等待、不另起释放；强制关窗已放行时不再追加等待 | 不出现停止与释放并发；总退出时长不因兜底翻倍 |
| 可控退出遇到强制释放超时或失败 | 共享任务以异常结束，`ShutdownAsync` 向调用方抛出（不再返回成功）；关窗路径吞掉并继续关闭；`Completed` 状态重放同一结论 | 调用方据此得知清理未完成 |
| 优雅释放失败后再次关闭 | `_hostDisposed` 保持 false（只在成功后置位），强制路径重试释放；失败不会被当成已释放 | 释放实际执行两次；重试返回不改变首次失败结论，`ShutdownAsync` 仍抛出 |
| 二次关闭计时中在途停机先失败 | 在剩余额度内尝试一次强制释放后再放行关窗，不停机失败直接跳过清理 | 窗口在剩余额度内关闭，释放被尝试 |
| 释放失败后对同一宿主重试返回 | 默认 DI 在首个服务抛错后不再遍历，重试可能只是空操作；保留首次失败作为清理结论，只把重试当尽力清理 | 结论仍为 `CleanupOutcome=Failed` |
| `Application.Exit` 同步等待额度超过上限 | 等待额度按 `ExitDisposeTimeout` 截断（`Task.Wait(TimeSpan)` 上限仅 `int.MaxValue` 毫秒） | 不抛 `ArgumentOutOfRangeException`，有界退出 |
| `IAsyncDisposable` 宿主（Generic Host/插件宿主）释放首次挂起前同步阻塞 | 所有宿主释放都经线程池执行；释放实现不得依赖 UI 线程亲和 | Dispatcher 保持可派发二次关闭，计时正常启动 |
| 二次关闭的期限先到、`ShutdownAsync` 正在等待同一停机 | 超时结论发布到共享完成信号，状态保持 `Stopping`；在途任务仍独占清理，不另起释放 | 等待方收到 `TimeoutException`，Exit 兜底仍不重复释放 |
| 停机/释放回调内重入 `ShutdownAsync` | 抛出 `InvalidOperationException`，不静默返回成功 | 调用方不会在宿主停止前被误放行 |
| 模块回调（`GetDescriptor`/`ConfigureServices`）内重入 `BuildModularHost` | 构建入口在拥有清理责任的 `try` 之前拒绝，避免外层清理释放内层宿主正在使用的插件状态 | 不进状态机（装配失败） |
| 首次关闭遇同步阻塞的 `IDisposable` 宿主 | 同步释放移到线程池执行，Dispatcher 保持可派发二次关闭，强制退出计时正常启动 | 窗口在时限后关闭，UI 不冻结 |
| `Application.Exit` 发生在强制退出计时未到期时 | 按剩余时限等待在途任务（不另起释放）；到期后才跳过等待 | 总退出时长不超过一次强制窗口 |
| 可控退出重复调用（强制释放已超时） | `Completed` 状态重放保存的失败结论 | 每次调用都抛出，不出现假成功 |
| 强制退出时释放挂起 | 释放移出 UI 线程执行（同步阻塞不拖住计时与关窗）；等待上限 `ForceExitTimeout`（默认 10s），超时记录告警并跳过剩余等待；超时后的释放失败仍被观察，Exit 兜底不再重复释放 | 窗口在超时后关闭，进程退出 |
| 停机期间日志提供程序抛异常 | 日志经安全封装，异常被吞掉；状态迁移与共享任务完成不受影响 | `CleanupOutcome` 按释放结果判定，不因日志改变 |
| 后台线程调用可控退出 | 先调度到 UI Dispatcher 再推进停机；业务收尾与停止、释放在线程池执行（线程契约见 `WpfApplicationLifecycleOptions`） | 返回时释放已完成（或达到强制上限） |
| 可控退出期间已有在途停机 | `ShutdownAsync` 等待同一次停机；优雅阶段失败时等待同一份强制释放结论（原始异常只作诊断） | 返回时释放已完成（或达到强制上限） |
| `Application.Exit` 兜底释放失败或超时 | 只记录日志（失败）或告警（超时），不向退出回调上抛；进程继续退出 | 资源由进程终止回收 |
| 插件配置回调重入并终结或装配 builder | 配置回调返回后再次 `EnsureUsable`：失效或已装配的 builder 立即拒绝，不再登记新插件 | 不进状态机（装配失败） |
| 插件配置回调内直接 `Build()`（服务集合已冻结） | 回调返回后检测 `Services.IsReadOnly`，拒绝装载插件——此时新句柄没有宿主负责释放 | 不进状态机（装配失败） |
| 宿主模块在 `ConfigureServices` 内装载插件（装配进行中） | 排序后、调用模块代码前进入「装配中」状态，`EnsureUsable` 拒绝新增模块/插件——本轮快照已固定，外层构建已判定无插件状态 | 不进状态机（装配失败），纯宿主排序失败仍可重试 |
| 模块 `GetDescriptor`（`IModuleDescriptorProvider`）内装载插件 | 「装配中」覆盖读取描述、排序与配置的整个阶段 | 不进状态机（装配失败），排序失败仍可重试 |
| 宿主构建成功但从未启动即释放 | `PluginAwareHost` 直接清空模块目录（不依赖从未创建的框架协调器），再逆序释放插件容器与 ALC | `Loaded -> Disposed -> Unloaded` |
| 依赖排序失败（含插件模块缺依赖/成环） | 插件句柄随本次构建失败释放；暂存模块被丢弃并禁止复用该 builder（`ModuleRegistry.Discard`/`EnsureUsable`），再次装载插件在发现前被拒绝；纯宿主模块的排序失败仍可重试 | 不进状态机（装配失败），保留 builder 时插件模块可回收 |
| `Unload()` 后仍有强引用 | 记录 `PluginResidualReference`，包含插件 ID 与句柄存活时长 | 保持 `Unloaded` |
| 启动尚未完成时请求可控退出 | 等待 `ApplicationStartupGate`：协调器注册后接管停机；启动失败则启动路径完成清理后直接返回；启动回调内部等待被显式拒绝 | 不把「启动尚未完成」报告成清理完成，也不重复清理 |
| 优雅阶段失败后等待方与后续调用 | 所有等待方统一以强制释放结论为准：成功即停机完成，原始异常仅记录日志与超时异常 `Data` | 同一次停机不给出两种结论 |
| 启动失败回滚遇同步阻塞的模块 `StopAsync` | 回滚的停止与释放都在线程池执行，Dispatcher 保持可派发失败提示与退出 | UI 不冻结，清理仍完成 |
| 插件构造函数在发现阶段重入构建同一 builder | 发现返回后、登记插件状态前复查 builder；已失效/已装配时先释放本轮运行时（上一轮已装载句柄随 `StartupPluginRuntime.Dispose` 卸载）再上抛 | 不进状态机（装配失败），无「已登记但无宿主释放」的句柄 |
| 强制关窗期限已发布后，在途停机迟到失败 | 窗口已放行、无其他接管者；在途任务在停止确认失败后发起一次尽力释放，超时结论保留不被改写 | 宿主尽力完成 `Disposed/Unloaded`；`ShutdownAsync` 重放 `TimeoutException` |
| 释放回调经 Dispatcher 请求关闭 Shell | 关闭处理器识别重入标记：取消该次关闭、不启动强制退出计时；正常停机完成后由清理路径关闭窗口 | 窗口在释放完成后关闭，不提前进入强制退出 |
| 启动失败后宿主释放失败 | 释放异常随启动门闩发布，等待中的 `ShutdownAsync` 抛出；启动失败路径不再一律报告清理完成 | 调用方可区分「已释放」与「释放失败」 |
| 启动失败路径的生命周期日志抛异常 | 日志经安全封装；门闩在 `finally` 中发布，清理不被跳过 | 等待中的退出请求不会悬挂 |
| 优雅失败与强制关窗期限交错 | 状态转换与在途结论在同一临界区完成；期限发布方要么先发布超时、要么看到 `Faulted` | 不出现窗口已放行而等待方收不到结论 |
| 用户已请求强退后优雅停机失败 | 停止已确认结束，在途任务按强制退出剩余额度立即发起一次尽力释放，与关窗共用截止时间 | 宿主不会因无人接管而漏释放 |
| `Application.Exit` 等待的在途停机以失败结束 | 任务结束后仍未释放时，Exit 兜底按有界预算接管一次释放；已有释放尝试则不并发 | 宿主得到一次释放机会，不与停止并发 |
| 多个入口同时认领宿主释放（Exit 与强制停机） | 单一共享释放任务：在途期间所有入口返回同一任务，只有上次尝试失败结束后强制路径才可重试 | 同一宿主只被释放一次 |
| 启动失败路径解析日志器失败 | `GetLogger` 捕获所有异常回退 `NullLogger`，清理与门闩发布不依赖日志路径 | 宿主仍被停止与释放 |
| Exit 阻塞 Dispatcher 时宿主启动仍等 Dispatcher 续体 | 同步等待在存活 Dispatcher 线程上泵消息（嵌套帧 + 25ms 轮询），启动续体与 UI 收尾在 Exit 返回前完成；线程池调用方与已关闭 Dispatcher 仍阻塞等待 | 清理在 Exit 额度内完成，不再等满额度放弃 |
| Exit 跳过 legacy 插件卸载后 DI 释放 | `LegacyWhiteboardPluginHost.DisposeAsync` 尽力卸载：等生命周期门闩后完成停插件、释放视图句柄与 ALC，不抛「未先 UnloadAsync」 | 宿主释放不再因跳过卸载而失败，停机结论不受波及 |
| Exit 等待在途停机超时、Exit 兜底直接释放超时/失败、强制释放超时/失败 | 结论（超时或失败）在锁内发布后再写日志 | 阻塞日志不推迟等待方观察到同一结论 |
| Dispatcher 已结束后后台调用可控退出 | 调度被取消时直接在调用线程推进停机，重放已发布的结论 | 收到同一次停机的结论，而非调度取消 |
| `Application.Exit` 开始时业务收尾仍在途（UI 亲和） | 不因 Exit 放弃收尾：同步等待泵消息推进排队的 UI 续体；只有 Dispatcher 开始/完成拆除时按孤儿放弃（继续观察异常） | 收尾与启动不会与宿主停止/释放并发；Exit 超时只结束等待，不宣称已交出清理 |
| Exit 期间消息泵重入关窗/停机请求 | `_processExitObserved` 已置位时 `OnShellClosing` 直接放行关闭；`ShutdownAsync` 在 `Idle` 只认领 Exit 的同一释放任务并重放结论 | 不会在正被释放的宿主上重跑 `BeforeHostStopAsync`/`StopAsync` |
| Exit 兜底直接释放或等待在途停机的释放实现依赖 Dispatcher | 统一改用 `DispatcherSynchronousWait`（存活 Dispatcher 线程泵消息，线程池调用方阻塞） | 释放完成先于 Exit 返回，不出现互等到预算耗尽 |
| 二次关窗期限到期 | 先发布超时结论、标记放行并投递关窗，再写告警日志 | 阻塞日志不推迟窗口关闭与等待方结论 |
| 后台线程释放 Legacy 宿主（Dispatcher 存活） | `Content` 的读取与清空经 `InvokeAsync(ApplicationIdle)` 派发到控件所属 Dispatcher；Dispatcher 拆除时跳过 UI 分支 | 不再跨线程访问控件，停插件/句柄/ALC 等非 UI 清理始终继续 |
| Shell 启动期间不可取消退出（Dispatcher 存活、启动未落定） | 启动分区继续等待：Exit 同步等待泵消息推进 Shell 工厂续体，启动看到退出请求后转入清理；仅 Dispatcher 拆除后才按孤儿放弃 | 清理发生在 Exit 返回前，且不与仍在推进的启动/收尾并发 |
| 停机结论发布与日志顺序 | 状态与结论在同一临界区提交后才解除等待方，日志随后 | 日志提供程序阻塞不推迟等待方在退出前后观察到结论 |
| Exit 直接释放超时、退出期间重入 `ShutdownAsync` | 直接释放的释放任务可能永远不结束；等待方改挂 `_exitConclusion`（超时/失败/成功均在锁内提交） | 早到与晚到的等待方都得到可重放的同一 `TimeoutException`，不永久挂起 |
| 释放实现重入 `ShutdownAsync`（Exit 直接释放期间） | `DisposeHostOnProcessExit` 设置 `_shutdownReentry`，重入立即抛出 | 不会等待自身把退出路径挂死 |
| Exit 路径上的诊断日志 | 日志经线程池投递，不落在同步退出阶段 | 日志提供程序阻塞不推迟 Exit 返回（日志可能随进程终止丢失） |
| 业务收尾已开始后 Dispatcher 拆除 | `AwaitTeardownAsync` 等待期间持续观察拆除，拆除即放弃等待（继续观察异常）并继续停止与释放 | 停机管线不会挂在永远结束不了的收尾任务上 |
| 后台线程释放 Legacy 宿主 | 视图句柄 `DetachAsync`/`DisposeAsync` 与 `Content` 一样派发到控件 Dispatcher；无法派发记为清理失败 | 不再跨线程修改控件；`DisposeAsync` 以异常暴露无法完成的清理，不报告成功 |
| Exit 回调携带启动期执行上下文（不在启动调用栈上） | 不按 `StartupActive` 跳过等待：一律登记共享清理并在有界预算内泵消息等待；上下文只说明来源，不说明调用栈位置 | 清理在 Exit 返回前完成，不因残留上下文提前返回 |
| 启动回调内同步重入 `Application.Shutdown()`（真正在启动栈上） | 泵消息无法让等待方自身的启动任务结束；由 `AppDomain.ProcessExit` 兜底对未完成的共享清理再等一次预算 | Stop/Dispose 仍有最后一次机会；Dispatcher 已拆除时按 `UiStartupGrace` 后完成 |
| 同步等待的任务被取消 | `DispatcherSynchronousWait.ThrowIfFailed` 对取消与失败一致抛 `AggregateException`，泵消息与阻塞两条分支语义相同 | 调用方不会把取消当作「清理已完成」发布成功结论 |
| 首次关闭时「协调停机开始」日志阻塞 | 日志从 UI 同步段移入线程池工作任务；结论先于日志发布的分支保持 | 第二次关闭可以进入，强制退出计时正常启动 |
| 强制重试释放以首次失败结束后再写日志 | 先在锁内完成结论（`TrySetException` + `RecordShutdownResult`）再写告警 | 阻塞日志不推迟等待方与强退计时 |
| 同步等待期间 Normal 优先级工作持续重投递 | 停止嵌套帧的计时器运行在线程池，到期后以 `DispatcherPriority.Send` 投递 `frame.Continue = false`；停止条件不再依赖 Background 定时器被调度 | 等待按期限返回，退出/强制关窗预算不被 Normal 队列饿死 |
| `HostFactory` 内已收到退出请求 | 工厂返回后立即复核退出信号并按启动失败清理：不启动宿主，停止（未启动宿主只通知生命周期）与释放在线程池共享任务上完成 | 宿主不会在退出后继续启动；ProcessExit 有共享清理任务可等 |
| 生命周期门闩占用期间 Dispatcher 完成拆除 | 清理链全部 `ConfigureAwait(false)`；UI 亲和操作的等待由 `AwaitUiOperationAsync` 按 25ms 观察拆除，拆除即记清理失败、放弃等待并继续非 UI 清理 | 门闩必定释放，后续 `DisposeAsync`/DI 释放不再挂起；未完成的清理以异常暴露 |
| 优雅停机失败时 `Application.Exit` 已认领退出 | `HandleGracefulFailure` 在期限超时、强退请求之外也识别 `_processExitObserved` 已完成：Exit 只等在途工作、不另起释放，无人接管时宿主永不释放；命中即在写日志前认领一次尽力释放 | 失败日志阻塞不推迟释放，进程退出时宿主得到一次释放 |
| 后台完成释放的同时收到二次关闭 | 状态与在途任务在同一 `_gate` 临界区内读取：`Completed` 直接放行、不启动强制计时；`Stopping` 取优雅任务、`Disposing` 取强制释放任务；两者都为空或 `Faulted` 时回退故障释放后关闭 | 不出现「强制退出已请求但无人放行关窗」的窗口死锁 |
| 加载被 Dispatcher 拆除中断后卸载/释放 | `_pendingPlugin`/`_pendingViewHandle`/`_pendingCancellation`/`_pendingLoadContext` 由释放路径接管：取消加载令牌、请求卸载 ALC 跨线程执行；插件停止与视图清理无法确认完成时抛「未确认清理」，首次失败结论保存重放 | 不再把「加载中资源无人清理」报告成卸载成功 |
| 加载在门闩等待后不再持有 Dispatcher 访问 | 加载主体显式派发回控件所属 Dispatcher（`ApplicationIdle`）执行；派发失败包装为「加载开始前 Dispatcher 已拆除」 | 不再把同线程发起的加载误判为跨线程调用 |
| Dispatcher 已拆除时的插件停止/释放 | 在线程池内联执行并有界等待 5 秒；超时记为清理失败、继续观察任务异常，并跳过后续插件释放 | 不把等待超时当资源已交出，也不让仍在运行的停止与释放并发 |
| 加载中断后宿主再次被卸载或释放（重复调用） | 首次「未确认清理」结论保存在 `_unconfirmedCleanupFailure` 并在后续调用重放（同一异常实例）；接管在锁内只发生一次，待定资源在首次接管时已清空，并发等待方共享同一次清理与结论 | 失败不会被下一次调用静默覆盖，也不会重复卸载 ALC 或重复取消 |
| 卸载/释放清理未确认后再次调用（活动状态已清空） | `IsLoaded` 为假时重放上一次清理失败；只有新插件完整提交状态（`CommitActiveState`）才清除 | 不再把「没有活动状态」当成清理成功 |
| 卸载持有门闩执行清理时另一调用者等待 | 门闩等待按持有者判断（`Load` + 其 Dispatcher 已结束，或中断接管已发生）；卸载持有期间等待方继续等待，不绕过仍在运行的清理 | 等待方在清理完成后拿到同一结论，不重复执行停止/释放 |
| 卸载 legacy 宿主时调用线程不在 UI Dispatcher 上 | `UnloadAsync` 不再要求入口线程亲和：插件停止/释放与视图句柄的脱离/释放逐个经 `RunPluginOperationAsync` 派发回所属 Dispatcher，非 UI 清理直接在调用线程执行 | 线程池上的业务收尾可驱动卸载；挂起中的异步加载仍在所属 Dispatcher 上完成清理 |
| 加载被 WPF Dispatcher 拆除中断后门闩永不释放 | 门闩等待按持有者判断：持有者为加载且其 Dispatcher 已结束（提交点是最后一句、没有后续 await）即认定加载被放弃；`LoadAsync` 抛「上一次加载已被拆除中断」，`UnloadAsync`/`DisposeAsync` 转入接管/重放 | 不等待永不提交的加载，DI 释放不再挂起；没有已提交状态被静默丢弃 |
| Dispatcher 已拆除且插件在返回 `Task` 前同步阻塞 | 调用本身放入线程池任务，五秒上限覆盖同步阶段；超时记清理失败并跳过后续插件释放 | 调用线程不被插件拖住，等待上限对同步阶段同样生效 |
| 同步等待在期限到达的瞬间任务恰好失败或取消 | `DispatcherSynchronousWait` 单次终态读取：先确认完成，再观察失败/取消；期限为零与泵消息分支共用 | 不把失败/取消当成成功，也不把已完成的失败当成仍在运行 |
| 期限到达时 UI 线程正在执行同步回调 | 嵌套帧只能在同一 Dispatcher 的可派发点结束，正在执行的 UI 回调不会被抢占；等待在回调返回后才结束（协作式上限，契约测试固化） | 等待最多超出一个正在运行的 UI 回调时长，仍会返回而非无限等待 |
| 中断接管的清理在途时并发卸载/释放到达 | 接管在锁内认领唯一的共享清理任务（线程池执行），等待方等待同一次清理并拿到同一失败实例 | 不提前返回成功，失败不被吞掉 |
| 加载失败回滚与中断接管同时存在 | 回滚在 `catch` 入口于锁内登记完成信号并收走待定资源；接管发现回滚已登记就等其结束再判定，不重复取消/卸载 | 同一批资源只被取消与卸载一次，结论由回滚的清理结果给出 |
| `ForceExitTimeout` 短于 `UiStartupGrace` | 退出触发的启动清理按预算收缩孤儿宽限（始终取 `min(默认宽限, 预算/2)`），剩余额度留给停止与释放 | 宿主在退出额度内得到 Stop/Dispose，不被孤儿等待吃光预算 |
| 首次加载回滚成功后，重试加载被 Dispatcher 拆除中断 | 回滚信号绑定单次加载并携带结论（`Task<InvalidOperationException?>`），回滚结束在锁内按引用清除；接管拿到的只能是本次加载或在途回滚的结论 | 重试加载的取消源与 ALC 仍被接管清理，不因上一次回滚成功而误报成功 |
| 回滚收走了待定资源后接管才到达（无可清理资源） | 空状态分支返回已记录的清理失败（没有记录才视为成功），不把「无资源可清理」当成成功 | 结论与此前回滚一致，不会被空接管覆盖 |
| 回滚清理失败与接管等待交错 | 先记录 `_unconfirmedCleanupFailure`，再完成回滚信号，信号携带同一异常实例 | 接管不会读到「已完成但无结论」的中间态 |
| Dispatcher 拆除后 mandatory 启动任务永不完成 | UI 宽限到期后所有启动分区一并放弃（`AbandonOrphanedStartupWork`）并取消启动令牌；已完成的照常整体等待 | Stop/Dispose 仍在退出额度内开始，不被永不返回的宿主启动吃光预算 |
| 自定义日志工厂在协调器构造期间重入退出请求 | 日志与协调器构造移到最后一次退出检查之前；检查之后只做订阅与门闩认领 | 重入的退出兜底只会看到「协调器尚未发布」，不会与已发布协调器双重清理 |
| 退出兜底与协调器注册同时认领清理 | `ApplicationStartupGate` 清理所有权 CAS（`NoOwner`/`CoordinatorOwner`/`ExitFallbackOwner`）只有一方成功；注册失败时启动路径按启动失败清理 | 两条清理路径互斥，不会同时停止/释放同一宿主 |
| 中断接管到达时新的加载已登记待定资源 | `LoadRound` 身份绑定门闩持有者，门闩等待在同一临界区内观察中断轮次并认领接管；被取代的轮次不认领 | 新一轮加载的资源不会被上一轮的接管误清理；`LoadAsync` 重新等待而非误报终态 |
| 启动令牌上的取消回调同步阻塞 | 孤儿放弃改用 `CancelAsync()`：回调投递到线程池、调用立即返回，回调异常经返回任务观察 | 停止与释放不被取消回调挡在退出预算之外 |
| 插件操作在所属 Dispatcher 上同步抛错 | 记录失败并按「已确认结束」返回；`false` 只保留给派发后随 Dispatcher 拆除无法确认完成的情形 | 回滚仍尝试释放插件；跳过释放只用于真正无法确认的并发风险 |
| 加载回滚的清理错误 | 作为 `AggregateException` 附在记录的结论内部并写入诊断；对外消息保持通用 | 停止/视图清理/ALC 卸载失败可在诊断中区分，不再只剩「请查看应用诊断」 |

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
| 1049 | `PluginUnloadCompleted` | V1.2 运行期卸载事务结束，含 PluginId、Conclusion、FailureStage、ElapsedMs；与单个等待者是否取消无关 |

1041–1049 已全仓核对无占用（现有区间：1000–1003、1010–1012、1020、1030–1033、1040、1051、1060–1061）。新增 `EventId` 稳定性测试：ID 与名称唯一、不重复定义、不与已有区间相交。

Phase 1 只发出 1041–1047；1048 `PluginResidualReference` 已于 2026-12-10 随运行期卸载事务启用（见 §5「运行期装载与卸载」与 §10 第 5 项）。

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
| 集成 | 其他 `IHostedService` 的 `StartAsync` 失败（PR2） | 不标记 `Faulted`/`Stopped`，`StartupResult` 保持 `Pending`，记 `HostStartFailure`；生命周期订阅在该路径退订（外部保留 `ApplicationLifetime` 再推进状态不回调插件对象），Dispose 后 `Unloaded` |
| 集成 | 宿主释放抛异常（PR2） | 插件资源仍释放、`CleanupOutcome=Failed`、原异常上抛 |
| 集成 | 插件服务容器隔离（容器阶段） | 被接受句柄持独立 provider、副本无容器；`host.Services` 解析不到插件服务，插件之间也解析不到对方服务；白名单（`ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`）与宿主为同一实例，宿主其他服务（如 `IHost`）在插件侧不可解析；插件 `IStartupTask` 在宿主任务之后执行；`ModuleContext.Services` 指向插件容器 |
| 集成 | 白名单契约由宿主独占（容器阶段） | 插件对 `ILoggerFactory`、封闭 `ILogger<T>` 等同名注册被构建前剔除，解析结果始终来自宿主实例/宿主工厂 |
| 集成 | 插件 `IApplicationLifetimeAware`（容器阶段） | 插件容器内组件按 `Starting/Started/Stopping/Stopped` 顺序收到回调；未走 `Stop` 的释放路径在容器释放前退订，外部保留 `lifetime` 再推进状态不会回调已清理插件对象 |
| 集成 | 插件服务容器构建失败（容器阶段） | `ValidateOnBuild` 缺失依赖在宿主构建阶段失败；两个已建容器后接一个失败容器时，已建容器在根 DI 释放前**逆序**释放（另以记录型容器单测固定顺序），全部句柄 `Unloaded` 且无残留服务入口 |
| 集成 | 插件服务容器释放失败（容器阶段） | 不阻断卸载，`CleanupOutcome=Failed`，记录 `plugin.runtime.services-dispose-failed`（含插件 ID 与异常类型） |
| 集成 | 清理顺序（容器阶段） | 退订 → 插件服务容器（逆序）→ 根 DI → ALC；异步释放挂起时根 DI 不先释放，第二个清理调用不提前返回 |
| 集成 | 同步 `Host.Dispose` 释放仅实现 `IAsyncDisposable` 的插件服务（容器阶段） | 异步服务与后续同步服务都收到释放回调，无残留；挂起型释放（`await Task.Delay`）同样等待续体完成 |
| 集成 | 构建成功但从未启动即释放（容器阶段） | 模块目录被包装器直接清空；保留 builder 时插件模块 `WeakReference` 在受控 GC 后被回收 |
| 集成 | 插件模块依赖排序失败（缺依赖/成环）即失败构建（容器阶段） | 保留 builder 与插件状态时插件模块可回收；失效 builder 再次装载插件在发现前被拒绝；纯宿主排序失败仍可重试 |
| 集成 | 插件配置回调内重入并终结 builder（容器阶段） | 回调返回后重新校验，`AddStartupPlugins` 抛 `InvalidOperationException`，不再发现/登记新插件 |
| 集成 | 插件配置回调内成功装配 builder（容器阶段） | 回调返回后拒绝装载插件（已装配 builder 无法再接收服务注册） |
| 集成 | 插件配置回调内直接 `Build()`（容器阶段） | 服务集合已冻结，`AddStartupPlugins` 抛 `InvalidOperationException`（含「冻结」），不再发现/登记新插件 |
| 集成 | 宿主模块 `ConfigureServices` 内装载插件（容器阶段） | 装配进行中拒绝：`BuildModularHost` 抛 `InvalidOperationException`（含「装配」），不返回普通 Host |
| 集成 | 模块 `GetDescriptor` 内装载插件（容器阶段） | 读取描述阶段同样拒绝（含「装配」），不返回普通 Host |
| 集成 | WPF 释放实现依赖 Dispatcher（WPF 宿主测试） | 关闭请求端到端等待异步释放，窗口在释放完成后才关闭；同步阻塞 UI 线程的实现会超时失败 |
| 集成 | WPF 二次关闭时释放挂起（WPF 宿主测试） | 释放放行前重复关闭保持窗口打开；放行后窗口关闭且只释放一次 |
| 集成 | WPF 二次关闭时优雅停机在途未返回（WPF 宿主测试） | 超过上限后关闭窗口，在途释放不重复调用、未完成不阻断退出 |
| 集成 | WPF 强制退出计时未到时再次关闭（WPF 宿主测试） | 窗口保持打开，直到上限或停机完成后才放行 |
| 集成 | WPF `Application.Exit` 发生在 `StopAsync` 挂起期间（WPF 宿主测试） | 兜底不另起释放、不追加满额等待；停止放行后由在途任务完成唯一一次释放 |
| 集成 | WPF 可控退出遇强制释放超时（WPF 宿主测试） | `ShutdownAsync` 抛 `TimeoutException`，不以成功返回 |
| 集成 | WPF 强制释放超时后重复可控退出（WPF 宿主测试） | 每次调用都抛同一 `TimeoutException`，不出现假成功 |
| 集成 | WPF 首次关闭遇同步阻塞 `Dispose`（WPF 宿主测试） | 同步释放在线程池执行，二次关闭仍能启动计时并关闭窗口 |
| 集成 | WPF `Application.Exit` 发生在强制计时未到期时（WPF 宿主测试） | 按剩余时限等待，不另起释放；到期后窗口关闭且只释放一次 |
| 集成 | WPF 优雅释放失败后再次关闭（WPF 宿主测试） | 强制路径重试释放，失败不当作已释放；重试返回后 `ShutdownAsync` 仍保留首次失败结论 |
| 集成 | WPF 真实 DI 容器释放首次挂起前同步阻塞（WPF 宿主测试） | `DisposeAsync` 线程池执行，Dispatcher 不冻结，二次关闭仍能启动计时并关闭窗口 |
| 集成 | WPF 二次关闭计时中在途停机先失败（WPF 宿主测试） | 在剩余额度内尝试强制释放后才关窗，容器释放事件可观察 |
| 集成 | WPF 期限超时与等待中的 `ShutdownAsync`（WPF 宿主测试） | 等待方收到 `TimeoutException`；超时结论不另起释放 |
| 集成 | WPF 停机回调内重入 `ShutdownAsync`（WPF 宿主测试） | 抛出 `InvalidOperationException`（含「自身」），随后正常停止与释放 |
| 集成 | 模块 `ConfigureServices` 内重入 `BuildModularHost`（容器阶段） | 构建入口拒绝（含「构建」），不出现外层清理释放内层宿主的状态 |
| 集成 | 同一 builder 成功装配后再次 `BuildModularHost`（容器阶段） | 构建入口拒绝（含「装配」）；首个宿主仍可启动、解析插件服务并正常释放，插件最终 `Unloaded` |
| 集成 | WPF 优雅停机先失败且强制释放挂起（WPF 宿主测试） | 关窗与共享释放任务共用同一截止时间；窗口关闭时等待方立即收到 `TimeoutException`（不等待额外完整窗口），释放未完成不阻断退出 |
| 集成 | 插件构造函数内重入构建同一 builder（容器阶段） | 发现后复查拒绝（含「装配」）；本轮运行时已释放且未登记插件状态，内层宿主可正常释放 |
| 集成 | WPF 宿主 `StopAsync` 同步阻塞（WPF 宿主测试） | 停止在线程池执行，二次关闭仍被处理并启动强制计时，窗口在上限后关闭 |
| 集成 | WPF 强制关窗后停机迟到失败（WPF 宿主测试） | 在途任务发起尽力释放（容器释放事件可观察）；`ShutdownAsync` 重放 `TimeoutException` |
| 集成 | WPF 启动失败且释放同步阻塞（WPF 宿主测试） | Dispatcher 保持可派发，释放完成后 `RunAsync` 才返回 |
| 集成 | WPF 强制关窗后 Dispatcher 真正结束（WPF 宿主测试） | 独立 STA Dispatcher 关闭后放开停止闸门：停止完成仍发起宿主释放，容器释放仅一次 |
| 集成 | WPF 释放回调经 Dispatcher 关窗（WPF 宿主测试） | 不启动强制退出计时，释放完成后窗口立即正常关闭（远小于 `ForceExitTimeout`） |
| 集成 | WPF 启动尚未完成时请求可控退出（WPF 宿主测试） | 退出请求等待协调器注册后完成停机（宿主停止与释放可观察），不提前返回 |
| 集成 | WPF 启动失败期间请求可控退出（WPF 宿主测试） | 启动路径完成停止与释放后才返回，不重复清理 |
| 集成 | WPF 启动回调内调用可控退出（WPF 宿主测试） | 抛出 `InvalidOperationException`（含「启动尚未完成」），随后启动正常完成 |
| 集成 | WPF 已在等待停机时优雅阶段失败（WPF 宿主测试） | 等待方与关窗路径共享同一强制释放结论：挂起时收到 `TimeoutException`，成功时视为完成 |
| 集成 | WPF 启动失败且模块 `StopAsync` 同步阻塞（WPF 宿主测试） | 停止与释放在线程池执行，Dispatcher 保持可派发，`RunAsync` 在清理后返回 |
| 集成 | WPF 启动失败且宿主释放失败（WPF 宿主测试） | 等待中的 `ShutdownAsync` 收到释放异常，不报告清理完成 |
| 集成 | WPF 启动失败且生命周期日志抛异常（WPF 宿主测试） | 清理不被跳过，门闩正常发布，等待方按「已释放」返回 |
| 集成 | WPF `Application.Exit` 遇在途停机失败结束（WPF 宿主测试） | 在途任务结束后仍未释放时，Exit 兜底接管一次释放，容器释放事件可观察 |
| 集成 | WPF Exit 与强制停机同时认领释放（WPF 宿主测试） | 阻塞型宿主释放计数为 1：所有入口共享同一释放任务 |
| 集成 | WPF 启动失败且日志工厂解析失败（WPF 宿主测试） | 回退 `NullLogger`，宿主仍被停止与释放，等待方按「已释放」返回 |
| 集成 | WPF Dispatcher 结束后后台调用可控退出（WPF 宿主测试） | 重放已发布结论（含 `TimeoutException`），不返回调度取消 |
| 集成 | WPF 强制释放超时后 `Application.Exit`（WPF 宿主测试） | 兜底等待额度截断到该次释放的剩余期限（已到期立即返回），不追加完整窗口 |
| 集成 | WPF 停机已派发后 Dispatcher 结束（WPF 宿主测试） | 协调器内部等待不依赖 UI 线程：共享任务完成后后台调用方收到结果，不永久挂起 |
| 集成 | WPF 退出后（`Properties` 已清空）调用可控退出（WPF 宿主测试） | 仍重放已发布的停机结论，不按「从未启动」静默成功 |
| 集成 | WPF 后置初始化失败且生命周期日志抛异常（WPF 宿主测试） | 启动失败分支不再清理宿主；关窗后由协调停机路径完成唯一一次停止与释放 |
| 集成 | WPF 强制释放在 UI 线程启动后 Dispatcher 结束（WPF 宿主测试） | 后台等待方仍收到释放结果（成功），释放只执行一次，不永久挂起 |
| 集成 | WPF `Application.Exit` 在协调停机未启动时接管释放（WPF 宿主测试） | 发布可重放终态；之后的公开调用不重跑 `BeforeHostStopAsync`/`StopAsync` |
| 集成 | WPF 启动完成前收到退出请求（WPF 宿主测试） | Exit 处理器先于异步等待订阅：门闩发布「清理未确认」结论，启动续体若继续执行则停止并释放宿主，不弹失败提示、不重复退出 |
| 集成 | WPF `Application.Exit` 遇在途优雅停机挂起（WPF 宿主测试） | 额度内等不到时发布可重放的 `TimeoutException`：退出前已等待的调用方与退出后的重放调用方收到同一结论；释放所有权留在在途任务，迟到成功不改写 |
| 集成 | WPF Exit 兜底等待与接管共用截止时间（WPF 宿主测试） | 等在途停机的消耗从兜底释放的预算中扣除，单次退出不阻塞两倍窗口 |
| 集成 | WPF 强制计时到期且 Exit 已发布超时、`StopAsync` 仍挂起（WPF 宿主测试） | 不进入宿主释放（`DisposeAsync` 未开始）；放开停止闸门后才释放一次，恢复同一超时结论 |
| 集成 | WPF 启动期真实退出且 Dispatcher 已结束（WPF 宿主测试） | 退出兜底在后台完成停止与释放（容器释放可观察），门闩发布「已清理」而非悬挂 |
| 集成 | WPF `ShellFactory` 返回 `null`（WPF 宿主测试） | 按启动失败清理宿主并退出（-1）；协调器不发布，门闩不悬挂 |
| 集成 | WPF 强制退出释放挂起超过上限（WPF 宿主测试） | 达到 `ForceExitTimeout` 后关闭窗口，释放未完成不阻断退出 |
| 集成 | WPF 强制退出遇同步阻塞 `Dispose`（WPF 宿主测试） | 释放移出 UI 线程，窗口仍在上限后关闭 |
| 集成 | WPF 后台线程调用可控退出（WPF 宿主测试） | 业务收尾在 UI Dispatcher 执行，返回前完成停机 |
| 集成 | WPF 在途停机与可控退出（WPF 宿主测试） | `ShutdownAsync` 等待关窗发起的同一次停机，未完成前不返回 |
| 集成 | WPF 可控退出与 `Application.Exit` 兜底（WPF 宿主测试） | `ShutdownAsync` 返回前完成异步释放；Exit 兜底释放失败只记录 `ApplicationShutdownFailed`，不抛出 |
| 集成 | `ModuleContext.Services` 按 key 解析（容器阶段） | 包装器转发 `IKeyedServiceProvider`：按 key 解析成功、缺失 key 返回 null、非法类型抛出异常类型名 |
| 集成 | 宿主 `IStartupTask` 与插件 `IStartupTask` 执行顺序（容器阶段） | 宿主注册先执行，插件注册后执行 |
| 集成 | 容器构建失败且回滚释放也失败 | 保留原构建失败；聚合消息标注「插件服务容器构建失败后的清理未完成」，内部按原构建异常、释放异常排序 |
| 集成 | 宿主释放后插件模块可回收（保留 builder/`StartupPluginState` 引用） | 句柄模块、`IModuleCatalog.Modules`、`PluginServiceRegistry.Containers` 均清空；模块 `WeakReference` 在受控 GC 后被回收 |
| 集成 | `ConfigureServices` 失败后暂存模块引用被清空（保留 builder） | 装配失败后暂存注册已清空，模块 `WeakReference` 在受控 GC 后被回收 |
| 集成 | 真实 `PluginAwareHost` 并发 `Dispose`/`DisposeAsync`（PR2，用屏障暂停释放过程） | 释放完成前不得 `Unload`，所有调用不得提前返回，卸载仅一次 |
| 集成 | 真实发布形态（`deps.json` + 本地副本，部署探针） | `dotnet publish` 插件后运行 `tests/Axinyp.AppFramework.PluginDeploymentProbe`：包内自带 `Axinyp.AppFramework.Abstractions.dll` 时仍解析到宿主实例（共享表优先于目录解析）；私有依赖与入口程序集从插件目录解析；包内确实包含 `deps.json` 与 `plugin.json` |
| 回归 | 现有插件发现与目录去重测试 | 全部保持通过，`IPluginCatalog` 语义不变 |

状态机为 internal 类型，测试通过 `InternalsVisibleTo("Axinyp.AppFramework.Tests")` 访问；IVT 与状态机同批引入（PR1），否则单测无法编译。

插件单测 fixture 只复制入口程序集，不带 `.deps.json` 与依赖 DLL；真实发布形态由 `tools/verify/plugin-deployment.sh` 覆盖（`dotnet publish` → 部署探针）。.NET 11 起 `Microsoft.Extensions.*` 属于共享框架，不再复制进插件包，因此跨 ALC 类型身份由共享框架 + 共享表双重保证，探针以 `Abstractions` 的本地副本作为共享表生效证据。

PR1 的幂等单测只验证抽象回调与迁移规则，不能证明真实 ALC 卸载或宿主释放顺序；后者由 PR2 集成测试验收。

## 9. 与演进项 1/2/3 的挂载点

| 演进项 | 挂载位置 | 约束 |
| --- | --- | --- |
| 1. 插件级 ServiceProvider | 已接入（容器级隔离）：宿主构建后为每个被接受句柄构建独立 ServiceProvider；模块服务写入插件集合；白名单契约由宿主独占（构建前剔除插件同名注册，再追加宿主实例）；清理时先释放容器，再进入 `Disposed` | 插件服务不进入宿主根容器、插件之间互不可见（跨插件服务共享留给贡献协议阶段）；容器按根容器使用（默认不校验 scope），scoped 注册实际按单例生命周期释放；白名单共享依赖 `Logging.Abstractions`/`Hosting.Abstractions` 默认落在共享程序集边界；插件容器内 `IApplicationLifetimeAware` 与启动任务同样接入，订阅经 `LifetimeSubscriptionRegistry` 统一持有并在宿主启动失败、停止与容器释放前退订；容器包装器转发 `IKeyedServiceProvider`；同步释放入口走异步语义（仅实现 `IAsyncDisposable` 的服务不会中断释放）；`Disposed` 语义已扩展为「插件服务容器已释放」；行为变化：宿主无法再从根容器解析插件服务，插件 `IStartupTask` 在宿主任务之后执行 |
| 2. `IResourceProvider` 与资源清单 | 已接入（启动期）：发现阶段按 `resources` 清单校验并绑定句柄；句柄清理开始后拒绝新访问 | 资源入口与插件生命周期绑定，宿主不直读插件目录；入口不持有长驻流，Process IPC 未实现 |
| 3. runtime 与 `protocolVersion` | 已接入（启动期）：发现阶段解析 `schemaVersion`/`runtime`/`protocolVersion`；非 `dotnet-inprocess`、未知 schema、未知顶层字段按 `ManifestUnsupported` 拒绝 | 状态机与句柄实现解耦；当前只有 `dotnet-inprocess` 一种实现，`protocolVersion` 只校验透传 |

三项都要求状态机先存在。第 1 项已于 2026-12-03 按 §11 审批接入 scope 生命周期，并于 2026-12-04 升级为独立容器与白名单转发；第 2 项的启动期内进程资源清单同批接入（`IPluginResourceCatalog`/`IResourceProvider`），第 3 项的 schema 与执行形态字段已接入启动期解析；Process IPC 与非 `dotnet-inprocess` 形态仍未实现。

## 10. 分步落地计划

1. **PR 1**：新增 internal 状态机类型、迁移与幂等单测、`InternalsVisibleTo("Axinyp.AppFramework.Tests")`。纯新增不接线，行为零变化；生产代码暂不可达，属有意暂存。
2. **PR 2**：接入 `PluginAwareHost`（单一清理所有者、Host 先于插件资源的顺序保证、清理结果广播）、`StartupPluginLoadHandle`、`StartupPluginRuntime`、`StartupPluginState`（被接受句柄筛选）、`BuildModularHost`（Host 所有权交接前的清理），并在 `FrameworkHostedLifecycleService` 记录**内部**启动阶段结果供 `Faulted` 归因（不新增公共 API）；补集成测试，含真实 `PluginAwareHost` 并发清理验收。此 PR 触及 `plugin-system-design.md` §9 冻结面，实施前需单独批准。
3. **PR 3**：新增 `PluginRuntimeEventIds`（含稳定性测试）与日志，更新 `docs/plugin-system-design.md` §6；「已实现」标注只覆盖 Phase 1 子集，不得把完整热卸载事务标为已实现。
4. **后续**：按 §9 顺序接入插件 scope（已完成）、资源清单（启动期已完成）与 runtime 字段（启动期解析已完成）；2026-12-04 已把 scope 升级为独立容器，随后评估 Process IPC 与非进程内形态。
5. **运行期批次（2026-12-10）**：公共 `IPluginLifecycleService` + internal 实现；`ModuleCatalog`/`PluginCatalog`/`PluginResourceCatalog` 改为可增删的写时复制快照；`LifetimeSubscriptionRegistry` 增加按组件挂接/退订；卸载事务加入受控 GC 弱引用验证并启用 1048。`required` 策略于批次 3 完成（见下一项），贡献契约仍属后续批次。
6. **失败策略批次（2026-12-15）**：`plugin.json` 可选 `Required`（缺省 `true`）；必需插件在发现 / 清单装载 / 插件服务容器构建阶段失败时宿主构建抛 `AggregateException`（含插件 ID、阶段、异常类型）并整体回滚；`Required=false` 插件失败记 `Faulted` 快照与 1047 事件后跳过，其余插件与宿主继续；`ConfigureServices` / 容器构建失败从模块与插件目录撤除。核心启动阶段（`IHostedService.StartAsync`）失败仍整体回滚；运行期 `LoadAsync` 失败只返回错误结果。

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

用户确认（2026-12-04 第三轮复审整改，已批准实施）：

1. **同步释放转异步语义**：插件容器同步 `Dispose` 委托 `DisposeAsync`（与 `Host.Dispose` 一致），保证仅实现 `IAsyncDisposable` 的已解析服务不中断容器剩余释放。
2. **生命周期订阅所有权收拢**：新增内部 `LifetimeSubscriptionRegistry` 单例，宿主与插件容器组件统一登记/退订；部分挂接失败整体回滚；宿主启动失败（其他 `IHostedService` 抛异常）与释放插件容器前直接退订，不枚举 `IHostedService`。
3. **终结路径引用切断**：`FrameworkHostedLifecycleService.Dispose`、`BuildModularHost` 装配失败与 `ModuleRegistry` 装配失败清空模块引用；新增「保留 builder」的弱引用测试，证明插件模块可回收。
4. **订阅退订事实修正**：经 dotnet/runtime `Host.cs` 核实，`StartAsync` 失败只记录并重抛、不停止已启动服务；文档改为按此描述，并明确该路径的退订责任。

用户确认（2026-12-04 第四轮复审整改，已批准实施）：

1. **WPF 停机线程约束**：优雅停机与停机失败后的二次关闭都端到端 `await host.DisposeAsync()`；`Application.Exit` 同步兜底改为有界等待（线程池执行、超时后记录告警继续退出），文档不宣称已消除依赖 Dispatcher 的释放死锁风险；保留的同步入口在注释中标注线程/使用约束。
2. **未启动宿主的目录清理**：`PluginAwareHost` 清理时直接清空 `IModuleCatalog`，不依赖按需创建的 `FrameworkHostedLifecycleService`；不枚举 `IHostedService`。
3. **排序失败的暂存丢弃**：插件构建失败的终结路径调用 `ModuleRegistry.Discard`，丢弃暂存记录并禁止复用 builder（`EnsureUsable` 在模块暂存与插件发现前拒绝）；纯宿主模块的排序失败仍保持可重试语义。

用户确认（2026-12-04 第七轮复审整改，已批准实施）：

1. **二次关闭状态闭包**：`CoordinatedShutdown` 引入 `Disposing` 状态，释放返回前重复关闭继续取消，`Completed` 只在释放结束后置位；强制退出失败同样记录日志后关闭。
2. **Exit 兜底异常收敛**：`Application.Exit` 路径捕获 `Wait` 抛出的 `AggregateException`，只记录日志；新增内部 `DisposeHostOnProcessExit` 供直测（`ExitEventArgs` 无公开构造函数）。
3. **可控退出 API**：新增公共 `WpfApplicationLifecycle.ShutdownAsync(Application)`，在 `Application.Shutdown()` 之前等待业务收尾、停止宿主与异步释放完成；与关窗共享同一次停机，`Stopping`/`Disposing` 期间不提前返回。
4. **配置回调后重校验**：`AddStartupPlugins` 在配置回调返回后再次 `EnsureUsable`；该检查同时拒绝已终结与已装配的 builder。
5. **强制退出有界**：新增 `WpfApplicationLifecycleOptions.ForceExitTimeout`（默认 10s，启动时校验为 `(0, uint.MaxValue - 1 ms]`），释放挂死时窗口仍可在上限后关闭；强制释放移出 UI 线程执行，同步阻塞的 `Dispose` 不再拖住计时与关窗。
6. **可控退出线程约束**：`ShutdownAsync` 从后台线程调用时先调度到 UI Dispatcher，业务收尾与停机状态只在 UI 线程推进；宿主停止与释放在线程池执行（第十三轮起）。
7. **停机日志安全**：停机路径日志经安全封装，日志提供程序抛异常不得改变停机结论或让共享任务悬挂。
8. **同步释放线程契约**：插件容器同步 `Dispose` 保持阻塞等待异步释放，明确「不得在 UI 线程同步调用」；WPF 宿主停机路径不经过该入口。
9. **在途优雅停机有界关窗**：二次关闭时若优雅停机仍处于 `Stopping`，不重复调用释放，超过 `ForceExitTimeout` 即放行关窗；在途任务转后台继续并保留失败观察。
10. **冻结服务集合拒绝**：`AddStartupPlugins` 检测 `HostApplicationBuilder.Services.IsReadOnly`，普通 `Build()` 之后装载插件在发现前拒绝（此时新句柄无宿主负责释放）。
11. **关窗放行与计时分离**：`_closeAllowed` 与 `_forceCloseRequested` 分离，强制退出计时未到时再次关闭保持窗口打开。
12. **Exit 兜底尊重在途所有权**：`Application.Exit` 遇 `Stopping`/`Disposing` 只做有界等待、不另起释放；强制关窗已放行时不再追加等待。
13. **可控退出结果可区分**：强制释放超时/失败以异常结束共享任务，`ShutdownAsync` 抛给调用方；关窗路径吞掉并继续关闭。
14. **装配中重入拒绝**：`ModuleRegistry` 在调用模块 `ConfigureServices` 前进入「装配中」状态，`EnsureUsable` 拒绝新增模块/插件；纯宿主排序失败仍可重试。
15. **停机结论可重放**：`Completed` 只表示停机结束；强制释放超时/失败后 `ShutdownAsync` 重放同一异常，不再误报成功。
16. **释放完成标志收紧**：`_hostDisposed` 仅在释放成功后置位，优雅释放失败后强制路径可以重试；Exit 兜底遇未完成尝试不并发另起释放。
17. **首次关闭同步释放离 UI 线程**：仅实现 `IDisposable` 的宿主同步释放在线程池执行，Dispatcher 保持可派发二次关闭。
18. **装配窗口覆盖描述读取**：「装配中」状态前移到取快照之后，覆盖 `GetDescriptor`、排序与 `ConfigureServices` 整个阶段。

用户确认（2026-12-04 第十轮复审整改，已批准实施）：

19. **释放统一离 UI 线程**：所有宿主（含 `IAsyncDisposable`）的释放都经线程池执行，线程契约为「释放实现不得依赖 UI 线程亲和」；默认 DI 的 `DisposeAsync` 会内联执行同步服务 `Dispose()`，留在 UI 线程同样会冻结 Dispatcher。
20. **释放失败结论保留**：新增 `_disposeFailure`；强制重试只当尽力清理，重试返回不覆盖首次释放失败，`ShutdownAsync` 保留原结论。
21. **在途失败仍尝试释放**：二次关闭计时中在途优雅停机先失败时，在剩余额度内尝试一次强制释放后再放行关窗。
22. **Exit 同步等待有界**：`Application.Exit` 等待额度按 `ExitDisposeTimeout` 截断，不再把 `ForceExitTimeout` 的完整剩余额度传给 `Task.Wait(TimeSpan)`。

用户确认（2026-12-04 第十一轮复审整改，已批准实施）：

23. **构建入口重入拒绝**：模块回调内重入 `BuildModularHost` 在进入拥有清理责任的 `try` 之前抛出 `InvalidOperationException`。
24. **期限超时广播**：强制关窗到期时向共享完成信号发布 `TimeoutException`，状态保持 `Stopping`，等待方不再永久挂起；在途任务仍独占清理。
25. **重入抛出**：停机/释放回调内重入 `ShutdownAsync` 抛 `InvalidOperationException`，不静默成功。
26. **线程契约公开**：释放线程策略写入公共 API 文档（`WpfApplicationLifecycleOptions`），并说明依赖 UI 线程的释放实现需迁移到显式调度或 `BeforeHostStopAsync`。

用户确认（2026-12-04 第十二轮复审整改，已批准实施）：

27. **统一截止时间**：在途优雅停机先失败后，强制释放只用剩余窗口，并与关窗共用同一截止时间；期限先到时在放行关窗前发布 `TimeoutException`。
28. **已装配 builder 拒绝**：`BuildModularHost` 在清理区之前拒绝已装配 builder，非法二次构建不得释放首个宿主的插件状态。

用户确认（2026-12-04 第十三轮复审整改，已批准实施）：

29. **宿主停止离 UI 线程**：`StopModularHostAsync` 在线程池执行；`BeforeHostStopAsync` 留在 UI 线程并明确不得同步阻塞。
30. **迟到失败尽力释放**：强制关窗超时发布后，在途停机迟到失败由在途任务发起一次尽力释放；超时结论不被后续结果改写。
31. **启动失败释放线程契约**：启动失败清理复用线程池释放，Dispatcher 不因同步阻塞的释放实现冻结。
32. **发现后复查**：插件发现返回后重新校验 builder，拒绝时先释放本轮运行时再上抛。

用户确认（2026-12-04 第十四轮复审整改，已批准实施）：

33. **停止与释放同一工作任务**：不回到 UI 线程执行；业务收尾回调仍在 UI 线程启动，完成后续体切到线程池。
34. **重入标记限制作用域**：`RunGracefulShutdownAsync` 退出时恢复标记；关闭处理器据此识别清理重入的关窗请求并取消、不启动计时。
35. **超时后不重复提示**：强制关窗期限已发布时不再弹出「请再次关闭」。

用户确认（2026-12-04 第十五轮复审整改，已批准实施）：

36. **启动期退出门闩**：`RunAsync` 首次异步等待前登记 `ApplicationStartupGate`；启动中的退出请求等待注册结果，启动失败则清理完成后返回；启动回调内等待显式拒绝。
37. **停机结论统一**：优雅阶段异常只作诊断（`_gracefulFailure`，超时异常携带于 `Data`），先来后到的等待方一律以强制释放结论为准。
38. **启动失败回滚离 UI 线程**：回滚的停止与释放整体移入线程池，仅失败提示与退出留在 UI 线程。

用户确认（2026-12-04 第十六轮复审整改，已批准实施）：

39. **启动失败结论随门闩发布**：宿主释放失败时把异常交给等待中的退出请求；日志异常经安全封装，门闩在 `finally` 中发布，清理与放行都不会被日志打断。
40. **结论发布与截止时间统一**：优雅失败的状态转换与在途结论同临界区发布；强退期间优雅失败立即按剩余额度发起尽力释放，`ShutdownAsync` 接管路径共用同一剩余额度。
41. **Exit 兜底接管释放**：Exit 等待的在途停机以失败结束后，若宿主仍未释放，由兜底按有界预算补一次释放。

用户确认（2026-12-04 第十七轮复审整改，已批准实施）：

42. **释放所有权共享**：优雅、强制与 Exit 兜底在同一把锁下认领同一个释放任务；在途期间不并发释放，只有上次尝试失败结束后强制路径才重试。
43. **日志解析兜底**：`GetLogger` 任何异常都回退 `NullLogger`，启动失败清理不依赖日志路径。
44. **结论跨线程重放**：Dispatcher 结束后调度被取消时，后台调用直接在调用线程推进停机并重放已发布结论。

用户确认（2026-12-04 第十八轮复审整改，已批准实施）：

45. **停机状态脱离 `Properties`**：协调器与启动门闩改存与 `Application` 弱关联的弱引用表，退出清空 `Properties` 后结论仍可重放。
46. **停机等待不依赖 Dispatcher**：`ShutdownAsync` 等待共享完成信号一律 `ConfigureAwait(false)`，派发后 Dispatcher 结束不悬挂调用方。
47. **Exit 同一截止时间**：Exit 兜底等待额度截断到在途强制关窗/强制释放的剩余期限，超时后不追加完整窗口。
48. **注册即所有权边界**：协调器注册后启动失败分支不再直接停止/释放宿主；后置初始化异常（含日志抛错）只记录并交由停机路径处理。

用户确认（2026-12-04 第十九轮复审整改，已批准实施）：

49. **先落定后唤醒**：超时状态与结论在同一临界区提交后再唤醒等待方；接管释放前复核优雅任务是否仍在途。
50. **强制释放等待脱离 UI**：关窗期限与强制释放的等待一律 `ConfigureAwait(false)`，Dispatcher 结束后共享任务仍能发布结论。
51. **Exit 发布终态**：Exit 直接释放结束后发布成功/失败/超时结论，退出后的公开调用只重放、不再推进停机。

用户确认（2026-12-04 第二十轮复审整改，已批准实施）：

52. **Exit 订阅先于异步等待**：`RunAsync` 在任何 `await` 之前订阅启动期退出兜底；退出请求登记标记并把「清理未确认」结论发布到启动门闩，宿主停止与释放的所有权留在启动续体（能被推进时）或随进程终止回收，不与启动中的宿主并发释放。
53. **Exit 等待发布超时**：额度内等不到在途停机时发布可重放的 `TimeoutException`，不再只记日志静默返回；清理所有权不变，迟到成功不改写结论。
54. **结论重放优先**：`ShutdownAsync` 的各等待分支统一经 `ReplayTaskFailureAsync`，已发布的超时结论优先于在途任务自身异常；Exit 的在途等待与兜底接管共用同一绝对截止时间，预算上限为 `min(ExitDisposeTimeout, ForceExitTimeout)`。

用户确认（2026-12-04 第二十一轮复审整改，已批准实施）：

55. **结论与工作分离**：`_gracefulWork` 记录实际停机工作，`_gracefulCompletion` 只承载对外结论；接管释放与 Exit 等待一律以实际工作是否在途为准，超时发布结束结论不代表停止已结束。
56. **启动退出后台交接**：宿主已创建时 Exit 兜底在后台接续清理（先等宿主启动任务结束，再与启动路径共享清理认领），不依赖 UI 续体；启动回调内部触发仍交给启动路径。
57. **注册即移交**：协调器所有权以 `ApplicationStartupGate.Register` 成功为条件；`ShellFactory` 返回 `null` 按启动失败处理，挂接中途失败撤销已挂接处理器，门闩在 `finally` 中发布不悬挂。

用户确认（2026-12-04 第二十二轮复审整改，已批准实施）：

58. **启动清理等启动结束**：后台清理以 `StartupSettled`（启动工作真正结束）为前置；Exit 等待上限只约束事件阻塞时长，不取消启动任务、不与仍在启动的宿主并发清理。
59. **清理任务自发布结论**：启动路径与退出兜底共享同一清理任务，由任务自身发布启动门闩结论；额度耗尽发布可重放的「清理未确认」超时，迟到结果不改写首个结论。
60. **关窗等释放结论**：实际工作完成不等于清理完成，窗口放行改看 `IsHostDisposed()`；宿主未释放时在强制退出剩余额度内等待接管后的释放，完不成则发布超时后放行。

用户确认（2026-12-04 第二十三轮复审整改，已批准实施）：

61. **启动清理不依赖 UI 续体**：后台清理先等登记的启动任务（宿主启动、Shell 创建）结束，再等 `StartupSettled` 或 Dispatcher 结束；Dispatcher 已关闭即视为启动不再推进，清理继续执行，不等永远不会被推进的续体。
62. **首次终态不可改写**：释放失败、期限超时与 Exit 兜底结论首次发布即提交（`_conclusionCommitted`）；之后重试成功或 Exit 兜底不得把已告知等待方的失败改写为成功（或反向）。
63. **同步等待有界**：启动期 Exit 的同步等待预算截断到 `Task.Wait(TimeSpan)` 可表示的 `int.MaxValue` 毫秒，配置的更大 `ForceExitTimeout` 不得让退出回调抛出越界异常、跳过门闩结论发布。

用户确认（2026-12-04 第二十四轮复审整改，已批准实施）：

64. **公开停机不捕获 UI**：`ShutdownAsync` 与其 `CheckAccess` 分支的等待一律 `ConfigureAwait(false)`；Dispatcher 结束后续体被丢弃，不得让调用方手里的任务悬挂。
65. **启动清理放弃孤儿任务**：合并等待「登记任务空闲 + 启动已结束」与 Dispatcher 结束；Dispatcher 已关闭即视为启动不再推进并继续清理，不以超时猜测降级。
66. **已提交结论优先**：强制重试超时/失败、Exit 等待超时与重放路径都让位于首次提交的结论，同一停机向在途与后续等待方给出同一异常。

用户确认（2026-12-04 第二十五轮复审整改，已批准实施）：

67. **启动任务分区等待**：宿主启动任务不依赖 Dispatcher，任何情况下都要等完才停止/释放；Shell 创建等 UI 启动任务只在 Dispatcher 存活时等待，Dispatcher 结束后作为孤儿放弃。
68. **Exit 不按残留上下文跳过清理**：`StartupActive` 只用于拒绝 `ShutdownAsync` 自等待；Exit 兜底在宿主已创建时一律登记共享清理，携带该上下文时只登记不阻塞，不因回调里残留的启动上下文放弃交接。
69. **业务收尾线程池化**：`BeforeHostStopAsync` 与停止、释放同在线程池执行；真实应用退出期间 Dispatcher 不再泵消息，收尾不得依赖 UI 线程续体。

用户确认（2026-12-04 第二十六轮复审整改，已批准实施）：

70. **宿主启动脱离 UI 上下文**：容器构建留在调用线程，`StartAsync` 与模块启动在线程池执行；启动逻辑不得依赖 UI 线程亲和，避免真实退出时启动续体被永久留在已停止的 Dispatcher 上、清理等不到启动结束。
71. **消费者迁移 UI 收尾**：线程池执行的业务收尾中，UI 亲和工作由消费者经 `Dispatcher.InvokeAsync` 调度，并在 Dispatcher 已开始关闭时跳过；Spike 与 WhiteBoard.Client 已迁移，不为此新增框架公共 API（Spike 默认按 NuGet 包引用，新增 API 会破坏包模式构建）。
72. **UI 启动任务宽限**：Dispatcher 结束后 UI 启动任务再等 `UiStartupGrace`（1 秒），容纳 Shell 工厂仍在访问宿主的后台阶段；过后按孤儿放弃，等待改为轮询 `IsCompleted`，不积累续体。

用户确认（2026-12-04 第二十七轮复审整改，已批准实施）：

73. **Exit 观察放弃 UI 收尾**：协调器直接订阅 `Application.Exit`；Exit 已开始时优雅管线不再等待依赖 Dispatcher 的业务收尾，直接在 Exit 回调内有界完成停止与释放（被放弃的收尾继续观察异常）。
74. **启动期退出的 UI 分区放弃**：Dispatcher 存活且启动未发布 `StartupSettled` 时，`AbandonUiStartup` 把 UI 启动分区视为被 Exit 冻结；清理只等不依赖 Dispatcher 的宿主启动任务。
75. **结论先于日志发布**：成功/失败结论与状态提交在同一临界区发布，日志提供程序阻塞不得推迟等待方观察到结论；新增真实子进程探针与进程级用例验证 `Application.Shutdown()` 的清理顺序。

用户确认（2026-12-04 第二十八轮复审整改，已批准实施）：

76. **Exit 同步等待泵消息**：同步等待只在存活 Dispatcher 线程上泵消息（嵌套帧 + 轮询），线程池调用方与已关闭 Dispatcher 仍阻塞等待；等待上限不变，超时仍发布可重放结论。依赖 Dispatcher 的启动续体与 UI 收尾在 Exit 返回前真正完成，而不是被跳过。
77. **Legacy 宿主释放尽力清理**：`LegacyWhiteboardPluginHost.DisposeAsync` 在 Dispatcher 不可派发时不再要求先 `UnloadAsync`，通过生命周期门闩完成非 UI 清理；正常路径仍以 `UnloadAsync` 为准（`DisposeAsync` 在 Dispatcher 可派发且未卸载时继续拒绝）。
78. **超时/失败结论全域先行**：Exit 等待在途停机超时、Exit 兜底直接释放超时与失败、强制释放超时与失败，全部在锁内发布结论后再写日志，阻塞日志不得推迟等待方。

用户确认（2026-12-04 第二十九轮复审整改，已批准实施）：

79. **Exit 不宣布所有权移交**：业务收尾与 UI 启动任务在 Dispatcher 存活时继续等待（Exit 的同步等待泵消息推进其续体）；只有 Dispatcher 开始/完成拆除时才按孤儿放弃（继续观察异常）。Exit 等待超时只发布可重放结论，停止与释放仍由在途任务独占。（取代决策 73、74 中「观察到 Exit 即放弃」的部分。）
80. **Exit 重入防护**：`_processExitObserved` 置位期间，关窗请求直接放行、不再启动停机或强制计时；`ShutdownAsync` 在 `Idle` 只认领 Exit 已认领的释放任务并重放结论，不在正被释放的宿主上重跑停机。
81. **Exit 兜底统一泵等待**：Exit 直接释放与在途等待都使用 `DispatcherSynchronousWait`，释放实现依赖 Dispatcher 时也能在预算内完成。
82. **Legacy 视图脱离仅在所属 Dispatcher 执行**：`Content` 的读取与修改都派发回控件 Dispatcher；Dispatcher 拆除时跳过整个 UI 分支，非 UI 清理不因跨线程异常被跳过。
83. **强退分支日志后置**：二次关窗期限到期时先提交超时结论、放行并投递关窗，再写诊断日志，不让日志提供程序位于强退的关键路径上。

用户确认（2026-12-04 第三十轮复审整改，已批准实施）：

84. **Exit 直接释放的对外结论独立于释放任务**：`_exitConclusion` 在认领释放时创建，超时/失败/成功都在锁内发布结论后完成；`ShutdownAsync` 在 `Idle` 且 Exit 已置位时等待结论而非原始任务，早到等待方不再永久挂起。
85. **直接释放路径同样禁止重入等待自身**：`DisposeHostOnProcessExit` 在释放期间持有 `_shutdownReentry`，释放实现调用 `ShutdownAsync` 立即失败。
86. **退出路径日志不阻塞退出**：Exit 同步路径上的诊断经线程池投递，日志提供程序阻塞不得拖住进程退出（可观察性让位于退出及时性）。
87. **收尾等待持续观察 Dispatcher 拆除**：拆除开始即放弃等待 UI 收尾（继续观察异常）并继续停止与释放，与启动分区的孤儿判定一致。
88. **Legacy 视图句柄清理仅在所属 Dispatcher 执行且失败可见**：`DetachAsync`/`DisposeAsync` 派发回控件 Dispatcher，无法派发计入清理错误；`DisposeAsync` 在清理错误非空时抛出。

用户确认（2026-12-04 第三十一轮复审整改，已批准实施）：

89. **Exit 不按执行上下文跳过等待**：`StartupActive` 会随 Dispatcher 排队的回调流到不在启动调用栈上的线程，不能作为「同步重入」的判据；`HandleExitDuringStartup` 一律登记清理并做有界泵消息等待。
90. **进程退出兜底清理**：真实启动栈内同步重入时泵消息无法推进等待方自身，`AppDomain.ProcessExit` 对未完成的共享清理再等一次预算，Dispatcher 已拆除时按 `UiStartupGrace` 完成停止与释放。
91. **取消即失败**：`DispatcherSynchronousWait` 对取消与失败统一抛 `AggregateException`，泵消息与阻塞分支语义一致。
92. **退出关键路径日志后移**：协调停机开始日志移入线程池工作任务；强制重试分支先完成结论再写日志。
93. **Legacy 视图引用一次读取**：挂接时把 `View` 读入宿主字段，卸载/释放不再读取可能被改写的 `Content`。

用户确认（2026-12-04 第三十二轮复审整改，已批准实施）：

94. **同步等待的期限停止不排在业务队列后面**：`DispatcherSynchronousWait` 改用线程池计时器 + `Send` 优先级投递结束嵌套帧，Normal 优先级持续工作时等待仍按期限返回。
95. **工厂期退出不启动宿主**：`HostFactory()` 返回后立即复核退出信号；命中即按启动失败清理（不启动宿主，由线程池共享任务停止与释放），不再登记永远等不到的启动续体。
96. **Legacy 门闩释放不依赖 Dispatcher**：卸载/释放清理链 `ConfigureAwait(false)`；UI 亲和操作在等待期间由 `AwaitUiOperationAsync` 观察拆除，拆除即放弃等待并记为清理失败，门闩在 `finally` 中释放。
97. **优雅失败先认领释放再写日志**：`HandleGracefulFailure` 在日志之前启动强制释放任务，阻塞日志不得推迟实际清理结束。

用户确认（2026-12-04 第三十三轮复审整改，已批准实施）：

98. **Exit 已认领退出时优雅失败仍由框架发起释放**：Exit 只等待在途工作、不另起释放，`HandleGracefulFailure` 把 `_processExitObserved` 已完成并入自动释放条件，避免「无人接管、宿主永不释放」。
99. **Legacy 卸载入口不要求 UI 线程亲和**：业务收尾在线程池执行，UI 亲和的停止/视图清理逐个派发回所属 Dispatcher，卸载可由收尾线程驱动。
100. **门闩等待识别被拆除的加载**：加载在途且其 Dispatcher 已结束时视为放弃（不会提交状态）；`LoadAsync` 抛错、`UnloadAsync`/`DisposeAsync` 静默返回，不等待永不释放的门闩。
101. **嵌套帧等待是协作式上限**：不抢占正在执行的 UI 回调，期限到时在回调返回后结束；该边界以契约测试固化，不作为精确到期的承诺。

用户确认（2026-12-05 第三十四轮复审整改，已批准实施）：

102. **二次关闭一次读齐状态与在途任务**：`Stopping`/`Disposing` 的判定与任务选取在同一临界区完成，`Completed` 直接放行关闭；避免后台完成释放后仍启动强制计时、窗口无人放行。
103. **被中断加载的资源由释放路径接管**：待定插件、视图句柄、取消源与 ALC 显式登记；UI 亲和清理无法确认时抛出「未确认清理」，首次结论重放，不报告成功。
104. **门闩等待后的加载回投所属 Dispatcher**：加载主体在控件 Dispatcher 上执行，跨线程判定只依据实际执行线程，不依据发起线程。
105. **Dispatcher 拆除后的插件停止/释放有界内联**：线程池内联执行并 5 秒有界等待；超时记失败并跳过后续释放，避免与仍在运行的停止并发。

用户确认（2026-12-05 第三十五轮复审整改，已批准实施）：

106. **Legacy 清理失败须重放**：卸载/释放未确认完成时保存结论，活动状态清空后的后续调用重放同一异常，不把「没有活动状态」当成清理成功；只有新插件完整提交状态才清除。
107. **门闩放弃按持有者判断、接管原子化**：登记实际持有者与所属 Dispatcher，只有「加载持有且其 Dispatcher 已结束」或中断接管已发生时才放弃等待；接管在锁内只发生一次，并发等待方共享同一次清理与结论。
108. **有界等待覆盖插件调用的同步阶段**：Dispatcher 已拆除分支把调用本身放入线程池任务，五秒上限对「返回 `Task` 前阻塞」同样生效。
109. **同步等待单次终态读取**：`DispatcherSynchronousWait` 先确认完成再观察失败/取消，期限为零与泵消息分支共用同一判定，避免把终态当成成功或仍在运行。

用户确认（2026-12-05 第三十六轮复审整改，已批准实施）：

110. **Legacy 接管共享唯一清理任务**：中断加载的接管在锁内认领一次并发布共享任务（线程池执行），并发等待方等待同一次清理、拿到同一失败实例，不得在「已认领、结论未出」的窗口里返回成功。
111. **回滚与接管互斥清理**：加载失败回滚在 `catch` 入口登记完成信号并移交待定资源；接管发现回滚已登记时只等结果、不再清理，回滚的未确认结论由接管路径原样返回。
112. **孤儿宽限按退出预算收缩**：退出触发的启动清理以 `StartupOrphanGrace` 从 `ForceExitTimeout` 派生宽限（低于默认 1 秒时取一半），保证停止与释放在退出额度内真正开始。

用户确认（2026-12-05 第三十七轮复审整改，已批准实施）：

113. **回滚信号只属于单次加载并携带结论**：`_loadRollbackCleanup` 是带清理结论的任务，回滚结束时按引用清除；接管只能等到本次加载（或在途回滚）的结论，上一次加载的回滚不得掩盖新一轮加载的待清理资源。
114. **先记录结论、再完成信号**：回滚清理失败在完成后信号前写入 `_unconfirmedCleanupFailure`，信号携带同一异常实例，接管不存在读到「已完成、无结论」的窗口。
115. **孤儿宽限始终占预算一半**：`StartupOrphanGrace` 取 `min(默认宽限, 预算/2)`，预算恰好等于默认宽限时同样给停止与释放留出额度。

用户确认（2026-12-05 第三十八轮复审整改，已批准实施）：

116. **Dispatcher 拆除后启动孤儿一律有界放弃**：UI 宽限到期后不区分分区，所有未完成的启动任务一并放弃并取消启动令牌（令牌传入 `host.StartModularHostAsync`），已完成的照常整体等待；Stop/Dispose 必须仍在退出额度内开始。
117. **清理所有权由门闩单次认领**：协调器注册与退出兜底通过 CAS 互斥，日志与协调器构造放在最后一次退出检查之前；认领失败时启动路径按启动失败清理，不得发布协调器。
118. **Legacy 中断接管绑定加载轮次**：门闩持有者携带 `LoadRound`，观察中断轮次与认领接管在同一临界区完成；被更新轮次取代的记录不认领，`LoadAsync` 重新等待，不把旧轮次的中断当成当前加载的终态。

用户确认（2026-12-05 第三十九轮复审整改，已批准实施）：

119. **取消回调不得阻塞清理**：孤儿放弃改用 `CancelAsync()`，取消回调在线程池执行、异常经返回任务观察；清理任务同步等待回调会耗尽退出预算并让宿主从未尝试停止。
120. **同步抛错的插件操作按已结束处理**：停止/释放在返回 `Task` 前抛错意味着没有在途任务，记录失败后仍继续后续释放；仅「已派发但随 Dispatcher 拆除无法确认完成」允许跳过释放。
121. **回滚清理错误保留在诊断中**：回滚发现的停止/视图清理/ALC 卸载失败作为内部 `AggregateException` 记录并写诊断，对外异常消息保持通用。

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
| 四轮 H1（同步释放） | 同步 `Dispose` 遇仅实现 `IAsyncDisposable` 的已解析服务会抛出并中断该容器剩余释放，句柄已清空引用无法补做 | `PluginServiceContainer.Dispose` 委托 `DisposeAsync().AsTask().GetAwaiter().GetResult()`；§5、§6、§8 新增语义说明与用例 |
| 四轮 H2（启动失败退订缺口） | 其他 `IHostedService` 的 `StartAsync` 失败时，框架协调器已完成挂接但不会进入 `StoppedAsync`，订阅残留 | 新增 `LifetimeSubscriptionRegistry` 统一所有权；`PluginAwareHost.MarkStartFailure` 与释放前直接退订；`FrameworkHostedLifecycleService` 挂接失败回滚退订；§2、§4、§6、§8 更新 |
| 四轮 H3（引用切断） | 保留 builder 时 `ModuleCatalog`/暂存注册仍持有插件模块，仅清空句柄不足以回收 ALC | `ModuleCatalog.ReleaseModules`、`ModuleRegistry` 装配失败清空、`FrameworkHostedLifecycleService.Dispose` 清空模块生命周期列表；新增保留 builder 的弱引用用例（正常释放与 `ConfigureServices` 失败两条） |
| 四轮 M（测试与转发） | `IKeyedServiceProvider` 未转发导致 `ModuleContext.Services` 按 key 解析抛异常；回滚释放失败覆盖原异常、启动任务顺序、订阅退订均未受测 | `PluginServiceContainer` 实现 `IKeyedServiceProvider`；§8 新增 keyed、顺序、回滚聚合、宿主启动失败退订用例 |
| 四轮修正（事实核对） | §2/§4/§6 称「Host 内部会自行停止已启动服务」，与 .NET 11 `Host.cs` 不符（失败分支仅记录并重抛） | §2、§4、§6、§11 按源码修正，并补充该路径的退订责任说明 |
| 四轮（待验证项） | 真实 `.deps.json` 部署包「共享程序集优先于目录解析」仍需发布形态验证；手写 deps.json 会原生崩溃，不入单测 | §8 末段说明保持不变，留部署集成用例 |
| 五轮 H1（UI 线程死锁） | 同步 `Dispose` 在 WPF UI 线程阻塞等待异步释放；插件释放续体若回到 Dispatcher 会死锁 | WPF 协调关机优雅路径改 `await DisposeAsync`；`Application.Exit`/强制退出兜底移入线程池执行；补充挂起型异步释放用例 |
| 五轮 H2（未启动宿主残留） | 构建成功但从未启动时框架协调器未被创建，模块目录未清空，保留 builder 仍钉住插件模块 | `PluginAwareHost` 清理时直接解析并清空 `IModuleCatalog`；新增未启动即释放的弱引用用例 |
| 五轮 H3（排序失败残留） | 依赖排序失败发生在目录创建前，暂存表仍持有已释放句柄的插件模块，且「可重试」不成立 | `ModuleRegistry.Discard` 丢弃暂存并禁止复用；`BuildModularHost` 插件失败分支调用；纯宿主排序失败保持可重试 |
| 六轮 H1（同步兜底死锁） | 二次关闭与 `Application.Exit` 仍同步阻塞 UI 线程；依赖 Dispatcher 的释放续体无法回流 | 二次关闭改走异步释放后再关闭；`Application.Exit` 有界等待（线程池执行、10s 超时后记录告警继续退出）；文档不再宣称兜底已消除死锁 |
| 六轮 H2（失效 builder 再装载） | `Discard` 只清当次暂存；`AddStartupPlugins` 仍会先发现并装载新插件，登记到不可构建的 builder 上且无释放路径 | `ModuleRegistry.EnsureUsable` 在 `Add` 与插件发现前拒绝失效 builder；新增插件排序失败用例（回收断言 + 再装载被拒） |
| 七轮 H1（二次关闭提前完成） | 释放挂起期间的二次关闭会先置 `Completed` 并关闭窗口，宿主仍在释放 | `CoordinatedShutdown` 引入 `Disposing`：重复关闭继续取消，释放返回后才 `Completed` |
| 七轮 H1 复核（可控退出提前返回） | `ShutdownAsync` 在 `Stopping`/`Disposing` 时直接返回，调用方可在清理完成前退出 | 关窗与可控退出共享同一个在途停机任务；新增在途停机等待用例 |
| 七轮 H2（Exit 兜底异常外泄） | `Task.Wait` 抛出的 `AggregateException` 无人捕获，异常回到退出回调 | Exit 兜底捕获失败与超时并记录日志，不在退出回调上抛 |
| 七轮 H3（配置回调重入） | 配置回调可重入终结 builder，回调后直接发现会把新插件登记到失效 builder；成功装配后的 builder 同样会登记出宿主不拥有的句柄 | `EnsureUsable` 同时拒绝失效与已装配 builder；`AddStartupPlugins` 回调后复检；新增重入与成功装配用例 |
| 七轮 H4（强制退出无上限） | 二次关闭承诺「再次关闭强制退出」，但释放挂死时窗口永远无法关闭 | 新增 `ForceExitTimeout`（默认 10s）：超时记录告警、跳过剩余等待并关闭；新增挂死释放用例 |
| 七轮 H4 复核（同步阻塞先行） | 先在 UI 线程启动释放再计时：同步 `Dispose` 或首次挂起前的阻塞会让计时与关窗都无从进行 | 强制释放改为线程池执行；新增同步阻塞 `Dispose` 的关窗用例 |
| 七轮 H5（日志悬挂） | 共享停机任务的日志调用在 `try` 外或先于设置完成信号，日志提供程序抛异常会让等待者永久挂起 | 停机路径日志经安全封装吞掉异常；完成信号在释放结果确定后无条件设置 |
| 七轮 H6（可控退出线程） | 后台线程调用 `ShutdownAsync` 会在调用线程启动业务收尾并并发改停机状态 | 调度到 UI Dispatcher 后推进；新增后台调用用例 |
| 七轮 M2（同步释放契约） | 同步 `Dispose` 统一阻塞等待异步释放，对同时实现两种接口的服务改变了旧路径语义 | 在同步入口标注线程契约与不支持场景；WPF 停机路径只走异步释放 |
| 七轮 M（测试缺口） | 缺 Dispatcher 亲和释放、释放挂起时二次关闭、可控退出与 Exit 失败路径用例 | WPF 测试新增八个探针用例；`WpfApplicationLifecycle.ShutdownAsync` 可控退出入口 |
| 六轮（测试缺口说明） | 真实 STA + Dispatcher 的释放回归仍缺；现有挂起型探针只验证同步入口等待异步完成 | §8 保留该缺口说明；WPF 侧以异步路径 + 有界兜底收敛风险，后续补 WPF 集成用例 |
| 七轮复核 P1（在途优雅停机无界） | 首次关窗进入 `Stopping` 后若释放一直不返回，二次关闭只取消窗口、无放行路径 | 二次关闭对在途任务计时，超时放行关窗且不重复释放；在途任务后台继续并观察失败；新增对应 WPF 用例 |
| 七轮复核 P2（普通 `Build` 冻结集合） | 配置回调内直接 `Build()` 后插件注册写入已冻结集合，句柄无宿主负责释放 | `EnsureBuilderAcceptsRegistrations` 检测 `Services.IsReadOnly` 并拒绝；新增冻结集合用例 |
| 七轮复核 M（超时上限校验） | `ForceExitTimeout` 只校验正值，超出 `Task.Delay` 范围的值在强制退出时才暴露 | 启动时校验为 `(0, uint.MaxValue - 1 ms]` |
| 八轮 P1（连续关闭绕过时限） | 强制退出计时开始后，第三次关闭直接放行窗口，绕过等待上限 | 放行与计时分离（`_closeAllowed`）；计时未到保持取消；新增三次关闭用例 |
| 八轮 P1（Exit 与 StopAsync 并发） | 强制关窗后 `Application.Exit` 兜底在 `_hostDisposed=false` 时另起释放，可能并发访问仍在停止的模块，并追加满额等待 | Exit 兜底识别在途停机所有权，只做有界等待；强制放行后不再追加等待；新增 Stop 挂起 + Exit 用例 |
| 八轮 P2（可控退出假成功） | 强制释放超时/失败仍在 `finally` 置成功，`ShutdownAsync` 调用方误以为清理完成 | 强制任务以异常结束；关窗路径 `TryDisposeAfterFaultAsync` 吞掉继续关闭；新增超时传播用例 |
| 八轮 P2（装配中重入） | `Materialize` 取快照后才调用模块 `ConfigureServices`，期间装载的插件不在快照内，返回普通 Host 无人释放 | 调用模块代码前置「装配中」，`EnsureUsable` 拒绝；纯宿主排序失败仍可重试；新增装配中重入用例 |
| 九轮 P1（重复可控退出假成功） | `Completed` 状态直接返回，强制释放超时/失败后第二次调用报成功；`_hostDisposed` 在释放开始即置位，失败被当成已释放 | 独立保存停机结论并在 `Completed` 重放异常；`_hostDisposed` 只在成功后置位；新增重复调用与释放失败重试用例 |
| 九轮 P1（`GetDescriptor` 重入） | 「装配中」标志在读取模块描述之后设置，描述回调可装载插件并绕过保护 | 标志前移到取快照后，覆盖描述读取、排序与配置；新增描述回调重入用例 |
| 九轮 P2（首次关闭同步阻塞） | 仅实现 `IDisposable` 的宿主首次关闭在 UI 线程同步释放，Dispatcher 冻结、强制退出计时无法启动 | 同步释放移到线程池执行；新增首次关闭同步阻塞用例 |
| 九轮 P2（Exit 提前跳过） | `_forceCloseRequested` 为真即跳过等待，计时未到期时 `Application.Shutdown()` 可提前退出 | Exit 按剩余时限等待，`_closeAllowed` 后才跳过；新增计时未到期 Exit 用例 |
| 十轮 P1（`IAsyncDisposable` 冻结 Dispatcher） | 默认 DI 的 `DisposeAsync` 在首次挂起前内联执行同步服务 `Dispose`，Generic Host/插件宿主在 UI 线程释放仍会冻结 Dispatcher；原用例只覆盖仅实现 `IDisposable` 的宿主 | `DisposeHostOnceAsync` 对所有宿主经 `Task.Run` 释放，线程契约写入注释与 §5；新增真实 DI 容器首次挂起前同步阻塞用例 |
| 十轮 P1（重试空操作改写失败） | 默认 DI 首个服务抛错后作用域已标记释放，二次释放可能不补齐却正常返回；原实现清空 `_shutdownFailure` 导致后续 `ShutdownAsync` 假成功 | 新增 `_disposeFailure` 并保留首次失败结论，强制任务以该异常结束；扩展 Flaky 用例断言重复调用仍失败 |
| 十轮 P2（在途失败跳过释放） | 计时期间 `Task.WhenAny` 只区分完成/超时，在途停机先失败时直接放行关窗，未尝试释放 | `ForceCloseAfterDeadlineAsync` 识别在途失败，在剩余额度内 `DisposeAfterFaultAsync` 后再放行；新增对应 WPF 用例 |
| 十轮 P2（Exit 等待上限溢出） | `ForceExitTimeout` 允许到 `uint.MaxValue - 1` 毫秒，传给 `Task.Wait(TimeSpan)`（上限 `int.MaxValue` 毫秒）会抛未捕获的 `ArgumentOutOfRangeException` | `WaitForInFlightShutdown` 将等待额度截断为 `ExitDisposeTimeout`（10s） |
| 十一轮 P1（构建重入夺所有权） | `Materialize` 不拒绝重入：`GetDescriptor`/`ConfigureServices` 内再次构建可让内层先成功返回插件宿主，外层失败后的清理释放内层正在使用的状态 | `BuildModularHost` 在拥有清理责任的 `try` 之前调用 `ModuleRegistry.EnsureNotMaterializing`；新增重入构建用例 |
| 十一轮 P2（期限超时等待方永久挂起） | 强制关窗到期只记录日志，等待 `_gracefulTask` 的 `ShutdownAsync` 调用方永远等不到完成 | 新增 `_gracefulCompletion`/`_deadlineTimeoutPublished`：发布 `TimeoutException` 给等待方，状态保持 `Stopping`（清理所有权不变），迟到的完成不改写结论 |
| 十一轮 P2（重入误报成功） | 停机回调内重入 `ShutdownAsync` 静默返回，推荐用法可在宿主停止前退出 | 重入改为抛 `InvalidOperationException` |
| 十一轮 P2（释放线程契约破坏 UI 亲和） | 优雅释放无条件移入线程池，依赖 UI 线程的同步 `Dispose` 从可用变为跨线程访问失败，公共 API 未说明 | 线程契约与迁移方式写入 `WpfApplicationLifecycleOptions` 公共文档与 `ShutdownAsync` 注释 |
| 十二轮 P1（强制关窗先于释放结论） | 优雅停机在期限内失败后，共享强制释放任务重开完整 `ForceExitTimeout`：窗口按剩余时间关闭，等待方却要再等一个完整窗口；关窗同时结束 Dispatcher 时结论可能永远无法发布 | `ForceCloseAfterDeadlineAsync` 用剩余窗口启动强制释放并共用同一截止时间；期限先到时在放行关窗前 `PublishForcedDeadlineTimeout`；新增组合用例（停机失败 + 释放挂起，窗口关闭后 1s 内收到 `TimeoutException`） |
| 十二轮 P1（二次构建释放首个宿主插件） | 已装配 builder 二次构建仍进入清理分支，释放首个宿主持有的同一份 `pluginState`，插件容器与服务映射失效 | `BuildModularHost` 在清理区之前调用 `ModuleRegistry.EnsureNotMaterialized`；新增用例断言首个宿主仍可启动、解析插件服务并正常释放 |
| 十三轮 P1（同步阻塞停止冻结 Dispatcher） | 宿主停止在 UI 线程执行：`StopAsync` 在返回任务前同步阻塞时，第二次关闭无法进入，`ForceExitTimeout` 计时无从启动 | `RunGracefulShutdownAsync` 用 `Task.Run` 执行 `StopModularHostAsync`；`BeforeHostStopAsync` 保持 UI 线程并写入「不得同步阻塞」契约；新增同步阻塞停止用例 |
| 十三轮 P2（迟到失败失去释放路径） | 期限超时发布且窗口放行后，在途停机迟到的失败直接返回，宿主不再被释放；`ShutdownAsync` 只重放超时 | 在途任务在停止失败后发起一次尽力释放；新增 `RecordShutdownResult` 保证超时结论不被改写，`Disposing` 等待后重放超时；新增「迟到失败仍释放」用例 |
| 十三轮 P2（启动失败释放留在 UI 线程） | 启动失败路径在 UI 线程直接 `DisposeAsync`，同步阻塞的首个服务释放会冻结 Dispatcher，失败提示与退出都无法进行 | 启动失败清理改用线程池释放；新增「启动失败 + 同步阻塞释放」用例 |
| 十三轮 P2（发现期间构造重入） | 最后一次校验在 `Discover` 之前，构造函数重入构建后运行时被登记到已装配 builder，无宿主负责释放 | 发现返回后复查 builder，拒绝时 `runtime.Dispose()`；新增构造函数重入用例 |
| 十四轮 P1（清理续体依赖已结束的 Dispatcher） | `await Task.Run(...)` 仍捕获 UI 上下文：强制关窗后应用退出、Dispatcher 结束时，停止后的释放续体被丢弃，宿主永远不释放 | `RunGracefulShutdownAsync` 把停止与释放放进同一个线程池工作任务（`HandleGracefulFailure`/`DisposeAndPublishAsync`），业务收尾完成后 `ConfigureAwait(false)`；新增「Dispatcher 真正结束」用例 |
| 十四轮 P2（重入关窗被当成强制退出） | 释放回调经 Dispatcher 请求关窗，关闭处理器不检查重入标记，启动强制退出计时，可能未经用户确认提前关窗 | 关闭处理器在 `Stopping`/`Disposing` 分支识别 `_shutdownReentry`：取消关闭、不启动计时；新增释放回调关窗用例 |
| 十四轮 P2（超时后重复提示） | 二次关闭触发强制关窗后，等待共享任务的处理器仍弹出「请再次关闭」 | 期限结论已发布时不再弹窗，保留日志与调用方可观察的异常 |
| 十五轮 P1（启动期退出假成功） | 协调器在宿主启动与 `ShellFactory` 之后才注册；启动期间 `ShutdownAsync` 查不到协调器直接返回，调用方随后 `Application.Shutdown()` 时宿主未被清理 | `RunAsync` 首次异步等待前登记 `ApplicationStartupGate`；退出请求等待注册结果（启动失败则启动路径已清理）；新增启动期退出与启动失败退出用例 |
| 十五轮 P2（强制接管后结论不一致） | 优雅失败发生在强制计时中时，已在等待的调用方可能抛原始异常，而关窗后的调用方收到 `TimeoutException`——同一停机两种结论 | 优雅阶段异常改存 `_gracefulFailure` 只作诊断；`Stopping`/`Faulted`/`Disposing` 的等待方都等待同一份强制释放结论；新增「已在等待 + 超时」与「已在等待 + 释放成功」用例 |
| 十五轮 P2（启动失败停止冻结 UI） | 启动失败路径虽把释放移出 UI 线程，仍在 UI 线程调用 `StopModularHostAsync`；同步阻塞的模块 `StopAsync` 冻结 Dispatcher | 回滚的停止与释放一并移入线程池；新增「启动失败 + 同步阻塞停止」用例 |
| 十六轮 P2（启动清理失败假成功） | 启动失败路径的释放异常只写日志，`FailWithoutCoordinator` 仍让等待方正常返回，无法区分「已释放」与「释放失败」 | 门闩结果携带清理异常，`ShutdownAsync` 随即将它抛给等待方；新增「启动失败 + 释放失败」用例 |
| 十六轮 P2（日志异常跳过清理） | 启动失败路径在清理前与停止失败后直接调用日志，提供程序抛异常会跳过释放与门闩完成，等待方永久挂起 | 日志经安全封装；门闩在 `finally` 中发布所有终结路径；新增「启动失败 + 生命周期日志抛异常」用例 |
| 十六轮 P2（期限与失败交错丢结论） | `HandleGracefulFailure` 先改 `Faulted` 再发布在途结论，期限计时器可能在此间跳过超时发布，窗口放行而等待方收不到结论、也无人接管释放 | 状态转换与结论发布同临界区；强退已请求或期限已发布时立即按剩余额度发起尽力释放；`ShutdownAsync` 接管路径共用剩余额度 |
| 十六轮 P2（Exit 在途失败漏释放） | `Application.Exit` 等待的在途停机以失败结束后直接返回，没有其他接管者时宿主永远不释放 | Exit 兜底在在途任务结束后检查未释放状态，按有界预算接管一次释放；新增对应 WPF 用例 |
| 十七轮 P1（Exit 与强制停机并发释放） | Exit 兜底与强制释放各自检查 `_hostDisposed` 后分别启动释放，第一次未完成时同一宿主收到两次 `Dispose`/`DisposeAsync` | 释放改为单一共享任务（`_disposeTask`），所有入口在同一把锁下认领；只有上次尝试失败结束后强制路径才可重试；新增「阻塞型释放计数为 1」用例 |
| 十七轮 P2（日志工厂解析失败跳过清理） | 启动失败路径在取日志器时抛非 `ObjectDisposedException` 异常，清理被跳过、宿主未尝试停止或释放 | `GetLogger` 捕获所有异常回退 `NullLogger`；新增「服务解析抛异常仍停止与释放」用例 |
| 十七轮 P2（Dispatcher 结束后结论丢失） | 后台调用 `ShutdownAsync` 一律投递 Dispatcher，Dispatcher 已结束时调度被取消，调用方看不到已发布的停机结论 | `RunOnUiDispatcherOrReplayAsync` 在调度取消时于调用线程推进停机；新增独立 Dispatcher 关闭后的重放用例 |
| 十八轮 P1（Exit 追加完整窗口） | 强制释放已超时后 `Application.Exit` 仍按固定 `ExitDisposeTimeout` 等待在途释放，进程被额外拖住最多 10 秒 | Exit 等待额度截断到强制关窗/强制释放的剩余期限，已到期直接退出；新增「强制释放超时后 Exit」耗时用例 |
| 十八轮 P1（派发后 Dispatcher 结束挂起） | 后台调用 `ShutdownAsync` 已派发到 UI，Dispatcher 在等待共享任务期间结束，回到 UI 的续体被丢弃，调用方永久挂起 | `ShutdownAsync` 等待共享完成信号一律 `ConfigureAwait(false)`；新增「派发后 Dispatcher 结束仍发布结果」用例 |
| 十八轮 P2（退出后结论丢失） | `Application.Exit` 后 WPF 清空 `Application.Properties`，退出后的公开 `ShutdownAsync` 走「从未启动」分支静默成功，丢失已发布失败 | 协调器/门闩改存与 `Application` 弱关联的弱引用表；新增「Properties 清空后重放失败」用例 |
| 十八轮 P2（后置失败触发第二条清理路径） | 协调器已注册后后置初始化异常（含日志抛错）落入启动失败分支，直接停止/释放宿主，可能与关窗、可控退出并发清理 | 注册即清理所有权边界：注册后启动失败分支只记录并返回；后置日志经安全封装；新增「后置失败且日志抛错不清理」用例 |
| 十九轮 P1（超时发布竞态） | `PublishDeadlineTimeout` 先 `TrySetException` 后写标志，线程池续体读到旧值把超时误判成优雅失败，可能在 `StopAsync` 在途时另起释放 | 状态与结论先提交再唤醒；`DisposeAfterFaultAsync` 复核优雅任务在途时不得接管；强制释放结果发布共用同一把锁 |
| 十九轮 P1（强制释放等待依赖 Dispatcher） | `RunForcedDisposeAsync`/`ForceCloseAfterDeadlineAsync` 在 UI 线程启动并捕获上下文，Dispatcher 结束后即使释放已完成也发布不出结论 | 等待一律 `ConfigureAwait(false)`；新增「强制释放期间 Dispatcher 结束」用例 |
| 十九轮 P2（Exit 接管无终态） | Exit 直接释放只认领任务与记日志，退出后公开 `ShutdownAsync` 会重新推进停机（后台跑 `BeforeHostStopAsync`、对已释放宿主 `StopAsync`） | Exit 结束后发布可重放终态（成功/失败/超时）；新增「Idle 接管后只重放」用例 |
| 二十轮 P1（启动期退出无人接管） | Exit 订阅在宿主启动与 Shell 创建之后才建立，期间程序化退出没有任何处理器：宿主不清理、启动门闩不完成，等待方永久挂起 | Exit 兜底先于任何异步等待订阅，登记标记并发布「清理未确认」结论；启动续体复核标记后转入失败清理；新增启动期退出用例 |
| 二十轮 P1（Exit 等到期后静默返回） | Exit 等在途停机超时后只记日志返回，状态仍 `Stopping`、在途任务未完成，退出前等待的与退出后重放的调用方都永久挂起 | 新增 `PublishExitWaitTimeout`：发布可重放 `TimeoutException`，清理所有权留在在途任务；新增挂起停机 + Exit 用例 |
| 二十轮 P2（同一停机两种结论） | 优雅失败后等待方续体尚未运行、强制释放又超时：先到的调用方重抛原始停机异常，后到的收到 `TimeoutException` | 各等待分支经 `ReplayTaskFailureAsync` 重放已发布结论（锁内读取），在途任务异常仅在无发布结论时抛出 |
| 二十一轮 P1（超时后接管释放） | 期限/Exit 超时把「对外结论」任务标为失败，强制关窗与 Exit 兜底据此把「结论已结束」误判为「停止已结束」，在 `StopAsync` 仍在运行时另起释放 | 新增 `_gracefulWork` 记录实际工作；`DisposeAfterFaultAsync`、关窗接管与 Exit 等待一律以实际工作是否在途为准；停机管线内部显式跳过守卫；新增「停机关闭后 Exit 不进入释放」用例 |
| 二十一轮 P1（启动退出清理依赖 UI 续体） | 真实退出发生在宿主已启动、异步 `ShellFactory` 未完成时，Dispatcher 结束后启动续体不再运行，停止与释放都不会执行 | Exit 兜底在宿主已创建时后台接续清理（等宿主启动任务结束、共享清理认领），有界阻塞 Exit 事件；启动回调内部触发仍交给启动路径；新增不需要 Dispatcher 的清理用例 |
| 二十一轮 P2（构造即移交） | 协调器对象已构造但尚未注册时失败（如 `ShellFactory` 返回 `null`），外层按「清理已移交」返回，既不清理宿主也不完成门闩 | 所有权以 `ApplicationStartupGate.Register` 成功为条件；`ShellFactory` 返回 `null` 按启动失败处理；挂接中途失败撤销已挂接处理器；新增 `null` Shell 用例 |
| 二十二轮 P1（启动未结束就释放） | Exit 兜底只按固定预算等启动任务，等待超时后与仍在运行的启动逻辑（含未跟踪的 `ShellFactory`）并发停止并释放同一宿主 | 后台清理改等 `StartupSettled`（启动工作真正结束），等待上限只约束 Exit 事件阻塞；新增「启动未结束不停止宿主」用例 |
| 二十二轮 P1（清理未发布门闩） | 启动失败清理被一次性认领后，结论依赖 UI 续体发布；真实 Exit 先结束时续体被丢弃，门闩永不完成，等待 `ShutdownAsync` 的调用方挂起 | 清理任务自身发布门闩结论（`RunCleanupAsync`），额度耗尽由 Exit 处理器发布可重放超时；新增「启动未结束、额度耗尽仍得结论」用例 |
| 二十二轮 P1（二次关窗提前放行） | `ForceCloseAfterDeadlineAsync` 以 `inFlight.IsFaulted` 判断清理失败，但 `_gracefulWork` 在 `finally` 中始终成功完成，优雅失败后的强制释放被跳过、窗口提前关闭 | 改看 `IsHostDisposed()`：未释放则在剩余额度内等待接管释放，完不成再发布超时放行；新增「强制释放阻塞期间窗口不关闭」用例 |
| 二十三轮 P1（启动清理依赖 UI 续体） | 后台清理只等 `StartupSettled`，该信号依赖 UI 续体发布；Dispatcher 关闭后续体被丢弃，即使启动任务已在后台完成，宿主也不会被停止或释放 | 登记实际启动任务（`TrackStartupWork`）先等其结束，再等 `StartupSettled` 或 Dispatcher 结束二者之一；新增「续体被丢弃仍清理宿主」用例 |
| 二十三轮 P1（Exit 改写已发布失败） | 首次释放失败后强制重试成功，Exit 在重试期间等待到其结束，经 `_hostDisposed` 已置位把退出终态发布为成功，覆盖首次失败结论 | 新增 `_conclusionCommitted`：首次终态发布即提交，Exit 等路径不得改写；新增「Exit 与重试重叠仍重放原始失败」用例 |
| 二十三轮 P2（同步等待越界） | 配置允许的 `ForceExitTimeout` 超过 `Task.Wait(TimeSpan)` 的 `int.MaxValue` 毫秒上限，启动期 Exit 直接抛出 `ArgumentOutOfRangeException` 并跳过门闩结论发布 | `ClampSynchronousWait` 截断同步等待预算；新增大预算不抛越界用例 |
| 二十四轮 P1（UI 线程停机续体丢失） | 从 UI 线程调用 `ShutdownAsync`，`CheckAccess()` 真分支捕获 Dispatcher；停机完成前 Dispatcher 关闭，协调器已发布结论但调用方任务永不完成 | 公开入口与 `CheckAccess` 分支改用 `ConfigureAwait(false)`；新增「UI 线程发起、Dispatcher 关闭后仍完成」用例 |
| 二十四轮 P1（孤儿启动任务挂住清理） | 异步 `ShellFactory` 的续体依赖 Dispatcher，Dispatcher 关闭后其任务永不完成，后台清理等待登记任务时永远走不到停止与释放 | 合并等待「任务空闲 + 启动已结束」或 Dispatcher 结束（`WaitStartupIdleOrDispatcherShutdownAsync`）；新增「孤儿启动任务仍清理宿主」用例 |
| 二十四轮 P2（首次失败后重试超时结论不一） | 首次释放失败已提交，强制重试超时仍以 `TimeoutException` 结束共享任务：在途等待方收到超时，稍后重放收到首次失败 | `PreferCommittedConclusion`/`GetCommittedFailure` 让强制重试与 Exit 发布、重放路径优先已提交结论；新增「首次失败 + 重试超时」一致性用例 |
| 二十五轮 P1（Dispatcher 结束即停止宿主） | 等待循环在检查登记的宿主启动任务之前因 `HasShutdownFinished` 直接返回，仍在启动的宿主被并发 Stop/Dispose | 启动任务分区：宿主启动任务任何情况下都等完，仅 UI 启动任务（Shell 创建）在 Dispatcher 结束后放弃；新增「宿主启动未结束不停止」用例 |
| 二十五轮 P1（残留启动上下文跳过清理） | Exit 回调恢复入队时的执行上下文，`StartupActive=true` 只是残留；据此只为门闩发布超时、不登记清理，启动续体被丢弃时宿主无人释放 | Exit 兜底在宿主已创建时一律登记共享清理（等待宿主启动结束），携带上下文时只登记不阻塞，`StartupActive` 仅保留在 `ShutdownAsync` 自等待拒绝；新增「残留上下文仍登记清理」用例 |
| 二十五轮 P1（应用退出时清理依赖 UI 续体） | `Application.Shutdown()` 忽略窗口取消并在同步阻塞的 Exit 回调中等待清理；业务收尾在 UI 线程启动时其 `await` 续体排进 Dispatcher、永远不会被推进，宿主一次 Stop/Dispose 都不执行 | 业务收尾、停止与释放整条管线移入线程池（`RunGracefulShutdownAsync` 以 `Task.Run` 执行）；新增「Dispatcher 结束仍完成收尾与释放」用例 |
| 二十六轮 P1（收尾破坏消费者 UI 契约） | 业务收尾移入线程池后，Spike 的 legacy 插件卸载（要求视图所属 Dispatcher）与 WhiteBoard.Client 的状态文字更新在池线程直接失败，首次关窗即停机失败 | 两个消费者改为 `Dispatcher.InvokeAsync` 调度并在 Dispatcher 已开始关闭时跳过；新增「收尾经 Dispatcher 调度仍在 UI 线程执行并完成停止」用例 |
| 二十六轮 P1（启动捕获 UI 上下文） | 宿主启动在 UI 线程调用，`StartAsync` 捕获 UI 上下文；真实退出阻塞 Dispatcher 后启动任务永不完成，清理被强制等它而永远到不了停止与释放 | 宿主启动移入线程池（`Task.Run`），选项文档写入启动线程契约；新增「宿主启动不捕获 UI 同步上下文」用例 |
| 二十六轮 P2（Shell 工厂后台阶段与释放并发） | Dispatcher 结束即放弃 UI 启动任务，而 Shell 工厂可能仍有后台阶段在访问宿主，容器被并发释放 | Dispatcher 结束后保留 `UiStartupGrace`（1 秒）有界等待，过后按孤儿放弃；新增「后台阶段在途不释放」用例 |
| 二十六轮建议（清理等待续体积累） | 等待循环每 25ms 为同一批挂起任务重建 `Task.WhenAll`，永不完成的任务上持续积累续体 | 改为轮询 `IsCompleted`，不挂续体 |
| 二十七轮 P1（Exit 期间 UI 收尾卡住停止） | 直接调用 `Application.Shutdown()` 时 Exit 回调同步阻塞 Dispatcher，业务收尾的 UI 续体永远不返回，优雅管线等到超时也不停止与释放宿主 | 协调器观察 Exit（`_processExitObserved`）：放弃等待收尾、直接停止与释放，Exit 有界等待内完成清理；新增「Exit 期间收尾挂起仍停止宿主」直测用例 |
| 二十七轮 P1（Shell 启动期退出清理推迟） | Shell 启动期间退出，清理要等 Dispatcher 结束后才开始（或依赖已冻结的 UI 续体），停止与释放可能晚于进程退出 | `StartupExitSignal.AbandonUiStartup`：Dispatcher 存活且启动未落定时放弃 UI 启动分区，清理只等宿主启动任务；新增对应 WPF 用例 |
| 二十七轮 P2（结论解除晚于日志） | 停机成功/失败结论在日志之后才发布，日志提供程序阻塞会推迟等待方观察到结论 | `DisposeAndPublishAsync` 把结论 `TrySetResult`/`TrySetException` 与状态提交放进同一临界区，日志后置；新增「日志阻塞不推迟结论」用例 |
| 二十七轮 M（顺序只靠模拟验证） | 真实 `Application.Shutdown()` 的同步阻塞与 Exit/OnExit 顺序无法在模拟测试中复现（实测 Exit 事件在 `Application.OnExit` 内触发） | 新增子进程探针 `tests/Axinyp.AppFramework.Wpf.LifecycleProbe` 与进程级用例（application-shutdown / shutdown-during-startup / close） |
| 二十八轮 P1（启动期退出等 Dispatcher 续体死锁） | 宿主启动任务在等排回 Dispatcher 的续体（如 `WpfLocalizationStartupTask`）时，Exit 阻塞消息泵，清理等启动结束只能等满额度；消费者的 UI 收尾同样被搁置 | 新增 `DispatcherSynchronousWait`：存活 Dispatcher 线程上同步等待泵消息（嵌套帧 + 25ms 轮询），接入 `HandleExitDuringStartup` 与 `WaitForInFlightShutdown`；探针新增 `exit-during-host-startup` 场景，`application-shutdown` 断言收尾真正完成 |
| 二十八轮 P1（跳过 legacy 卸载致释放失败） | Spike 在 Exit 期间跳过 legacy 插件卸载，DI 释放时 `DisposeAsync` 因「未先 UnloadAsync」必然抛错，停机失败 | `LegacyWhiteboardPluginHost.DisposeAsync` 改为尽力卸载（门闩 + 非 UI 清理），Dispatcher 可派发且未卸载时仍拒绝；新增「退出等待超时结论先于阻塞日志」等配套用例覆盖释放路径 |
| 二十八轮 P2（超时分支结论晚于日志） | Exit 等待在途停机超时、Exit 兜底直接释放、强制释放超时/失败仍先写日志再发布结论 | 全部改为锁内发布结论后再写日志；新增「退出等待超时结论先于阻塞日志」用例 |
| 二十八轮建议（仅模拟覆盖 Exit 时序） | P1 建议补 Host 启动中退出的进程探针 | 探针新增 `exit-during-host-startup`（Dispatcher 亲和宿主服务）与进程级用例，断言启动完成先于停止/释放/退出 |
| 二十九轮 P1（Legacy 兜底释放跨线程访问控件） | 后台线程进入尽力卸载时先读取 `pluginHost.Content` 再检查 Dispatcher，触发跨线程异常；此时宿主状态已清空，重试也无法补做插件停止、句柄释放与 ALC 卸载 | 视图脱离的读取与清空都派发到控件所属 Dispatcher（同线程内联/跨线程 `InvokeAsync`，拆除时跳过 UI 分支），失败只记入清理错误不阻断非 UI 清理；新增「后台线程释放仍完成视图脱离」用例 |
| 二十九轮 P1（Exit 把仍在运行的启动/收尾当已停止） | Exit 期间泵消息仍会推进 UI 续体，被「放弃」的收尾与启动可与停止/释放并发；`BeforeHostStopAsync` 观察到 Exit 即继续停止，但不取消也不等待收尾 | 删除 `AbandonUiStartup` 与 Exit 触发的收尾放弃：Dispatcher 存活时继续等待启动与收尾，仅拆除后按孤儿放弃；Exit 超时只发布结论、不宣称已交出清理；用例改为断言「收尾未结束前不停止/释放」 |
| 二十九轮 P1（Exit 直接释放阻塞 Dispatcher） | `DisposeOnExitBounded` 仍用 `attempt.Wait`，释放实现经 `InvokeAsync` 回 UI 时与 Exit 互等到预算耗尽；泵消息期间重入的关窗/停机请求还可能再启动一次停机 | 统一改用 `DispatcherSynchronousWait`；`OnShellClosing` 在 Exit 已置位时直接放行关闭，`ShutdownAsync` 在 `Idle` 只重放 Exit 的释放任务；新增「UI 线程 Exit 泵消息完成 Dispatcher 亲和释放」用例与 `exit-during-stop-failure` 进程探针 |
| 二十九轮 P2（二次关窗期限发布依赖同步日志） | `ForceCloseAfterDeadlineAsync` 超时分支先写告警再发布超时；日志提供程序阻塞时窗口关闭与等待方结论都被推迟 | 先发布超时结论、标记放行并投递 `CloseShellSafely`，最后写日志 |
| 三十轮 P1（Exit 直接释放超时未唤醒等待方） | `DisposeOnExitBounded` 超时只更新终态，退出期间重入的 `ShutdownAsync` 仍等待永不结束的共享释放任务；释放实现重入 `ShutdownAsync` 还会等待自身 | 新增 `_exitConclusion` 与 `CompleteExitConclusion`，`ShutdownAsync` 在 `Idle` 分支等待结论；`DisposeHostOnProcessExit` 设置 `_shutdownReentry`；新增「直接释放超时可唤醒等待方」「释放回调重入被拒绝」用例 |
| 三十轮 P1（Legacy 视图句柄跨线程清理且失败被吞掉） | `DetachAsync`/`DisposeAsync` 仍在后台线程执行（真实句柄会修改 WPF 控件），异常只写 Debug，宿主仍报告释放成功 | 句柄清理经 `InvokeOnDispatcherAsync` 派发回所属 Dispatcher（无法派发记为清理失败）；`DisposeAsync` 清理错误非空时抛出；夹具以 `-off-ui` 后缀记录错线程，「后台线程释放」用例可检出跨线程 |
| 三十轮 P1（Exit 超时后同步日志可无限拖住退出） | Exit 线程发布结论后同步写日志，提供程序阻塞时进程退出被无限期挂住 | 新增 `LogExitWarning`/`LogExitError` 投递到线程池；「退出等待超时」用例改为断言日志仍阻塞时 Exit 已返回 |
| 三十轮 P2（收尾开始后 Dispatcher 拆除使管线永挂） | 只在调用 `BeforeHostStopAsync` 后检查一次 Dispatcher；收尾挂起在 UI 续体上后拆除，管线永远等不到 `StopAsync` 与释放 | 新增 `AwaitTeardownAsync` 在等待期间按 50ms 轮询观察拆除，拆除即放弃等待并继续停止与释放；新增「收尾卡在已拆除 Dispatcher 仍完成停止与释放」用例 |
| 三十一轮 P1（Exit 携带启动上下文提前返回） | `Dispatcher.InvokeAsync` 会恢复入队时的执行上下文，启动期 `AsyncLocal` 流进 Dispatcher 回调；`StartupActive` 为真即只登记不等待，退出可在清理完成前继续 | 删除按上下文跳过的分支，一律有界泵消息等待；新增 `shutdown-during-startup-context` 探针场景与进程级用例 |
| 三十一轮 P1（真实启动栈重入无清理兜底） | 删除跳过分支后，启动回调内同步 `Shutdown()` 的等待方就是启动任务自身，泵消息无法推进，清理得不到执行 | 新增 `AppDomain.ProcessExit` 兜底 `FlushCleanupOnProcessExit`，Dispatcher 拆除后按 `UiStartupGrace` 完成停止与释放 |
| 三十一轮 P2（清理等待把取消当完成） | `DispatcherSynchronousWait` 只在故障时抛出，取消任务被按 `IsCompleted` 返回，调用方据此发布成功结论 | 统一 `ThrowIfFailed`：取消抛 `AggregateException(TaskCanceledException)`；新增「取消释放发布失败结论」用例 |
| 三十一轮 P2（首次关闭停机日志阻塞强退计时） | 「协调停机开始」日志位于 UI 线程同步段，日志提供程序阻塞时第二次关闭无法进入、强制退出计时无从启动；强制重试分支结论晚于日志 | 日志移入线程池工作任务；强制重试分支先完成结论再写告警；新增「阻塞启动日志不阻止二次关闭」用例 |
| 三十一轮 P2（Legacy 视图二次读取被改写） | 挂接后卸载/释放再次读取 `pluginHost.Content`，消费者改写属性会让清洗与句柄脱离作用于错误对象 | 挂接时把 `View` 读入宿主字段并贯穿状态与清理，`Content` 清洗复用该副本 |
| 三十二轮 P1（同步等待被 Normal 优先级饿死） | 结束嵌套帧的 `DispatcherTimer` 是 Background 优先级，Normal 及更高优先级队列持续有工作时计时期限永不触发，Exit 与强制关窗预算形同虚设 | 改为线程池 `Timer` 轮询完成/期限 + `Send` 优先级投递结束帧；新增「Normal 优先级持续重投递仍按期限返回」用例 |
| 三十二轮 P1（工厂期退出后仍启动宿主） | `HostFactory` 内嵌套消息循环期间到达的 Exit 看到宿主为 `null`，只发布未确认结论；工厂返回后启动路径继续启动，Dispatcher 结束后启动续体被丢弃、ProcessExit 无共享清理可等 | `HostFactory()` 后立即复核退出信号并按启动失败清理（不启动宿主）；新增「工厂内请求退出不启动宿主」用例 |
| 三十二轮 P1（Legacy 门闩跨 UI 等待） | `UnloadAsync` 持门闩等待 UI 亲和的停止/视图清理，Dispatcher 拆除丢弃续体后门闩永不释放，`DisposeAsync` 与 DI 释放永久挂起 | 清理链 `ConfigureAwait(false)` + `AwaitUiOperationAsync` 拆除看门狗（放弃等待、记清理失败、继续非 UI 清理）；新增「Dispatcher 拆除时停止挂起仍释放门闩」用例 |
| 三十二轮 P2（优雅失败日志阻止释放接管） | `HandleGracefulFailure` 先写失败日志再启动强制释放，阻塞日志让实际工作任务迟迟不结束，退出兜底仍把它当清理所有者 | 先认领 `DisposeAfterFaultAsync` 再写日志 |
| 三十三轮 P1（Exit 已认领时优雅失败无人释放） | `Application.Exit` 只等在途工作、不另起释放；优雅任务失败后没有其他接管者，实际工作结束即意味着宿主永不释放 | `HandleGracefulFailure` 在期限超时、强退请求之外并入 `_processExitObserved` 已完成，写日志前认领尽力释放；新增「失败日志阻塞时容器仍被释放」用例 |
| 三十三轮 P1（卸载入口绑定 UI 线程） | `UnloadAsync` 入口要求 Dispatcher 访问权限，线程池上的业务收尾必须自行派发才能卸载；加载仍在途时消费者更无从驱动清理 | 移除入口亲和检查，UI 亲和的停止/视图清理逐个经 `RunPluginOperationAsync` 派发；新增「挂起加载期间卸载在所属 Dispatcher 完成清理」用例 |
| 三十三轮 P2（被拆除的加载永久占用门闩） | 加载的续体被 Dispatcher 拆除丢弃后不再推进，门闩永不释放，后续 `UnloadAsync`/`DisposeAsync`/DI 释放全部挂起 | 门闩等待观察 `_loadInProgress` 与所属 Dispatcher，拆除即视为放弃；Load 抛「上一次加载已被拆除中断」，卸载/释放静默返回；新增「加载期间 Dispatcher 拆除，DisposeAsync 仍完成」用例 |
| 三十三轮 P1（嵌套帧无法抢占运行中的 UI 回调） | 期限到期只能投递结束帧，正在执行的同步 UI 回调期间等待仍不返回；原实现未声明该边界 | 明确为协作式上限并写入实现注释与文档；新增「阻塞回调超期仍返回」契约用例钉住行为 |
| 三十四轮 P1（二次关闭读到未创建的在途任务） | 状态与在途任务分两次读取：后台恰在此刻完成释放置为 `Completed` 时，第二次读取拿到尚未创建的强制释放任务，「强制退出已请求」被置位却无人放行关窗 | `OnShellClosing` 在同一 `_gate` 临界区内判定状态与任务；`Completed` 放行、`Faulted`/空任务回退故障释放；新增「后台完成后二次关闭直接放行」用例 |
| 三十四轮 P1（被中断加载报告卸载成功） | 加载续体被 Dispatcher 拆除丢弃后，前半程已创建的插件/视图句柄/CTS/ALC 无人接管；卸载只返回「无状态可清理」 | 新增待定加载资源登记与 `ThrowIfAbandonedLoadUnclean`：取消令牌、卸载 ALC、UI 亲和清理无法确认时抛「未确认清理」并重放首次失败；用例改断言异常与 `initialize-cancelled` |
| 三十四轮 P2（门闩等待后丢失 Dispatcher） | 加载等待门闩后不再持有控件 Dispatcher 访问，视图挂接被误判为跨线程调用 | 加载主体经 `InvokeAsync(ApplicationIdle)` 回投所属 Dispatcher，派发失败包装为「加载开始前已拆除」；新增「等待门闩后加载仍成功」用例 |
| 三十四轮 P2（拆除后停止与释放并发） | Dispatcher 已拆除时停止直接内联调用；若停止长时间不返回，随后释放会与仍在运行的停止并发操作插件状态 | `RunPluginOperationAsync` 内联分支有界等待 5 秒；超时记清理失败、跳过插件释放；用例以文件信号模拟可控停止 |
| 三十四轮（测试夹具） | 可控停止门闩最初放在插件类的进程内静态字段上；host 以 collectible ALC 重新加载测试程序集副本，测试放行的是默认上下文那份静态，插件等待的是副本那份，卸载永久卡在停止 | 门闩改为事件日志同目录的文件信号（跨加载上下文共享），并设 30 秒上限防止夹具自身挂死；用例全绿（19/19） |
| 三十五轮 P1（卸载失败后释放误报成功） | 清理失败只存局部变量，活动状态已清空，后续 `DisposeAsync` 看到「无状态」即返回成功，一次失败被静默覆盖 | 新增 `_unconfirmedCleanupFailure`：卸载/释放失败保存结论，`!IsLoaded` 时重放同一异常，新插件提交状态才清除；用例断言释放重放同一实例 |
| 三十五轮 P1（门闩按等待者判断、接管不原子） | `_loadInProgress` 不区分持有者：卸载持门闩清理、另有加载排队时等待方可能放弃并绕过运行中的清理；多个等待方并发接管待定资源 | 登记 `_gateHolder`/`_gateHolderDispatcher`，仅「加载持有且 Dispatcher 已结束」或接管已发生才放弃；`ThrowIfAbandonedLoadUnclean` 在锁内认领唯一接管并共享结论；新增「排队的释放等待清理完成、事件不重复」用例 |
| 三十五轮 P2（五秒上限不覆盖同步阶段） | Dispatcher 已拆除时直接在调用线程调用插件操作，插件在返回 `Task` 前同步阻塞会让上限失效 | 调用本身放入 `Task.Run`，上限覆盖同步阶段；夹具新增 `StopBlocking`（8 秒）与「等待在 5 秒上限内截断、不释放插件」用例 |
| 三十五轮 P2（期限点把失败/取消当成功） | `DispatcherSynchronousWait` 先抛错再读 `IsCompleted`、泵消息分支帧结束后两读，任务恰在读取间进入终态时结论失真 | 单次终态读取 `IsCompletedSuccessfully`（先确认完成再观察失败/取消），两条分支共用 |
| 三十六轮 P1（并发接管提前返回成功） | 接管用布尔标记 + 首个调用者清理：清理在途时第二个卸载/释放看到「已认领」即当成功返回，未确认的清理与失败被吞掉 | 改为锁内认领共享清理任务（`_abandonedLoadCleanup`，线程池执行），等待方等同一结论、拿同一异常实例；新增「并发接管拿同一异常、清理未提前完成」用例，夹具取消回调停留 200ms 稳定复现窗口 |
| 三十六轮 P1（回滚与接管重复清理） | 加载失败后回滚仍在推进（停止挂在门闩上）时拆除 Dispatcher：接管与回滚同时取消/卸载同一批资源，结论互相覆盖 | `catch` 入口在锁内登记 `_loadRollbackCleanup` 并收走待定资源；接管发现回滚已登记只等结果，回滚的未确认结论保存并由接管返回；新增「回滚在途拆除并并发释放、停止只发生一次」用例（夹具新增 `StartFailureGatedStop`） |
| 三十六轮 P2（短退出预算被宽限吃光） | 退出触发的启动清理固定等 1 秒 `UiStartupGrace`：`ForceExitTimeout` 更短时 `StopAsync`/`DisposeAsync` 来不及开始，进程先退出 | 新增 `StartupOrphanGrace`：低于默认宽限时按预算一半收缩，剩余额度留给停止与释放；新增「300ms 预算下清理在 800ms 内完成且结论成功」用例 |
| 三十七轮 P1（旧回滚信号掩盖新一轮加载） | 回滚信号只在成功提交时清除：首次回滚成功后，重试加载被拆除中断时接管看到旧信号直接返回成功，第二次加载的取消源与 ALC 未清理 | 信号改为携带结论的 `Task<InvalidOperationException?>` 并绑定单次加载（回滚结束在锁内按引用清除）；补空状态分支返回已记录的清理失败；新增「首次回滚成功后重试加载被中断仍报未确认清理」用例 |
| 三十七轮 P2（回滚先完成信号、后记录失败） | 接管可在 `TrySetResult` 与记录失败之间读到 `null`，成功结论还会被共享接管任务缓存 | 先记录 `_unconfirmedCleanupFailure`、再完成任务信号，信号携带同一异常实例；`RecordUnconfirmedCleanupFailure` 返回已保存实例 |
| 三十七轮 P2（1 秒预算恰好吃光宽限） | 预算等于默认宽限时返回完整 1 秒，加上轮询延迟，`ProcessExit` 兜底可能在停止/释放开始前到期 | 宽限始终取 `min(默认宽限, 预算/2)`；新增「1 秒预算下清理在 900ms 内完成且结论成功」用例 |
| 三十八轮 P1（永不完成的宿主启动吃光退出预算） | Dispatcher 拆除后只放弃 UI 亲和孤儿，mandatory 启动分区无条件续等；宿主启动永不返回时清理永远无法开始 | `AbandonOrphanedStartupWork` 放弃全部分区并取消启动令牌（传入 `host.StartModularHostAsync`）；新增「永不完成的 mandatory 启动在宽限后被放弃、清理仍完成」用例 |
| 三十八轮 P1（退出兜底认领后仍发布协调器） | 自定义日志工厂在协调器构造/解析时泵消息重入退出，退出兜底已认领清理；`TryRegister` 忽略 `TrySetResult` 失败继续返回成功，协调器被发布，两条路径同时清理 | 清理所有权 CAS 互斥注册与兜底；日志与协调器构造前移到最后一次退出检查之前；认领失败抛 `OperationCanceledException` 并按启动失败清理；新增 4 个门闩用例与「构造协调器期间重入退出」用例 |
| 三十八轮 P2（中断接管偷走新一轮加载的资源） | 接管只按「有中断记录」判断，新的加载已登记待定资源但未提交时会被当成上一轮残留清理 | `LoadRound` 绑定门闩持有者，观察中断轮次与认领接管在同一临界区完成，被取代轮次返回 `null` 并重新等待 |
| 三十八轮（测试计数） | WPF 生命周期 134 例、Legacy 兼容 24 例、框架 147 例、Spike 13 例全绿（Release，0 警告） | 回归基线更新 |
| 三十九轮 P1（取消回调阻塞清理） | 孤儿放弃同步调用 `Cancel()`：启动服务登记的阻塞回调让 `StopAsync`/`DisposeAsync` 永远无法开始，宿主到进程结束都没有尝试清理 | 改用 `CancelAsync()`（回调投递线程池、异常经返回任务观察）；新增「阻塞取消回调不拖住清理」用例 |
| 三十九轮 P1（同步停止失败跳过释放） | 插件在返回 `Task` 前抛错被当作「停止可能仍在运行」，回滚跳过插件释放；但同步抛错没有在途任务 | 记录失败并按已确认结束返回；`false` 只保留给派发后随 Dispatcher 拆除无法确认的情形；新增同步抛错与故障 Task 两个回滚用例 |
| 三十九轮 P2（回滚诊断丢失） | 回滚清理错误只用于判定「有失败」，结论与诊断拿不到具体失败，停止/视图清理/ALC 卸载无法区分 | 错误作为 `AggregateException` 记入结论内部并传给 `CreateLifecycleException` 写诊断，对外消息保持通用 |
| 三十九轮（测试计数） | WPF 生命周期 135 例、Legacy 兼容 26 例、框架 147 例、Spike 13 例全绿（Release，0 警告） | 回归基线更新 |
