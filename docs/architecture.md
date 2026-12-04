# 架构说明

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
│ net10.0：模块 / 生命周期 / 启动 / 设置 / 本地化 / 插件契约                 │
│ net10.0-windows：WPF 表示层契约                                           │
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
| 资源独立接口装载 | 主题经 `IThemeService` 以资源字典描述符装载，本地化经 `ILocalizationService`；UI 贡献只提供 key；插件资源经 `IPluginResourceCatalog`/`IResourceProvider` 按清单 key 取值 | 部分落地：插件资源清单已接入启动期内进程；UI 贡献 key 化与 Process IPC 见「已确认的演进项 2」 |
| 插件独立隔离，不强依赖语言 | collectible ALC + `AssemblyDependencyResolver` 做依赖隔离；manifest 已有 `runtime`/`protocolVersion`，但仅支持 `dotnet-inprocess` | 隔离已落地；语言中立未落地，边界见「已确认的演进项 3」 |

两条生命周期必须分开理解：实例的创建、共享与释放由 DI 的 Singleton / Scoped / Transient 和 scope 释放决定；应用级顺序只由 `IApplicationLifetime` 与框架启停编排推进，业务代码不得自行改变状态。

### 三条隔离面

- **扩展面**：内部受信任插件，使用 ALC 做依赖隔离，不是安全边界，不做沙箱化。
- **执行面（规划）**：Agent 或自动化执行的命令、生成的代码，需要独立执行边界（进程、远程或 WASM 后端）；当前未实现，不进入现有承诺。
- **数据面（启动期已接入）**：插件资源由 manifest `resources` 清单声明，经 `IPluginResourceCatalog`/`IResourceProvider` 收敛为插件目录内的 URI 或只读流；插件仍是进程内受信任代码，该收敛不是沙箱，Process 形态的 IPC 取值未实现。

沙箱只属于执行面，不能替代插件加载器，也不能把 ALC 描述为安全沙箱。演进依据见 [`wpf-hosting-furion-evolution-plan.md`](wpf-hosting-furion-evolution-plan.md) 与 [`furion-microkernel-source-audit.md`](furion-microkernel-source-audit.md)。

## 已确认的演进项

下面三项是让四原则完整覆盖插件面的必要改动，方向已确认；第 1、2 项已有启动期子集落地，第 3 项的 schema 与执行形态字段已接入启动期解析（见各自进度），其余部分仍未实现。未实现部分不得作为现有能力对外说明。

### 1. 插件级 DI：独立 `ServiceProvider`

- 每个插件拥有独立 `ServiceProvider`（根 scope），插件实例、单例与模块生命周期都由该容器持有。
- 插件模块不再注册进宿主根容器；宿主侧只保留插件句柄、状态与贡献快照。
- 卸载顺序固定为：停止接受新工作 → 释放插件服务容器 → 清理宿主侧引用 → `AssemblyLoadContext.Unload()` → 用诊断确认可收集。
- **进度（2026-12-04）**：独立容器已接入。每个被接受插件拥有独立 `ServiceProvider`，模块 `ConfigureServices` 写入插件集合而不进入宿主根容器；白名单（`ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`）契约由宿主独占：构建前剔除插件同名注册，再追加宿主实例；其所在程序集（含 `Logging.Abstractions`/`Hosting.Abstractions`）默认落入插件共享程序集边界；容器 `ValidateOnBuild` 在宿主构建阶段暴露缺失依赖，构建失败逆序回滚已建容器；插件模块 `ModuleContext.Services` 指向插件容器，插件 `IStartupTask` 在宿主任务之后执行，插件容器内 `IApplicationLifetimeAware` 继续收到状态回调。行为变化：宿主根容器不再能解析插件服务，插件之间互不可见。运行期插件 API、贡献快照与受控 GC 验证仍未实现。
- 前置依赖：运行时插件生命周期状态机。不能只把现有 `StartupPluginRuntime.Dispose()` 包装成热卸载；目标生命周期见 [`plugin-system-design.md`](plugin-system-design.md) 第 6 节，Phase 1 状态机设计稿见 [`plugin-lifecycle-state-machine.md`](plugin-lifecycle-state-machine.md)。

### 2. 资源装载：`IResourceProvider` 与资源清单

