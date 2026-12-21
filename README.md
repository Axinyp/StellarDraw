# Axinyp.AppFramework

基于 **Microsoft Generic Host + Microsoft DI + CommunityToolkit.Mvvm** 的模块化应用基础设施。宿主核心面向通用 .NET，当前提供的图形界面适配器是 WPF。

它的定位不是“另一个大而全的 UI 框架”，而是提供一套足够稳定、足够透明、足够易于调试的宿主底座，让业务项目可以在不引入额外 IoC 容器和隐式约定的前提下，获得模块化、导航、对话框、主题、本地化与插件装配能力。

## 实施进度

当前完成度、逐项证据与待办见 [PROGRESS.md](PROGRESS.md)。该看板由 [docs/progress/plan.json](docs/progress/plan.json) 生成，运行 `node tools/progress/status.mjs --write` 可重新扫描仓库证据并刷新。

**框架最新推进版本：[V1.2 · 中立契约与商业交付](docs/framework-evolution-plan.md#当前推进)**（2026-12-21）。[D1-0 构建](docs/framework-evolution-plan.md#d1-0-验收记录)与 [D1-1 双平台验收](docs/framework-evolution-plan.md#d1-1-双平台验收)已通过。D1-2 已处理协作回调自等待与[运行期卸载的等待取消](docs/framework-evolution-plan.md#d1-2-运行期卸载的等待与清理)，继续验证宿主停止与释放。

## 设计目标

- 提供模块化、生命周期、插件装配、设置、日志、配置能力；
- 提供 Window、Region、Navigation、Dialog、Theme、Localization 等 WPF 基础设施；
- 保持 API、关键实现与对外文档拥有完整中文注释；
- 先以独立框架演进，再由业务项目以“消费者”身份回接；
- 优先保证可诊断性、可维护性和类型边界清晰，而不是追求大量隐式魔法。

## 解决方案结构

仓库维护两条主线，并提供三个活动 solution 视图和一个冻结基线 solution：

```text
Axinyp.AppFramework.slnx  基础设施主线
├── Axinyp.AppFramework.Abstractions
├── Axinyp.AppFramework
├── Axinyp.AppFramework.Wpf
├── samples/BasicHost
└── tests/Axinyp.AppFramework(.Wpf).Tests

WhiteBoard.slnx          白板产品主线
├── src/WhiteBoard.Client + tests/WhiteBoard.Client.Tests
└── legacy/               冻结白板源项目与行为测试

StellarDraw.slnx         基础设施 + 白板的联合开发视图
legacy/StellarDraw.Legacy.slnx
                         冻结基线专用验证视图
```

`consumer-smoke/` 和 `consumers/StellarDraw.Axinyp.Spike/` 不加入默认 solution：它们必须在先打包后恢复的条件下验证 PackageReference 边界。

## 分层说明

### 1. Axinyp.AppFramework.Abstractions

这是整个框架的“稳定类型身份边界”。

适合放在这里的内容：

- 模块契约：`IModule`、`IModuleCatalog`、`ModuleDescriptor` 等；
- 生命周期契约：`IApplicationLifetime`、`ApplicationState`、`IApplicationCloseGuard`；
- 模块协作契约：`IMessageBus`、`ICommandRegistry`、`IBackgroundTasks`、`IInteractionService`；
- 运行时诊断契约：`IFrameworkDiagnostics`、`FrameworkDiagnosticsSnapshot`；
- 异常报告契约：`IApplicationExceptionReporter`、`IApplicationExceptionHandler`；
- 启动任务契约：`IStartupTask`；
- 插件发现结果契约：`IPluginCatalog`、`PluginManifest`、`PluginLoadFailure`；
- 设置与本地化抽象：`ISettingsStore`、`ISettingsMigration`、`ILocalizationService`；
- WPF 公共契约：`IWindowManager`、`IRegionManager`、`INavigationService`、`IDialogService`、`IThemeService`、`IWpfUiContributionProvider` 等。

不放在这里的内容：

- Generic Host 运行时实现；
- JSON 设置存储实现；
- WPF Region / Navigation / Dialog / Theme 的默认实现；
- 各种“只对当前实现有意义”的内部辅助类型。

### 2. Axinyp.AppFramework

负责非 WPF 宿主能力的默认实现，包括：

- 模块收集、依赖排序与生命周期执行；
- 插件发现、依赖校验、ALC 隔离加载与运行期装载 / 卸载 / 重装；
- JSON 设置存储；
- 基于 `ResourceManager` 的本地化服务。

### 3. Axinyp.AppFramework.Wpf

负责 WPF 表示层默认实现，包括：

- 显式 ViewModel → View 映射；
- Window 管理；
- Region 注册与区域导航；
- ViewModel-first 对话框；
- 主题切换；
- XAML 动态本地化绑定；
- 插件 UI Contribution 聚合目录。

## 核心原则

- 基于原生 `HostApplicationBuilder` / `IHost` / `IConfiguration` / `ILogger<T>` / `IOptions<T>`；
- 使用显式 ViewModel → View 注册，不默认依赖命名约定扫描；
- 模块在构建前收集、排序、校验，并在启动时统一初始化、启动、停止；
- 插件是框架内部的受信装配能力，不是插件平台：支持启动期发现装配、运行期 `IPluginLifecycleService` 装载 / 卸载 / 重装、必需 / 可选失败策略与卸载回收结论；不提供不受信沙箱、独立进程 / WebView、跨进程 IPC、对外稳定 SDK 或插件市场；
- 插件代码被视为受信任代码，`AssemblyLoadContext` 只提供依赖隔离，不是安全沙箱；
- 公共类型身份统一收敛到 `Axinyp.AppFramework.Abstractions`；
- 线程、生命周期、资源释放等关键逻辑必须写清楚中文注释。

插件系统边界与演进设计见 [`docs/plugin-system-design.md`](docs/plugin-system-design.md)，闭环验收与提供 / 不提供口径见 [`docs/plugin-lifecycle-completion.md`](docs/plugin-lifecycle-completion.md)，实现态见 [`docs/plugin-lifecycle-state-machine.md`](docs/plugin-lifecycle-state-machine.md)。

关闭确认、程序化退出和全局异常策略的接入示例见 [WPF 应用关闭与异常处理](docs/application-protection.md)。

强类型消息、命令与快捷键、后台任务、通知确认、设置升级，以及 WPF 菜单和工具栏接线见 [Phase B / C：模块协作与插件命令](docs/collaboration-and-contributions.md)。运行期插件应在 Shell 首次渲染后装载；只有卸载结论为 `Released` 时才允许重装。

运行时状态采集与框架签名变更流程见 [诊断快照和公共 API 基线](docs/framework-diagnostics-and-api.md)。

## 最小使用方式

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.AddModularHosting();
builder.Services.AddJsonSettings();
builder.Services.AddWpfPresentation();
builder.Services.AddSingleton<MainWindowViewModel>();
builder.Services.AddView<MainWindowViewModel, MainWindow>();

await WpfApplicationLifecycle.RunAsync(this, new WpfApplicationLifecycleOptions
{
    HostFactory = () => builder.BuildModularHost(),
    ShellFactory = host => host.Services
        .GetRequiredService<IWindowManager>()
        .ShowAsync<MainWindowViewModel>(),
});
```

## 本地包使用说明

当前仓库已经完成本地 `dotnet pack` 与消费者恢复验证，但**不包含任何线上发布动作**。

也就是说，当前支持的是：

- 在本地生成 `.nupkg`；
- 将本地目录作为 NuGet 源进行恢复；
- 由消费者项目通过 `PackageReference` 接入；
- 验证分层、依赖与最小启动链路是否成立。

当前不做的事情：

- 不推送到 `nuget.org`；
- 不推送到 GitHub Packages；
- 不把 CI 配置为自动发布；
- 不承诺任何公网包版本管理策略。

本地验证产物目录：

```text
artifacts/packages/
```

本地消费者验证项目：

```text
consumer-smoke/
```

该项目的意义是模拟“外部消费者只拿到 nupkg，不依赖源码”的场景，用来提前发现包依赖、TFM、README 打包、公共抽象引用等问题。

## 当前短板与长期优化点

D1-0 仅验证框架干净构建、回归和包消费编译，不代表产品、跨平台运行或商业交付已通过验收。

比较明确的短板包括：

1. **Shell 层偏薄**
   - 还没有形成标准化的菜单、工具栏、状态栏、设置页与工作区组织模型；
   - 更像底座，不是现成完整壳层。

2. **诊断能力还可增强**
   - 模块装配、插件发现、导航失败、主题切换等还可以继续补结构化日志与诊断信息。

3. **线程调度抽象仍可继续收敛**
   - WPF 已有 `IUiDispatcher`，但它暴露 `Dispatcher` 和 `DispatcherPriority`，不能直接作为通用 UI 调度契约。

4. **测试还属于“主链路可用”，未到“边角压透”**
   - 还需要继续补复杂插件依赖、程序集解析与共享身份、真实 DLL/ALC 回收、UI 线程边界、Dialog 竞态、Region 快速切换等测试。

5. **真实业务回接后一定还会暴露第二轮问题**
   - 包括 API 粒度、默认实现刚性、Shell 边界和插件落点等。

这些内容已经进一步写入：

- `docs/architecture.md`
- `src/Axinyp.AppFramework.Wpf/DESIGN.md`
- `docs/plugin-system-design.md`

后续应当采用“业务回接 -> 暴露问题 -> 文档记录 -> 回归修正”的节奏，而不是继续脱离业务做空转式抽象。

## 当前阶段

当前仓库处于“双主线、渐进回接”阶段：

1. Axinyp 三层基础设施已独立维护，并由 `Axinyp.AppFramework.slnx` 验证；
2. StellarDraw/WhiteBoard 通过 `WhiteBoard.slnx` 和 `StellarDraw.slnx` 作为真实产品消费者演进；
3. legacy 白板仍是冻结的行为参考，由 `legacy/StellarDraw.Legacy.slnx` 持续验证；
4. `WhiteBoard.Client` 已接入 Axinyp Shell，当前唯一正式路径是 Product Document Mode，使用自有产品画布与工作区，并经私有 `WhiteBoard.Client.LegacyAdapters` 适配层访问受控遗留能力；白板视图不再由独立 legacy plugin bridge 承载，legacy compatibility 仅在独立测试 / Spike 通道验证；
5. AI、MCP、协作、远端保存和完整企业 Shell 尚未宣称完成，后续必须通过产品 Application contracts 和兼容性测试逐项回接。

详细阶段、边界和退出标准见 [`docs/refactor-roadmap.md`](docs/refactor-roadmap.md)。
