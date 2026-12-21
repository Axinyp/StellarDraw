# 架构说明

> 框架的当前实施顺序与验收标准见 [V1.2 执行计划](framework-evolution-plan.md#当前推进)。本文描述架构边界，不以目标设计替代已验证能力。

## 双主线与解决方案视图

仓库同时维护 Axinyp 基础设施和 StellarDraw/WhiteBoard 产品：

- `Axinyp.AppFramework.slnx`：Axinyp 三层、`BasicHost` 和基础设施测试；
- `WhiteBoard.slnx`：活跃 `WhiteBoard.Client`、Client 测试以及 frozen legacy 源/测试；
- `StellarDraw.slnx`：两条主线的联合开发视图；
- `legacy/StellarDraw.Legacy.slnx`：冻结基线的专用验证视图。

`consumer-smoke` 与 `consumers/StellarDraw.Axinyp.Spike` 保持 solution 外，以先 pack 后 restore 的方式验证包边界。

## 总体分层

- `Axinyp.AppFramework.Abstractions`：稳定公共契约层。
- `Axinyp.AppFramework`：Generic Host、模块、生命周期、启动期插件、设置、本地化默认实现。
- `Axinyp.AppFramework.Wpf`：Window、Region、Navigation、Dialog、Theme、WPF 本地化与应用启停默认实现。
- `src/WhiteBoard.Client`：Axinyp 的正式产品消费者；当前通过私有兼容边界承载冻结 legacy plugin。
- `legacy/`：冻结白板领域、渲染、AI、MCP、插件和行为测试基线。
- `samples/*`：可运行样例，用来展示最小接入方式。
- `tests/*`：核心与 WPF 验证，用来保护抽象边界和默认行为。
- `consumer-smoke/*`：本地包消费者验证项目，用来模拟源码仓库外部消费者。

## 总体结构图

下图合并了当前实现与已确认的演进边界。未标注「规划」的内容均为已落地行为；标注「规划」的内容尚未实现，不得在对外说明中当作现有能力。

图中「表示层」当前是 WPF Shell；非 WPF Shell（Avalonia / MAUI）的复用边界见下文「UI Shell 依赖边界」。

```text
┌──────────────── 应用生命周期（接口驱动，Host 统一编排）────────────────┐
│ WPF OnStartup ─► WpfApplicationLifecycle.RunAsync ─► IHost 启停 ─► Shell │
│ ApplicationState: Created → Starting → Started → Stopping → Stopped     │
│ IApplicationLifetime / IApplicationLifetimeAware                         │
│ IAsyncModuleLifecycle / IStartupTask                                     │
└──────────────────────────────┬───────────────────────────────────────────┘
                               │ Microsoft.Extensions.DependencyInjection
┌──────────────────────────────▼───────────────────────────────────────────┐
│ 表示层（MVVM）                                                            │
│ View(XAML) ─DataContext─► ViewModel ─► 产品 Facade/DTO ─► 业务实现        │
│ ViewCompositionFactory：每个 View 一个 scope，ViewHandle 关闭即释放        │
│ Hosting.Wpf：Window / Region / Navigation / Dialog / Theme /             │
│               Localization / UI Contribution                            │
└──────────────────────────────┬───────────────────────────────────────────┘
┌──────────────────────────────▼───────────────────────────────────────────┐
│ Axinyp.AppFramework.Abstractions（唯一稳定契约层）                         │
│ net11.0：模块 / 生命周期 / 启动 / 设置 / 本地化 / 插件契约                 │
│ net11.0-windows：WPF 表示层契约                                           │
└──────────────────────────────┬───────────────────────────────────────────┘
┌──────────────────────────────▼───────────────────────────────────────────┐
│ 资源装载                                                                  │
│ IThemeService(ThemeDescriptor.ResourceUri) · ILocalizationService        │
│ IResourceProvider / IPluginResourceCatalog：key → 插件目录内 URI/只读流  │
│ manifest resources 清单（插件贡献 key 化未落地）                          │
└──────────────────────────────┬───────────────────────────────────────────┘
┌──────────────────────────────▼───────────────────────────────────────────┐
│ 插件运行时（启动期，受信任代码）                                          │
│ StartupPluginLoadContext：collectible ALC + AssemblyDependencyResolver   │
│ 共享 Abstractions；模块回灌构建期装配                                     │
│ manifest runtime/protocolVersion 已解析（仅 dotnet-inprocess）             │
│ 每插件独立 ServiceProvider（白名单转发 ILoggerFactory/IConfiguration 等） │
│ 规划：process/metadata 形态                                               │
└──────────────────────────────────────────────────────────────────────────┘
```

## 四条架构原则与当前落点

| 原则 | 当前落点 | 状态 |
| --- | --- | --- |
| 实例生命周期由 DI 封装 | 宿主单例、每个 View 独立 scope（`ViewCompositionFactory`）、构造注入；不引入第三方容器 | 已落地（宿主/视图/插件级）；插件独立 `ServiceProvider` 已接入（注册隔离 + 白名单），见「已确认的演进项 1」 |
| 应用生命周期由接口封装 | `IApplicationLifetime`（状态机）、`IApplicationLifetimeAware`、`IAsyncModuleLifecycle`、`IStartupTask`；启停由 `WpfApplicationLifecycle` 统一编排 | 已落地 |
| 界面与业务 MVVM 解耦 | ViewModel 只持有产品 DTO；业务只经产品 Facade 访问；legacy 类型、插件句柄和 WPF 对象不跨越边界 | 已落地（正式 Client 主链路） |
| 资源独立接口装载 | 主题经 `IThemeService` 以资源字典描述符装载，本地化经 `ILocalizationService`；UI 贡献只提供 key；插件资源经 `IPluginResourceCatalog`/`IResourceProvider` 按清单 key 取值 | 进程内命令图标已按 key 取值；其他 UI 资源和 Process IPC 见「已确认的演进项 2」 |
| 插件独立隔离，不强依赖语言 | collectible ALC + `AssemblyDependencyResolver` 做依赖隔离；manifest 已有 `runtime`/`protocolVersion`，但仅支持 `dotnet-inprocess` | 隔离已落地；语言中立未落地，边界见「已确认的演进项 3」 |

两条生命周期必须分开理解：实例的创建、共享与释放由 DI 的 Singleton / Scoped / Transient 和 scope 释放决定；应用级顺序只由 `IApplicationLifetime` 与框架启停编排推进，业务代码不得自行改变状态。

### 三条隔离面

- **扩展面**：内部受信任插件，使用 ALC 做依赖隔离，不是安全边界，不做沙箱化。
- **执行面（规划）**：Agent 或自动化执行的命令、生成的代码，需要独立执行边界（进程、远程或 WASM 后端）；当前未实现，不进入现有承诺。
- **数据面（启动期和运行期内进程均已接入）**：插件资源由 manifest `resources` 清单声明，经 `IPluginResourceCatalog`/`IResourceProvider` 收敛为插件目录内的 URI 或只读流；插件仍是进程内受信任代码，该收敛不是沙箱，Process 形态的 IPC 取值未实现。

沙箱只属于执行面，不能替代插件加载器，也不能把 ALC 描述为安全沙箱。演进依据见 [`wpf-hosting-furion-evolution-plan.md`](wpf-hosting-furion-evolution-plan.md) 与 [`furion-microkernel-source-audit.md`](furion-microkernel-source-audit.md)。

## 已确认的演进项

下面三项是让四原则完整覆盖插件面的必要改动，方向已确认；第 1、2 项已有启动期子集落地，第 3 项的 schema 与执行形态字段已接入启动期解析（见各自进度），其余部分仍未实现。未实现部分不得作为现有能力对外说明。

### 1. 插件级 DI：独立 `ServiceProvider`

- 每个插件拥有独立 `ServiceProvider`（根 scope），插件实例、单例与模块生命周期都由该容器持有。
- 插件模块不再注册进宿主根容器；宿主侧只保留插件句柄、状态与贡献快照。
- 卸载顺序固定为：停止接受新工作 → 退订生命周期订阅 → 释放插件服务容器（同步入口按异步语义）→ 宿主根 DI 释放 → 清理宿主侧引用 → `AssemblyLoadContext.Unload()` → 用诊断确认可收集。
- **进度（2026-12-04）**：独立容器已接入。每个被接受插件拥有独立 `ServiceProvider`，模块 `ConfigureServices` 写入插件集合而不进入宿主根容器；白名单（`ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`）契约由宿主独占：构建前剔除插件同名注册，再追加宿主实例；其所在程序集（含 `Logging.Abstractions`/`Hosting.Abstractions`）默认落入插件共享程序集边界；容器 `ValidateOnBuild` 在宿主构建阶段暴露缺失依赖，构建失败逆序回滚已建容器；插件模块 `ModuleContext.Services` 指向插件容器，插件 `IStartupTask` 在宿主任务之后执行，插件容器内 `IApplicationLifetimeAware` 继续收到状态回调。行为变化：宿主根容器不再能解析插件服务，插件之间互不可见。2026-12-04 第三轮复审补齐：容器包装器转发 `IKeyedServiceProvider`；同步 `Dispose` 转异步语义（仅实现 `IAsyncDisposable` 的服务不中断释放）；生命周期订阅统一由 `LifetimeSubscriptionRegistry` 持有，宿主启动失败（其他 `IHostedService` 抛异常、Host 不回滚）与容器释放前确定性退订；宿主终结路径清空模块目录/暂存注册/服务注册表引用（含从未启动即释放，由包装器直接完成），保留 builder 时插件模块仍可回收（弱引用测试）；插件依赖排序失败时暂存记录被丢弃且禁止复用 builder；WPF 优雅停机与二次关闭端到端等待 `DisposeAsync`，`Application.Exit` 同步兜底为有界等待（超时继续退出，不宣称消除依赖 Dispatcher 的释放风险）。2026-12-04 第七轮复审补齐：协调停机引入 `Disposing` 状态（释放返回前重复关闭继续取消，完成后才置 `Completed`），Exit 兜底捕获释放异常只记日志；新增公共 `WpfApplicationLifecycle.ShutdownAsync`（与关窗共享同一次停机，后台调用调度到 UI Dispatcher，可在 `Application.Shutdown()` 前等待释放完成）；强制退出在 UI 线程之外执行释放并受 `ForceExitTimeout`（默认 10s，启动校验）约束；停机日志经安全封装；`AddStartupPlugins` 在配置回调后重新校验 builder（拒绝失效与已装配 builder）。第七轮复核补齐：二次关闭时若优雅停机仍处于 `Stopping`（在途未返回），同样按 `ForceExitTimeout` 放行关窗且不重复调用释放；`AddStartupPlugins` 同时拒绝服务集合已冻结（配置回调内直接 `Build()`）的 builder；`ForceExitTimeout` 启动校验上限对齐 `Task.Delay`（`(0, uint.MaxValue - 1 ms]`）。第八轮复审补齐：关窗放行与强制退出计时分离（计时未到时再次关闭保持窗口打开）；`Application.Exit` 兜底遇在途停机只做有界等待、不另起释放；强制释放超时/失败以异常结束共享任务，`ShutdownAsync` 向调用方抛出（关窗路径吞掉继续关闭）；`ModuleRegistry` 在调用模块 `ConfigureServices` 前进入「装配中」状态，拒绝装配期间新增模块/插件（纯宿主排序失败仍可重试）。第九轮复审补齐：`Completed` 只表示停机结束，强制释放失败后重复调用 `ShutdownAsync` 重放同一异常；`_hostDisposed` 仅在释放成功后置位（失败后强制路径重试）；「装配中」前移覆盖 `GetDescriptor` 读取；首次关闭遇仅 `IDisposable` 宿主时同步释放在线程池执行；Exit 兜底按强制计时剩余量等待。第十轮复审补齐：所有宿主（含 `IAsyncDisposable`）的释放统一经线程池执行，线程契约为「释放不得依赖 UI 线程亲和」（默认 DI 的 `DisposeAsync` 会在首次挂起前内联执行同步服务 `Dispose`）；新增 `_disposeFailure`，释放失败后强制重试返回不覆盖首次失败结论；二次关闭计时中在途优雅停机先失败时，在剩余额度内尝试强制释放后再放行关窗；Exit 同步等待额度按 `ExitDisposeTimeout` 截断（`Task.Wait(TimeSpan)` 上限仅 `int.MaxValue` 毫秒）。第十一轮复审补齐：强制关窗期限到期时向共享完成信号发布 `TimeoutException`（等待方不再永久挂起，状态保持 `Stopping`、清理所有权不变）；停机/释放回调内重入 `ShutdownAsync` 抛出 `InvalidOperationException`；模块回调内重入 `BuildModularHost` 在构建入口拒绝；释放线程契约写入公共 API 文档。第十二轮复审补齐：在途优雅停机先失败后，强制释放只用剩余窗口并与关窗共用同一截止时间，期限先到时在放行关窗前发布 `TimeoutException`（不重开完整窗口、不依赖已可能结束的 Dispatcher）；已装配 builder 的二次构建在清理区之前被拒绝，不再释放首个宿主持有的插件状态。第十三轮复审补齐：宿主停止（含模块 `StopAsync`）移入线程池执行，`BeforeHostStopAsync` 留在 UI 线程并要求不得同步阻塞；强制关窗超时发布后迟到的停机失败由在途任务发起一次尽力释放，且超时结论不被后续结果改写；启动失败清理复用线程池释放；插件发现返回后复查 builder，拒绝时先释放本轮运行时再上抛。第十四轮复审补齐：停止与释放放进同一个不回到 UI 线程的工作任务（业务收尾回调仍在 UI 线程启动），Dispatcher 结束后释放续体不再丢失；关闭处理器识别清理重入标记，释放回调请求关窗不再启动强制退出计时；超时结论已发布时不再弹出「请再次关闭」提示。第十五轮复审补齐：`RunAsync` 首次异步等待前登记启动门闩，启动期间的退出请求等待协调器注册（启动失败则清理完成后返回，启动回调内部等待显式拒绝），不再把「启动尚未完成」误报成「清理完成」；停机结论统一以释放结果为准，优雅阶段异常只作诊断，先来后到的等待方看到同一结论；启动失败回滚的停止与释放一并移出 UI 线程。第十六轮复审补齐：启动失败路径的释放异常随启动门闩发布，等待中的退出请求抛出而不是假成功，生命周期日志经安全封装且门闩在 `finally` 中发布（日志异常不跳过清理、不悬挂等待方）；优雅失败的状态转换与在途结论同临界区发布，强退已请求或期限已发布时立即按强制退出剩余额度发起尽力释放，`ShutdownAsync` 接管路径共用同一剩余额度；`Application.Exit` 在在途停机以失败结束后，若宿主仍未释放则按有界预算接管一次释放。第十七轮复审补齐：宿主释放收敛为单一共享任务，优雅、强制与 Exit 兜底在同一把锁下认领，在途期间不并发释放同一宿主（只有上次尝试失败结束后强制路径才重试）；`GetLogger` 任何异常回退 `NullLogger`，启动失败清理不依赖日志解析；Dispatcher 结束后后台调用可控退出改为在调用线程推进停机，重放已发布的结论。第十八轮复审补齐：协调器与启动门闩改存与 `Application` 弱关联的弱引用表（`Application.Exit` 清空 `Properties` 后停机结论仍可重放，不会按「从未启动」静默成功）；`ShutdownAsync` 等待共享完成信号一律 `ConfigureAwait(false)`，已派发到 UI 的停机不再因 Dispatcher 结束而永久挂起；`Application.Exit` 兜底等待额度截断到在途强制关窗/强制释放的剩余期限，强制释放超时后不再追加完整窗口；协调器注册即清理所有权边界，注册后的后置初始化异常（含日志抛错）不再回落到启动失败分支停止/释放宿主。第十九轮复审补齐：超时结论改为状态与结论先落定、再唤醒等待方（避免线程池续体读到旧标志而误判优雅失败、在 `StopAsync` 在途时另起释放），`DisposeAfterFaultAsync` 复核优雅任务在途时不得接管；关窗期限与强制释放的等待一律 `ConfigureAwait(false)`，UI 线程启动的强制释放在 Dispatcher 结束后仍能发布结论；`Application.Exit` 直接释放结束后发布可重放终态，退出后的公开调用只重放、不再推进停机。第二十轮复审补齐：`RunAsync` 的 Exit 兜底先于任何异步等待订阅（启动期退出登记标记并向启动门闩发布「清理未确认」，启动续体复核标记后停止并释放宿主，不再无人接管或悬挂等待方）；`Application.Exit` 额度内等不到在途停机时发布可重放的 `TimeoutException`（清理所有权不变、迟到成功不改写）；`ShutdownAsync` 各等待分支统一经 `ReplayTaskFailureAsync`，已发布结论优先于在途任务异常，Exit 的两次等待共用同一绝对截止时间。第二十一轮复审补齐：优雅停机拆分对外结论（`_gracefulCompletion`）与实际工作（`_gracefulWork`）——接管释放与 Exit 等待以实际工作是否在途为准，超时发布后不会在 `StopAsync` 仍在运行时释放宿主；启动期真实退出改为后台交接（等宿主启动结束、共享清理认领、有界阻塞 Exit 事件），不依赖 UI 续体，Dispatcher 结束也会完成停止与释放；协调器所有权以启动门闩注册成功为条件，`ShellFactory` 返回 `null` 按启动失败清理，挂接中途失败先撤销处理器。第二十二轮复审补齐：启动期退出的后台清理以 `StartupSettled`（启动工作真正结束）为前置，Exit 事件的有界等待只约束阻塞时长、不取消启动任务、不与仍在启动的宿主并发清理；清理任务由启动路径与退出兜底共享并自行发布启动门闩结论（续体被 Dispatcher 丢弃也能在额度内拿到结论，额度耗尽为可重放 `TimeoutException`）；二次关窗放行改看 `IsHostDisposed()`（`_gracefulWork` 在 `finally` 中总是成功完成，无法暴露优雅失败），宿主未释放则在强制退出剩余额度内等待接管释放，完不成才发超时放行。第二十三轮复审补齐：启动期退出的清理先等登记的实际启动任务（`TrackStartupWork`），再等 `StartupSettled` 或 Dispatcher 结束——续体被丢弃时不再无限等待 UI 信号，宿主仍会被停止与释放；停机终态首次发布即提交（`_conclusionCommitted`），Exit 兜底看到 `_hostDisposed` 已置位也不得把已告知等待方的首次释放失败改写为成功；启动期 Exit 的同步等待预算截断到 `Task.Wait(TimeSpan)` 的 `int.MaxValue` 毫秒上限。第二十四轮复审补齐：公开 `ShutdownAsync` 与其 `CheckAccess` 分支的等待一律 `ConfigureAwait(false)`（UI 线程发起、Dispatcher 结束后续体不再丢失）；启动清理的等待合并为 `WaitStartupIdleOrDispatcherShutdownAsync`——登记任务空闲且 `StartupSettled`，或 Dispatcher 已结束即继续清理，依赖已关闭 Dispatcher 的孤儿 `ShellFactory` 续体不再让宿主永不停止；强制重试与 Exit 的结论发布及 `ReplayTaskFailureAsync` 经 `PreferCommittedConclusion`/`GetCommittedFailure` 优先已提交的首次结论，同一停机向在途与后续等待方给出同一异常。第二十五轮复审补齐：启动任务分区等待——宿主启动任务不依赖 Dispatcher，Dispatcher 结束后仍等完才停止/释放，仅 Shell 创建等 UI 启动任务在 Dispatcher 结束后作为孤儿放弃；Exit 兜底不再依据残留的 `StartupActive` 跳过清理登记；业务收尾 `BeforeHostStopAsync` 与停止、释放一并移入线程池，`Application.Shutdown()` 在同步阻塞的 Exit 回调中等待清理时，UI 线程启动的收尾续体不再因 Dispatcher 不再泵消息而永远悬置。第二十六轮复审补齐：宿主启动（`StartModularHostAsync`）移入线程池执行，容器仍在调用线程（UI）构建，启动任务不再捕获 UI 上下文（`SynchronizationContext.Current` 为空，有回归测试）；消费者 UI 收尾迁回各自 Dispatcher——Spike 的 `UnloadLegacyPluginAsync` 与 Client 的状态文字更新先在收尾回调内检查 `HasShutdownStarted`/`HasShutdownFinished` 再 `Dispatcher.InvokeAsync`，Dispatcher 已关闭时跳过且宿主照常停止与释放，框架不新增派发收尾的公共 API（Spike 默认按 NuGet 包引用，新增公共 API 会破坏包模式构建）；Dispatcher 结束后等待 UI 启动任务（Shell 创建）仍有 1 秒固定宽限（`UiStartupGrace`），过期才作为孤儿放弃，孤儿续体不再无限期拖延宿主停止；启动空闲等待改为轮询 `IsCompleted`，不再为每轮快照累积 `Task.WhenAll` 续体。第二十七轮复审补齐：澄清 WPF 退出顺序（`Application.Shutdown()` 只把 `DoShutdown` 排入 Dispatcher 后返回，`Exit` 事件在 `Application.OnExit` 基类实现中同步触发，回调返回前的线程池清理仍能落地）后，协调器直接观察 Exit（`_processExitObserved`）：优雅管线放弃等待依赖 Dispatcher 的业务收尾、直接停止与释放，Exit 的有界等待内完成清理；启动期退出在 Dispatcher 存活且启动未落定时 `AbandonUiStartup` 放弃 UI 启动分区，清理只等宿主启动任务；停机成功/失败结论与状态提交在同一临界区发布、日志后置，日志提供程序阻塞不再推迟等待方观察结论；新增真实子进程探针 `tests/Axinyp.AppFramework.Wpf.LifecycleProbe` 与三个进程级用例（`Application.Shutdown()` / Shell 启动期退出 / 正常关窗）验证清理先于退出返回。第二十八轮复审补齐：Exit 同步等待在存活 Dispatcher 线程上泵消息（`DispatcherSynchronousWait`，嵌套帧 + 25ms 轮询），宿主启动期依赖 Dispatcher 的续体（如本地化初始化）与消费者 UI 收尾在 Exit 返回前真正完成，`HandleExitDuringStartup` 与 `WaitForInFlightShutdown` 均接入，探针 `application-shutdown` 场景由跳过收尾变为完整执行并新增 `exit-during-host-startup`；`LegacyWhiteboardPluginHost.DisposeAsync` 改为尽力卸载（Dispatcher 不可派发时完成门闩与非 UI 清理，不再抛「未先 UnloadAsync」）；Exit 等待超时、Exit 兜底直接释放、强制释放超时/失败全部结论先于日志发布。第二十九轮复审补齐：撤销「Exit 即放弃启动/收尾」的转交判断——Exit 只阻塞 Dispatcher 线程，同步等待会泵消息推进排队续体，业务收尾与 UI 启动任务在 Dispatcher 存活时继续等待，仅其开始/完成拆除后按孤儿放弃（删除 `AbandonUiStartup`），Exit 超时只发布可重放结论、不宣称已交出清理；`OnShellClosing`/`ShutdownAsync` 在 Exit 已置位时不再启动停机或强制计时，只重放 Exit 认领的共享释放任务；Exit 直接释放与在途等待统一使用泵消息的 `DispatcherSynchronousWait`；二次关窗期限到期先发布结论、放行并投递关窗再写日志；Legacy 宿主视图脱离的读取与清空派发到控件所属 Dispatcher（拆除时跳过 UI 分支，非 UI 清理继续），新增 `exit-during-stop-failure` 进程探针与后台线程释放用例。第三十轮复审补齐：Exit 直接释放的对外结论（`_exitConclusion`）与释放任务分离并在锁内提交，退出期间重入的 `ShutdownAsync` 不再永久等待未结束的释放任务；直接释放路径补 `_shutdownReentry` 重入保护；Exit 路径诊断日志投递到线程池，阻塞日志不再拖住进程退出；业务收尾等待在 `Shell.Dispatcher` 拆除后按孤儿放弃并继续停止/释放；Legacy 视图句柄的 Detach/Dispose 与 `Content` 一样派发回所属 Dispatcher，无法完成的清理以异常暴露而不报告成功。第三十一轮复审补齐：`StartupActive` 不能作为「回调在启动调用栈上」的判据（Dispatcher 排队的 `Shutdown` 会恢复入队时的执行上下文，标记随 `AsyncLocal` 流到不在启动栈上的线程），`HandleExitDuringStartup` 一律登记共享清理并在有界预算内泵消息等待，真正启动栈内同步重入由 `AppDomain.ProcessExit` 兜底再等一次预算（Dispatcher 已拆除时按 1 秒 `UiStartupGrace` 完成停止与释放）；`DispatcherSynchronousWait` 把取消与失败统一按异常返回，泵消息与阻塞分支语义一致；「协调停机开始」日志移入线程池工作任务、强制重试分支先完成结论再写日志，关键退出路径不再被同步日志阻塞；Legacy 宿主在挂接时把 `View` 读入字段，卸载/释放不再二次读取可被改写的 `Content`。第三十二轮复审补齐：`DispatcherSynchronousWait` 不再用 Background 优先级的 `DispatcherTimer` 结束嵌套帧（Normal 及更高优先级持续有工作时计时回调被饿死），改用线程池计时器轮询并到期以 `Send` 优先级投递结束帧，「同步等待被业务队列饿死」的窗口关闭；`HostFactory()` 返回后立即复核启动期退出信号，命中则按启动失败清理、不再启动宿主（工厂内嵌套消息循环期间到达的 Exit 看到的宿主仍为 `null`，继续启动会留下被丢弃的启动续体与无人等待的清理）；`LegacyWhiteboardPluginHost` 的卸载/释放清理链全部 `ConfigureAwait(false)`，UI 亲和操作由 `AwaitUiOperationAsync` 按 25ms 观察 Dispatcher 拆除，拆除即放弃等待并记为清理失败，门闩必定在 `finally` 释放，后续 `DisposeAsync` 与 DI 释放不再挂起；`HandleGracefulFailure` 先认领强制释放再写失败日志，阻塞日志不再推迟实际清理结束。2026-12-04 第三十三轮复审补齐：协调停机的优雅失败在 `Application.Exit` 已认领退出时也发起一次尽力释放（Exit 只等在途工作、不另起释放），失败日志不再阻止释放认领；legacy 宿主卸载不再要求调用线程在 UI Dispatcher 上，停止与视图清理逐个派发、非 UI 清理在原线程完成；生命周期门闩等待识别「加载被 Dispatcher 拆除放弃」，被中断的加载不再永久占用门闩（卸载/释放静默返回、后续加载明确报错）；嵌套帧同步等待的边界写为协作式上限（不抢占正在执行的 UI 回调），并作为契约受测。2026-12-05 第三十四轮复审补齐：二次关闭在同一个临界区内读取状态与在途任务（后台恰在此时完成释放时不再拿到尚未创建的强制释放任务、窗口无人放行）；被 Dispatcher 拆除中断的加载由卸载/释放路径接管待定资源（取消加载令牌、卸载 ALC，UI 亲和清理无法确认时抛「未确认清理」并重放首次失败）；门闩等待后的加载主体显式回投控件所属 Dispatcher，不再因续体离开 UI 线程而被误判为跨线程；Dispatcher 已拆除时的插件停止/释放改为线程池内联有界等待（5 秒），超时记失败并跳过后续释放。2026-12-05 第三十五轮复审补齐：Legacy 宿主的清理失败结论保存在 `_unconfirmedCleanupFailure`，活动状态清空后的卸载/释放重放同一异常（新插件完整提交才清除），不再把「没有活动状态」当成清理成功；生命周期门闩按持有者判断（`_gateHolder`/`_gateHolderDispatcher`），只有加载持有且其 Dispatcher 已结束或中断接管已发生时才放弃等待，接管在锁内只发生一次、并发等待方共享同一次清理与结论；Dispatcher 已拆除分支把插件调用本身放入线程池任务，五秒上限覆盖「返回 `Task` 前同步阻塞」的阶段；`DispatcherSynchronousWait` 改为单次终态读取（先确认完成再观察失败/取消），期限为零与泵消息分支语义一致。2026-12-05 第三十六轮复审补齐：Legacy 中断加载的接管改为锁内认领唯一共享清理任务（线程池执行），并发卸载/释放等待同一次清理并拿到同一失败实例，不再在「已认领、结论未出」的窗口提前返回成功；加载失败回滚进入 `catch` 时在锁内登记 `_loadRollbackCleanup` 并收走待定资源，接管发现回滚已登记只等结果、不重复取消/卸载，回滚的未确认结论原样返回；退出触发的启动清理以 `StartupOrphanGrace` 从 `ForceExitTimeout` 派生孤儿宽限（始终取 `min(默认宽限, 预算/2)`），短退出预算下 `StopAsync`/`DisposeAsync` 仍能开始。2026-12-05 第三十七轮复审补齐：回滚信号绑定单次加载并携带清理结论（`Task<InvalidOperationException?>`，回滚结束在锁内按引用清除），上一次回滚成功不会让重试加载被中断时误报成功，第二次加载的取消源与 ALC 仍被接管清理；空状态接管返回已记录的清理失败；回滚先记录失败再完成信号，接管不存在读到「已完成、无结论」的窗口；孤儿宽限在预算恰好等于默认宽限时也收缩到一半。2026-12-05 第三十八轮复审补齐：Dispatcher 拆除且 UI 宽限到期后，启动清理不再只放弃 UI 亲和孤儿——mandatory 分区一并放弃（`AbandonOrphanedStartupWork`）并取消启动侧令牌（该令牌传入 `host.StartModularHostAsync`），永不完成的宿主启动不再吃光退出预算，`StopAsync`/`DisposeAsync` 仍能开始；`ApplicationStartupGate` 引入清理所有权 CAS（`NoOwner`/`CoordinatorOwner`/`ExitFallbackOwner`），协调器注册与退出兜底只有一方认领成功，日志与协调器构造前移到最后一次退出检查之前（之后只做订阅与认领），认领失败时启动路径按启动失败清理并抛 `OperationCanceledException`，自定义日志工厂重入退出不再让两条清理路径并存；`LegacyWhiteboardPluginHost` 引入 `LoadRound` 身份绑定门闩持有者，`EnterLifecycleGateAsync` 在同一临界区完成「观察中断轮次 + 认领接管」，被更新轮次取代的记录不认领、`LoadAsync` 重新等待，新一轮加载的待定资源不会被上一轮接管误清理（WPF 134 项、Legacy 24 项、框架 147 项、Spike 13 项全绿）。2026-12-05 第三十九轮复审补齐：孤儿放弃改用 `CancellationTokenSource.CancelAsync()`——启动服务登记的同步取消回调不再挡住 `StopAsync`/`DisposeAsync`（回调在线程池执行、异常经返回任务观察）；legacy 插件操作在返回 `Task` 前同步抛错按「已确认结束」处理，回滚继续释放插件，跳过释放只保留给派发后随 Dispatcher 拆除无法确认的情形；加载回滚的清理错误作为内部 `AggregateException` 记入结论并写诊断，对外消息保持通用（WPF 135 项、Legacy 26 项、框架 147 项、Spike 13 项全绿）。运行期插件 API、贡献快照与受控 GC 验证仍未实现。
- 前置依赖：运行时插件生命周期状态机。不能只把现有 `StartupPluginRuntime.Dispose()` 包装成热卸载；目标生命周期见 [`plugin-system-design.md`](plugin-system-design.md) 第 6 节，Phase 1 状态机设计稿见 [`plugin-lifecycle-state-machine.md`](plugin-lifecycle-state-machine.md)。

### 2. 资源装载：`IResourceProvider` 与资源清单

- 宿主新增 `IResourceProvider`（工作名）：按稳定 key 返回受信任 URI 或只读流，调用方不感知物理路径。
- `plugin.json` 增加 `resources` 清单（逻辑 key → 插件包内相对路径）；图标、图片、字符串统一走 key，不再由宿主直接拼路径。
- 装载时校验越界和文件身份；插件不得自由读取插件目录之外的任意文件。
- Process 形态通过 IPC 取资源，宿主不直接读取插件目录。
- **进度（2026-12-03）**：启动期内进程部分已接入。`plugin.json` 的 `Resources`（逻辑 key → 插件目录内相对路径）在发现阶段校验（空 key/路径、完全同名与大小写重复、绝对路径、`..` 越界、文件不存在、路径经过符号链接/目录联接、归属无法验证均拒绝）；每个被接受插件获得 `IResourceProvider`，经宿主容器中的 `IPluginResourceCatalog` 按插件 Id 取得；句柄开始清理后拒绝新访问，入口不持有长驻流。校验只覆盖装载时刻，之后的文件系统变更不重新验证；插件仍是受信任代码，这不是沙箱。
- **进度（2026-12-16）**：运行期命令贡献通过 `ICommandRegistry` 发布纯数据快照，WPF 宿主按命令 ID 路由，`IWpfCommandSurface.OpenIcon` 通过插件 ID 和 `IconKey` 读取清单资源。显示文本由登记方提供，未实现通用 UI 资源协议或 Process IPC。详见[模块协作与插件命令](collaboration-and-contributions.md)。

### 3. 语言中立边界：`runtime` 与贡献协议

- `plugin.json` 增加 `runtime`（`dotnet-inprocess` / `process` / `metadata` / `webview`）与 `protocolVersion`；其中 `webview` 为保留值，暂不纳入核心。
- 宿主只依赖「贡献协议 + IPC schema」；`runtime=dotnet-inprocess` 的 .NET ALC 只是其中一种实现，不是插件模型本身。
- 该项属于 Phase 5，必须与插件生命周期状态机一起设计；完成前不得宣称插件系统已语言中立。
- `process` 提供崩溃与运行时隔离，不是 OS 级安全沙箱；安全沙箱属于执行面，见上文「三条隔离面」。
- **进度（2026-12-03）**：清单 schema 与执行形态字段已接入启动期。`schemaVersion` 缺省按 1，未知版本、非 `dotnet-inprocess` 的 `runtime`、未知顶层字段均按 `ManifestUnsupported` 拒绝单个插件；`protocolVersion` 存在时必须是正整数，当前只校验与透传，不做协商；`PluginDescriptor` 暴露 `Runtime`/`ProtocolVersion` 供诊断与后续分流。`process`/`metadata`/`webview` 形态、贡献协议与 IPC schema 仍未实现，不得宣称语言中立。

三项的契约细节分别对应 [`plugin-system-design.md`](plugin-system-design.md) 的 schema、共享程序集与 runtime lifecycle 章节。

## UI Shell 依赖边界

目标：后续增加非 WPF Shell 时，复用核心、业务逻辑和只使用中立契约的插件。视图、平台资源和操作窗口的插件仍需适配。当前只有 WPF 图形实现；通用 .NET 目标不等于已经在其他系统验收。审查证据和迁移顺序见[框架演进计划](framework-evolution-plan.md)。

### 分层规则

| 层 | 允许引用的类型 | 当前对应内容 | 增加非 WPF Shell 时 |
| --- | --- | --- | --- |
| A. 核心层 | BCL 与 `Microsoft.Extensions.*`；禁止任何 UI 框架命名空间 | `Axinyp.AppFramework`（net11.0）、Abstractions 的 net11.0 面、`WhiteBoard.Client.Application.Contracts`、`LegacyAdapters` | 直接复用，不改 |
| B. UI 中立表示契约 | 禁止 UI 框架类型；只允许 `Type`、`string`、`record`、`Uri`、`Task`、`EventHandler` 等 BCL 类型 | 通用目标中的命令贡献、确认与通知；`Abstractions/Wpf` 中的部分导航、对话框等仅为中立化候选 | 复用契约，新增 Shell 实现 |
| C. Shell 适配器 | 允许对应 UI 框架类型 | `Axinyp.AppFramework.Wpf`、Client 视图与控制 | 新增 `Hosting.Avalonia` / `Hosting.Maui` |

层次与包不一一对应。`Abstractions` 的 `net11.0` 资产包含 A 层和部分 B 层；`net11.0-windows` 资产还包含 C 层接口并启用 WPF。[包消费实测](framework-evolution-plan.md#d1-1-包消费验证)确认：目标为 `net11.0-windows` 的控制台即使只引用 Core，也会通过 Abstractions 引入 WindowsDesktop；同一台 Windows 机器上使用 `net11.0` 则不会。是否需要桌面运行时取决于目标框架和资产选择，不能只看 Core 的项目文件或消费端的 `UseWPF`。

### 当前契约归类

签名没有直接暴露 WPF 控件，但仍只在 Windows 资产中提供的候选契约（迁移前还要核对语义与对象生命周期）：

- 导航：`INavigationService`、`NavigationContext`、`NavigationKind`、`NavigationResult`、`NavigationFailureKind`、`INavigationAware`、`IConfirmNavigation`。
- 对话框：`IDialogAware`、`IDialogResult`、`DialogResult`、`DialogParameters`。
- `IViewLocator` 返回的具体视图类型、静态贡献的 `Type` 和 `ThemeDescriptor.ResourceUri` 中的 `pack://` 地址可能绑定平台。映射留在适配器；动态命令使用 `CommandContribution` 和图标 key。
- `NavigationResult.CancelledByViewModel` 已不依赖 `WpfHostingEventIds`，取消事件编号保持 1101。上述导航与对话框声明已在独立 `net11.0` 项目编译通过，并未改变现有包的公开类型。

[跨宿主验证](framework-evolution-plan.md#d1-1-中立表示契约验证)中，同一报表模块只表达“选择格式、打开预览”。宿主区分对话框取消、调用方取消、离开被拒和技术失败。区域名、Owner 和控件只出现在 WPF 适配器里。业务专用接口先由消费方定义，不直接提升为框架公共 API。

直接使用 WPF 类型或承担 WPF 专属职责的接口与实现（留在 C 层）：

- `IWindowManager`（返回 `Window`）。
- `IDialogService`（拥有者参数为 `Window`）。
- `IRegion`（暴露 `FrameworkElement`）。
- `IRegionManager`（注册 `ContentControl`）。
- `IUiDispatcher`（`Dispatcher` 与 `DispatcherPriority`）。
- `IWpfCommandSurface`、`IWpfInteractionPresenter`（窗口、菜单容器、快捷键及通知展示）。
- `WpfHostingEventIds` 是 WPF 诊断目录，本身不是控件依赖。中立契约不应反向读取该目录。

### 编写规则

1. A 层禁止出现 `System.Windows`、`Avalonia.*`、`Microsoft.Maui.*` 等 UI 命名空间；Abstractions 已用 `net11.0` 目标的条件编译排除 `Wpf/**`，新增核心代码继续遵守。
2. C 层之间禁止互相引用；WPF / Avalonia / MAUI 适配器只允许引用 A、B 层。
3. 插件的 UI 贡献只能是 B 层元数据，由 Shell 决定如何渲染；插件契约中不得出现具体 UI 类型。
4. 主题 ID 等中立描述放在 B 层，资源地址映射、`ResourceDictionary` 等应用动作放在 C 层；`IResourceProvider` 属于 A 层。
5. 平台能力（文件选择、剪贴板、原生对话框）必须经接口调用，ViewModel 不得直接引用 UI 框架 API。接口归属遵循「框架定义、Shell 或应用实现」，具体实现类不属于边界违规。

`IWhiteboardFilePicker` + `NativeWhiteboardFilePicker` 已按这个模式工作：接口与实现都在应用层，由 DI 注入。当前形态成立；只有需要跨 Shell 复用该能力时，才把接口上移到 B 层，实现仍留在各自 Shell 或应用。

6. 迁移先验证无界面与 WPF 宿主共享同一业务模块，再调整最小契约集合。命名空间和程序集迁移需单独验证既有消费者和插件的类型身份，不能把批量改名作为中立化。

### 现在就做的三件事

1. 增加架构测试（已落地）：`tests/Axinyp.AppFramework.Tests/ArchitectureBoundaryTests.cs` 与 `tests/WhiteBoard.Client.Tests/ArchitectureBoundaryTests.cs` 断言 A 层程序集不引用 PresentationFramework/WindowsBase/Avalonia/MAUI 及 Shell 适配器。
2. 新代码按上表归位；核心逻辑（协调器、保存协议、DTO）不进 `Hosting.Wpf`。
3. 先用非 WPF 消费项目验证包依赖和契约可用性；第二套图形适配器等待真实需求。

## 为什么要有 Abstractions

框架拆分后的核心目标不是“多一个项目”，而是明确类型身份边界。

如果公共接口同时存在于：

- `Axinyp.AppFramework`
- `Axinyp.AppFramework.Wpf`
- 插件程序集自己的引用副本

那么就会出现典型问题：

1. 名字一样，但 CLR 看来不是同一个类型；
2. 插件里的 `IModule` / `IViewLocator` / `IWpfUiContributionProvider` 无法和宿主侧强制转换；
3. 测试、样例、消费者项目会在不同实现包之间产生重复依赖；
4. 即使只做本地包消费，不做线上发布，这类类型冲突也会在外部恢复与编译时被放大，排查成本高于源码期。

因此当前架构要求：

- **所有稳定公共契约只保留在 `Axinyp.AppFramework.Abstractions`**；
- `Axinyp.AppFramework` 与 `Axinyp.AppFramework.Wpf` 只保留默认实现和实现专属辅助类型；
- 插件共享程序集时，优先共享 Abstractions，而不是整个实现包。

## 多目标策略

`Axinyp.AppFramework.Abstractions` 采用多目标：

- `net11.0`
- `net11.0-windows`

这样做的原因是：

- 核心宿主能力不应被 `System.Windows*` 绑定污染；
- WPF 公共契约又确实需要 `Window`、`FrameworkElement`、`ContentControl` 等类型；
- 保持一个统一的包名，比再拆第二个 `*.Abstractions.Wpf` 更容易让消费者理解和引用。

具体规则：

- `net11.0` 只包含核心抽象；
- `net11.0-windows` 同时包含核心抽象与 WPF 抽象；
- WPF 类型不通过核心全局 using 暴露，而是在对应契约文件内局部声明依赖。

## 各层职责边界

### Axinyp.AppFramework.Abstractions

负责：

- 模块契约；
- 生命周期契约；
- 启动任务契约；
- 插件发现结果契约；
- 设置/本地化抽象；
- WPF 表示层公共契约；
- 主题与 UI Contribution 元数据契约。

不负责：

- 运行时调度；
- JSON 序列化实现；
- WPF 视觉树操作；
- ALC 生命周期管理；
- 默认主题应用、默认导航、默认对话框等具体行为。

### Axinyp.AppFramework

负责：

- 在 Build 前收集模块；
- 进行模块依赖排序、重复校验、缺失依赖检测；
- 启动/停止模块异步生命周期；
- 发现启动期插件并使用 collectible ALC 加载；
- 提供本地 JSON 设置与基于 `ResourceManager` 的本地化实现。

### Axinyp.AppFramework.Wpf

负责：

- 显式 View 注册与 View 定位；
- Window 管理；
- Region 注册与导航；
- 对话框生命周期；
- 动态主题应用；
- 动态本地化绑定源；
- UI Contribution 聚合目录。

## 关键运行流程

### 1. 模块装配流程

1. 调用方通过 `AddModularHosting()` 初始化宿主核心服务；
2. 通过 `AddModule(...)` 暂存模块；
3. `BuildModularHost()` 时统一执行：
   - 模块重复校验；
   - 依赖排序；
   - `ConfigureServices` 调用；
   - `IModuleCatalog` 冻结写入容器；
4. Host 启动后，由生命周期服务执行：
   - `InitializeAsync`；
   - `IStartupTask.ExecuteAsync`；
   - `StartAsync`；
   - 停止阶段反向执行 `StopAsync`。

### 2. 启动期插件流程

1. 读取每个插件目录中的 `plugin.json`；
2. 校验清单字段、重复插件 ID、缺失依赖、依赖环；
3. 使用 `AssemblyLoadContext` 隔离加载插件程序集；
4. 共享 Abstractions 程序集，确保宿主与插件看到的是同一份公共接口类型；
5. 把发现到的模块回灌到模块装配流程中。

### 3. WPF 表示层流程

1. 调用方显式注册 `ViewModel -> View` 映射；
2. `IWindowManager` / `INavigationService` / `IDialogService` 根据映射创建 View；
3. `ViewCompositionFactory` 统一生成 `View + ViewModel + Scope` 组合；
4. 区域切换、窗口关闭、对话框结束时统一释放 scope；
5. 所有 WPF UI 调度通过可替换的 `IUiDispatcher` 边界，关闭后拒绝新工作；
6. UI Contribution 只返回元数据，最终如何渲染交给具体 Shell 决定；每个 Provider 在独立 scope 中执行，snapshot 不保留 Provider 实例。

## 本地包验证策略

当前仓库只验证“本地可打包、可恢复、可编译”，不做线上发布。

因此当前工程化目标是：

1. `dotnet build` 通过；
2. `dotnet test` 通过；
3. `dotnet pack` 生成可用本地包；
4. 外部消费者通过本地目录源恢复这些包并完成最小宿主编译；
5. 若本地包消费链路成立，再考虑是否需要回接业务项目。

这也是 `consumer-smoke/` 存在的原因：它不是业务项目，也不是样例项目，而是专门验证“离开源码 ProjectReference 之后，包依赖声明是否仍然成立”。`BasicHost` 和 `consumer-smoke` 的启动示例都应复用 `WpfApplicationLifecycle.RunAsync`，避免各消费者重复实现 OnExit 停止和释放 Host 的异步编排。

## 当前短板与长期优化方向

下面这些内容不是“现在不能用”，而是“开始真实业务回接后大概率会持续暴露并需要迭代补强”的部分。

### 2. 失败诊断的公共安全边界

框架对“可恢复失败”同时提供两层信息：

- `IPluginCatalog.Failures`、`IWpfUiContributionCatalog.Failures` 和 `NavigationResult` 只包含稳定的失败分类、诊断代码、异常类型名与安全上下文，可由 consumer 用于显示、重试策略或支持请求关联；
- 原始 `Exception` 只写入框架的 `ILogger` 事件，绝不保存在公共 failure 结果、导航结果或冻结 catalog 中。

此边界既避免将异常文本、导航参数或 Provider 返回对象泄露给 UI，也避免公共失败对象强引用可收集插件 ALC 中的异常图。当前稳定事件编号范围为：

- 插件发现：`1040`；
- WPF 导航：`1100–1104`；
- WPF UI Contribution：`1140–1145`。

Consumer 应向用户展示 public result 的安全消息和诊断代码；日志系统则可借由同一代码、EventId 和结构化属性定位根因。导航日志明确不会记录 `NavigationContext.Parameter`。

### 3. Shell 层仍然偏薄

当前基础设施已经具备 Window / Region / Navigation / Dialog / Theme / Localization 的底座，
但还没有形成一个真正标准化的 Shell 组织模型，例如：

- 菜单、工具栏、状态栏的统一宿主结构；
- 导航页、工作区、设置页、浮窗之间的组合规范；
- UI Contribution 最终如何稳定落到 Shell 上的推荐实现；
- 多窗口应用下的主窗口 / 子窗口 / 模态对话框组织约定。

这意味着当前更像“底座 + 扩展点”，还不是“完整应用骨架”。

**长期优化建议：**

1. 增加一个可选 Shell 包或 Shell 样例；
2. 抽象菜单、工具栏、状态栏、设置页容器模型；
3. 为 UI Contribution 提供一套参考渲染实现；
4. 给出单窗口 / 多窗口应用的官方推荐组织方式。

### 2. 可观测性与诊断能力还不够厚

当前已经有较清晰的代码注释和异常路径，但运行时诊断层面仍可增强：

- 模块装配顺序的结构化日志；
- 插件发现、依赖校验、程序集共享命中的日志；
- Region 注册、导航失败、Dialog 关闭失败的诊断输出；
- Theme / Localization 切换的状态变化日志；
- 对外暴露更稳定的异常信息和错误码语义。

**长期优化建议：**

1. 为关键流程定义统一日志事件 ID；
2. 把插件加载、模块排序、导航失败整理为可观察事件；
3. 必要时增加诊断快照或调试辅助 API；
4. 为最常见失败路径补充“面向使用者”的错误提示文案。

### 4. WPF 线程模型已收敛，仍需扩大边界验证

当前 `IUiDispatcher` 已将 Window / Navigation / Dialog / Theme / Localization 的 Dispatcher 访问收敛为可替换、可等待的统一入口。Dispatcher 关闭后，框架拒绝新的 UI 工作；Region 则遵循“可用时脱离视觉树、关闭期仍释放 scope”的双阶段清理规则。

后续仍应继续增加：

- 更复杂 UI 生命周期场景的可控性；
- Dispatcher 的检查后、执行前关闭竞态覆盖；
- 线程模型与资源释放时序图。

### 4. 测试覆盖已经可用，但还不算“框架级充分”

当前 build/test 已经证明主链路可用，但边角路径仍然值得继续压测：

- Dispatcher 正在关闭时的窗口/导航/主题切换行为；
- Dialog 提前关闭、请求关闭与异常关闭路径；
- Region 快速切换与回退边界；
- 插件版本冲突、依赖链更复杂时的行为；
- Theme / Localization 资源缺失时的降级路径；
- 本地包消费者在 Release / clean restore 场景下的持续稳定性。

**长期优化建议：**

1. 继续补 WPF 基础设施边界测试；
2. 增加更复杂插件图测试；
3. 把 `consumer-smoke` 纳入长期验证策略；
4. 逐步建立“回接业务场景 -> 回归测试 -> 修复抽象”的闭环。

### 5. 插件模型当前仍是启动期插件，不是完整运行时扩展系统

这是一个非常重要的边界：

当前插件模型承诺的是：

- 构建前发现；
- 启动期加载；
- 每个插件使用 collectible `AssemblyLoadContext` 做依赖隔离；
- 共享经过身份约束的公共契约；
- 生命周期跟随宿主释放，并在 Host Dispose 时反向清理后调用 `Unload()`。

插件代码被视为受信任代码。`AssemblyLoadContext` 不是安全边界，也不能阻止插件访问宿主进程允许访问的资源。

当前**不承诺**：

- 运行时热插拔或无重启 reload；
- 插件商店、插件停用 / 重新加载管理界面；
- 运行时 UI 动态增删；
- 以完整性元数据或 allowlist 代替沙箱、权限隔离或代码信任决策。

当前入口程序集、assembly resolution、exported type discovery、module activation 和 module lifecycle 的错误仍需要进一步拆分为稳定 failure taxonomy；不能把所有 `GetExportedTypes()` / `Activator.CreateInstance()` 失败都理解为同一类 assembly load 错误。

未来运行时插件系统必须单独完成：

1. 版本化 `plugin.json` schema、依赖版本范围和 host API compatibility；
2. shared assembly 的版本/public key 身份校验与 managed/native resolver tracing；
3. stop work、取消并等待任务、WPF detach、scope/module dispose、引用清理、ALC unload 的状态机；
4. WPF catalog snapshot、refresh rollback 和 navigation/resource/event 引用卫生；
5. 真实 DLL fixture、WeakReference GC、Dispatcher closing 与卸载后 reload 隔离测试。

完整设计和审批边界见 [`docs/plugin-system-design.md`](plugin-system-design.md)。

**长期优化建议：**

1. 先把启动期插件打磨稳定；
2. 先完成设计评审和真实 fixture 测试，再决定是否需要运行时插件系统；
3. 若真的要做，必须单独设计插件状态机、UI 热更新策略和资源回收模型；
4. 不建议在当前阶段直接把启动期插件强行演化为热插拔系统。

### 6. 真实业务回接后很可能还会暴露 API 语义细节问题

这是正常现象，而且几乎不可避免。

目前框架已经通过：

- 源码内 build/test；
- 本地打包；
- 本地消费者恢复编译。

但这还不等价于“已经完全通过真实业务验证”。

真实业务回接后可能继续暴露：

- 某些扩展点名字不够直观；
- 某些默认实现太刚性；
- 某些抽象放在 Abstractions 还是实现层需要再调整；
- 某些启动时机与业务初始化顺序会冲突；
- Shell 与业务模块边界还需要再细分。

**长期优化建议：**

1. 把真实业务回接当作第二轮架构验证；
2. 所有回接中暴露的问题优先记入文档，再决定是否下沉为框架能力；
3. 避免在没有业务证据时继续过度抽象。

## 业务回接前的实施原则

在开始把旧 `WhiteBoard.Framework.Hosting*` 回接到 `Axinyp.AppFramework*` 之前，建议遵循以下原则：

1. **先做最小回接，不做大爆炸式替换**
   - 先选主窗口启动链路、基础导航、设置或一个对话框进行验证；
   - 不要一开始就把所有业务模块、插件和 Shell 逻辑同时迁过去。

2. **优先验证主链路，不优先追求抽象完美**
   - 重点验证启动、显示窗口、导航、主题、本地化、设置是否顺畅；
   - 抽象缺口先记录，等出现真实阻力再收敛。

3. **每暴露一个短板，都先写入文档再修**
   - 防止修完就忘；
   - 也防止同类问题在后续迁移阶段反复出现。

4. **坚持“一轮回接，一轮回归验证”**
   - 每完成一批迁移，就重新 build/test；
   - 必要时新增针对真实业务问题的回归测试。

## 迭代验证策略

后续建议采用以下固定节奏：

### 第 1 阶段：最小业务回接验证

目标：

- 使用真实业务项目验证主窗口启动；
- 验证一个 Region 导航链路；
- 验证一个设置或主题切换链路；
- 验证一个对话框链路。

输出：

- 记录第一批 API 不顺手点；
- 记录第一批 Shell 缺口；
- 记录第一批生命周期或线程问题。

### 第 2 阶段：框架回收修正

目标：

- 根据真实问题修正抽象；
- 补充对应测试；
- 更新 README / architecture / DESIGN 文档。

输出：

- 第二轮更稳定的基础设施边界。

### 第 3 阶段：扩大业务覆盖面

目标：

- 继续迁移更多模块；
- 验证 UI Contribution、插件、设置分类、复杂导航等场景；
- 累积更完整的使用范式。

输出：

- 真正接近“可长期复用的内部通用框架”。

## 当前约束

- 不承诺运行时热插拔 UI；当前仅保证“构建前发现与加载”的启动期插件模型；
- 不引入额外第三方 IoC 容器；
- 不默认使用命名约定扫描；
- 启动期插件模块不再注册进宿主根容器：每个被接受插件拥有独立 `ServiceProvider`（白名单转发宿主生命周期/配置/日志服务），插件之间互不可见；宿主根容器无法解析插件服务。生命周期订阅经 `LifetimeSubscriptionRegistry` 统一持有与退订，同步释放入口按异步语义完成，宿主终结路径切断框架侧对插件模块的引用；契约细节见 [`plugin-lifecycle-state-machine.md`](plugin-lifecycle-state-machine.md)；
- 插件清单当前有 `SchemaVersion`（缺省 1）、`Id`、`Version`、`EntryAssembly`、依赖 ID、`Resources`、`Runtime`（仅 `dotnet-inprocess`）与 `ProtocolVersion`（仅校验透传）；未知 schema、未知 runtime 与未知顶层字段按 `ManifestUnsupported` 拒绝；语言中立形态见「已确认的演进项 3」；
- 执行沙箱与插件隔离解耦：当前不提供执行沙箱，ALC 不作为任何安全边界；
- 非 WPF Shell（Avalonia / MAUI）仅保留边界，当前不实现；新增核心代码不得引用任何 UI 框架命名空间；
- 当前不做任何线上包发布动作，只保留本地包与本地消费者验证能力；
- 所有关键边界代码必须带清晰中文注释，优先解释“为什么这样设计”和“调用时机/限制条件”。