- 宿主新增 `IResourceProvider`（工作名）：按稳定 key 返回受信任 URI 或只读流，调用方不感知物理路径。
- `plugin.json` 增加 `resources` 清单（逻辑 key → 插件包内相对路径）；图标、图片、字符串统一走 key，不再由宿主直接拼路径。
- 装载时校验越界和文件身份；插件不得自由读取插件目录之外的任意文件。
- Process 形态通过 IPC 取资源，宿主不直接读取插件目录。
- **进度（2026-12-03）**：启动期内进程部分已接入。`plugin.json` 的 `Resources`（逻辑 key → 插件目录内相对路径）在发现阶段校验（空 key/路径、完全同名与大小写重复、绝对路径、`..` 越界、文件不存在、路径经过符号链接/目录联接、归属无法验证均拒绝）；每个被接受插件获得 `IResourceProvider`，经宿主容器中的 `IPluginResourceCatalog` 按插件 Id 取得；句柄开始清理后拒绝新访问，入口不持有长驻流。校验只覆盖装载时刻，之后的文件系统变更不重新验证；插件仍是受信任代码，这不是沙箱。UI 贡献 key 化与 Process IPC 仍未实现。

### 3. 语言中立边界：`runtime` 与贡献协议

- `plugin.json` 增加 `runtime`（`dotnet-inprocess` / `process` / `metadata` / `webview`）与 `protocolVersion`；其中 `webview` 为保留值，暂不纳入核心。
- 宿主只依赖「贡献协议 + IPC schema」；`runtime=dotnet-inprocess` 的 .NET ALC 只是其中一种实现，不是插件模型本身。
- 该项属于 Phase 5，必须与插件生命周期状态机一起设计；完成前不得宣称插件系统已语言中立。
- `process` 提供崩溃与运行时隔离，不是 OS 级安全沙箱；安全沙箱属于执行面，见上文「三条隔离面」。
- **进度（2026-12-03）**：清单 schema 与执行形态字段已接入启动期。`schemaVersion` 缺省按 1，未知版本、非 `dotnet-inprocess` 的 `runtime`、未知顶层字段均按 `ManifestUnsupported` 拒绝单个插件；`protocolVersion` 存在时必须是正整数，当前只校验与透传，不做协商；`PluginDescriptor` 暴露 `Runtime`/`ProtocolVersion` 供诊断与后续分流。`process`/`metadata`/`webview` 形态、贡献协议与 IPC schema 仍未实现，不得宣称语言中立。

三项的契约细节分别对应 [`plugin-system-design.md`](plugin-system-design.md) 的 schema、共享程序集与 runtime lifecycle 章节。

## UI Shell 依赖边界

目标：后续增加非 WPF Shell（Avalonia / MAUI）时，核心、业务和插件不需要重写，只新增 Shell 适配器。边界按三层划分，新代码必须落在明确的层里。

### 分层规则

| 层 | 允许引用的类型 | 当前对应内容 | 增加非 WPF Shell 时 |
| --- | --- | --- | --- |
| A. 核心层 | BCL 与 `Microsoft.Extensions.*`；禁止任何 UI 框架命名空间 | `Axinyp.AppFramework`（net10.0）、Abstractions 的 net10.0 面、`WhiteBoard.Client.Application.Contracts`、`LegacyAdapters` | 直接复用，不改 |
| B. UI 中立表示契约 | 禁止 UI 框架类型；只允许 `Type`、`string`、`record`、`Uri`、`Task`、`EventHandler` 等 BCL 类型 | 目前寄居在 `Abstractions/Wpf` 的导航、对话框、UI 贡献与主题契约 | 复用契约，新增 Shell 实现 |
| C. Shell 适配器 | 允许对应 UI 框架类型 | `Axinyp.AppFramework.Wpf`、Client 视图与控制 | 新增 `Hosting.Avalonia` / `Hosting.Maui` |

包名保持现状：`Axinyp.AppFramework.*` 的 net10.0 目标是 A 层，net10.0-windows 目标才包含 C 层。在第二个 Shell 立项前不拆包，避免无证据的重构；立项时再拆为「核心 Abstractions + Shell 专属 Abstractions」。

### 当前契约归类

已具备 UI 中立性（只有 BCL 类型，可下沉 A/B 层）：

- 导航：`INavigationService`、`IViewLocator`、`NavigationContext`、`NavigationKind`、`NavigationResult`、`NavigationFailureKind`、`INavigationAware`、`IConfirmNavigation`。
- 对话框：`IDialogAware`、`IDialogResult`、`DialogResult`、`DialogParameters`。
- 贡献与主题：`IWpfUiContributionProvider` 及其记录类型（内容只有 `Type`、`string`、枚举）、`ThemeDescriptor`、`IThemeService` 的方法签名。
- 说明：`NavigationResult.CancelledByViewModel` 目前引用 `WpfHostingEventIds`，下沉时需把事件编号移到 UI 中立的事件目录。

真正绑定 WPF 类型（必须留在 C 层）：

- `IWindowManager`（返回 `Window`）。
- `IDialogService`（拥有者参数为 `Window`）。
- `IRegion`（暴露 `FrameworkElement`）。
- `IRegionManager`（注册 `ContentControl`）。
- `IUiDispatcher`（`Dispatcher` 与 `DispatcherPriority`）。
- `WpfHostingEventIds`（WPF 导航事件编号）。

### 编写规则

1. A 层禁止出现 `System.Windows`、`Avalonia.*`、`Microsoft.Maui.*` 等 UI 命名空间；Abstractions 已用 `net10.0` 目标的条件编译排除 `Wpf/**`，新增核心代码继续遵守。
2. C 层之间禁止互相引用；WPF / Avalonia / MAUI 适配器只允许引用 A、B 层。
3. 插件的 UI 贡献只能是 B 层元数据，由 Shell 决定如何渲染；插件契约中不得出现具体 UI 类型。
4. 主题描述放在 B 层，`ResourceDictionary` 等应用动作放在 C 层；`IResourceProvider` 属于 A 层。
5. 平台能力（文件选择、剪贴板、原生对话框）必须经接口调用，ViewModel 不得直接引用 UI 框架 API。接口归属遵循「框架定义、Shell 或应用实现」，具体实现类不属于边界违规。

`IWhiteboardFilePicker` + `NativeWhiteboardFilePicker` 已按这个模式工作：接口与实现都在应用层，由 DI 注入。当前形态成立；只有需要跨 Shell 复用该能力时，才把接口上移到 B 层，实现仍留在各自 Shell 或应用。
6. 第二个 Shell 立项时的迁移顺序：先把 B 层契约从 `Abstractions/Wpf` 移到核心目标并改名 `IWpfUiContribution*` → `I*Contribution`；WPF 专属接口保留在 Shell 包；同一批次修改所有消费者，不保留两套契约。

### 现在就做的三件事

1. 增加架构测试（已落地）：`tests/Axinyp.AppFramework.Tests/ArchitectureBoundaryTests.cs` 与 `tests/WhiteBoard.Client.Tests/ArchitectureBoundaryTests.cs` 断言 A 层程序集不引用 PresentationFramework/WindowsBase/Avalonia/MAUI 及 Shell 适配器。
2. 新代码按上表归位；核心逻辑（协调器、保存协议、DTO）不进 `Hosting.Wpf`。
3. 非 WPF Shell 只记入预留，不提前实现；出现第二个真实消费者时再执行契约迁移和 Shell 适配器。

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

- `net10.0`
- `net10.0-windows`

这样做的原因是：

- 核心宿主能力不应被 `System.Windows*` 绑定污染；
- WPF 公共契约又确实需要 `Window`、`FrameworkElement`、`ContentControl` 等类型；
- 保持一个统一的包名，比再拆第二个 `*.Abstractions.Wpf` 更容易让消费者理解和引用。

具体规则：

- `net10.0` 只包含核心抽象；
- `net10.0-windows` 同时包含核心抽象与 WPF 抽象；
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
- 启动期插件模块当前注册进宿主容器；插件级 scope 边界已接入，但插件级独立 `ServiceProvider` 与实例隔离见「已确认的演进项 1」，完成前不得宣称插件实例已隔离；
- 插件清单当前有 `SchemaVersion`（缺省 1）、`Id`、`Version`、`EntryAssembly`、依赖 ID、`Resources`、`Runtime`（仅 `dotnet-inprocess`）与 `ProtocolVersion`（仅校验透传）；未知 schema、未知 runtime 与未知顶层字段按 `ManifestUnsupported` 拒绝；语言中立形态见「已确认的演进项 3」；
- 执行沙箱与插件隔离解耦：当前不提供执行沙箱，ALC 不作为任何安全边界；
- 非 WPF Shell（Avalonia / MAUI）仅保留边界，当前不实现；新增核心代码不得引用任何 UI 框架命名空间；
- 当前不做任何线上包发布动作，只保留本地包与本地消费者验证能力；
- 所有关键边界代码必须带清晰中文注释，优先解释“为什么这样设计”和“调用时机/限制条件”。
