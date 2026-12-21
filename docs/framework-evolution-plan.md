# Axinyp.AppFramework 框架演进计划 V1.2：中立契约与商业交付

> **最新推进版本：V1.2（当前执行版）** · 生效日期：2026-12-18 · 审查基线：`5eed47f`
>
> V1.2 是计划修订号，不是 NuGet 版本、产品版本或发布承诺。本文确定框架的实施顺序与验收标准；[架构说明](architecture.md#ui-shell-依赖边界)定义依赖边界，[实施看板](../PROGRESS.md)记录实际进度。[V1.1](wpf-hosting-furion-evolution-plan.md) 保留为历史架构对标资料，不再决定当前优先级。

## 当前推进

**D1-2 进行中（2026-12-21）。** [D1-1 双平台验收](#d1-1-双平台验收)已通过。继[自等待保护](#d1-2-协作回调自等待)之后，[运行期卸载](#d1-2-运行期卸载的等待与清理)已分离等待取消和清理责任。下一步验证无插件宿主的停止预算及迟到释放。

| 顺序 | 任务 | 进入条件与交付结果 |
| --- | --- | --- |
| 已通过 | D1-0 构建恢复 | [验收记录](#d1-0-验收记录)：干净构建、361 项框架测试、三个包及独立消费编译通过。 |
| 已通过 | D1-1 契约与平台边界 | Windows 5 组、Linux 2 组实际消费同一批包，通用宿主不加载桌面程序集。WindowsDesktop 传递依赖保留至 D1-4。 |
| 当前优先 | D1-2 停止、卸载和任务可靠性 | 运行期插件卸载支持独立取消等待；继续验证宿主退出和任务诊断。 |
| 可并行 | D1-3 诊断与性能 | 测量停机耗时和协作调用开销，按脱敏诊断定位阻塞者。 |
| 产品验证 | D2 最小业务链路 | D1-0 通过后，先用现有契约验证一次“保存”：菜单与快捷键进入同一命令，处理取消、失败和退出，不改变文档一致性规则。 |
| 稳定版前 | D1-4 包边界与兼容 | 依据 D1-1 的消费证据决定迁移范围，以旧插件、旧消费者和回退演练验收。 |

**本轮不做**：新建第二套图形 UI、立即拆包、批量重命名公共契约、扩展不受信插件平台。A/B/C 是依赖层次，不是既有的 Phase B/C 实施阶段。计划生效不代表实现完成。

## 1. 决策与边界

**保留中间层。先让一个不使用 WPF 的消费者跑起来，再决定是否增加包和第二套 UI。** 目标是同一个业务模块能在不同宿主中复用，不是把 WPF 控件和调度模型改个名字。

| 层 | 负责什么 | 不允许什么 |
| --- | --- | --- |
| A：通用契约与宿主 | 模块、生命周期、插件管理、消息、命令执行、任务、设置、日志、资源读取。没有窗口也能启动、工作和停止。 | 创建 UI、反向引用 Shell、要求 WindowsDesktop 运行时。 |
| B：表示契约 | 表达业务需要的导航、确认、通知、主题选择和命令入口。可由 WPF、无界面测试替身或其他 UI 实现。 | 暴露窗口、控件、Dispatcher、XAML、平台资源地址或要求特定 UI 线程模型。 |
| C：Shell 适配 | 创建窗口、选择 Owner、管理控件和视图作用域、键盘事件、切换 UI 线程、解析主题资源、交互展示。 | 把 WPF 对象传回公共快照；要求其他 Shell 引用 WPF 实现。 |

目标依赖（箭头表示编译时引用，不是启动顺序）：

```text
业务模块 / 可复用 ViewModel ──→ A 契约、按需使用 B 契约
B 契约 ────────────────────→ A 契约（仅必要时）
Core 宿主 ─────────────────→ A 契约
WPF Shell / 第二种 Shell ──→ A、B 契约和宿主；两个 Shell 互不引用
```

逻辑层不等于 NuGet 包。当前 `IInteractionService`、`CommandPlacement` 等已经在通用契约资产中，Core 可实现其非视觉部分；不为实现这张图强拆现有 API。若将来单独发布 B 契约包，不得引入 Core 与 B 之间的循环引用。平台服务（文件选择、剪贴板等）先由使用方定义最小接口，具体实现留在适配器，不新增万能平台服务。

**三个承诺独立验收**：不依赖 WPF、能在非 Windows 系统运行、能在第二套图形 UI 复用。无界面测试能证明第一项的一部分，不能证明后两项。进程内 .NET 契约也不等于 IPC 或语言中立协议。

## 2. 当前依赖审查

### 2.1 编译边界和实际包选择

| 对象 | 当前事实 | 结论 |
| --- | --- | --- |
| [Core](../src/Axinyp.AppFramework/Axinyp.AppFramework.csproj) | `net11.0`，项目引用 Abstractions，依赖 Generic Host 和 MVVM Toolkit；未发现直接调用 WPF 控件或 Win32 原生 API。 | 源码层未发现 WPF 硬依赖；不能仅凭目标框架承诺跨系统运行。 |
| [Abstractions](../src/Axinyp.AppFramework.Abstractions/Axinyp.AppFramework.Abstractions.csproj) 通用资产 | `net11.0` 编译时排除整个 `Wpf/**`，包括只使用通用类型的契约。 | 命令、消息、确认等可用；导航、对话框感知、主题等不能直接供通用模块引用。 |
| 同一包的 Windows 资产 | `net11.0-windows` 启用 `UseWPF`，包含中立候选和真正的 WPF 专属接口。 | 不使用 WPF 的 Windows 程序也可能因选择此资产获得桌面运行时依赖。改目录名无法解决。 |
| [WPF 实现包](../src/Axinyp.AppFramework.Wpf/Axinyp.AppFramework.Wpf.csproj) | `net11.0-windows`、`UseWPF=true`。 | 必要的强依赖，保留。产品 Shell 与可复用框架不是同一层。 |
| [架构测试](../tests/Axinyp.AppFramework.Tests/ArchitectureBoundaryTests.cs) 与 [CI](../.github/workflows/ci.yml) | 架构测试检查程序集直接引用，包消费测试核对 NuGet 资产、运行时和实际启动。 | 尚不能证明所有文件系统或业务对象都满足跨平台边界。 |

#### D1-1 包消费验证

2026-12-18，Windows，SDK 11.0.100。以下五组独立程序全部编译并启动成功。每组仅直接引用表中一个 NuGet 包，只有最后一组设置 `UseWPF`。导航列检查契约类型是否可见，不代表执行了导航。

| 直接引用 | 目标框架 | Abstractions 资产 | 导航契约 | 运行时除 Microsoft.NETCore.App 外还需要 |
| --- | --- | --- | --- | --- |
| Abstractions | `net11.0` | 通用 | 无 | 无 |
| Core | `net11.0` | 通用 | 无 | 无 |
| Abstractions | `net11.0-windows` | Windows | 有 | Microsoft.WindowsDesktop.App |
| Core | `net11.0-windows` | Windows | 有 | Microsoft.WindowsDesktop.App |
| WPF | `net11.0-windows` | Windows | 有 | Microsoft.WindowsDesktop.App |

**Core 自身仍使用通用资产。** Windows 目标的控制台因传递依赖选中 Abstractions 的 Windows 资产而需要桌面运行时。当前测试锁定的是现状，不是永久要求；D1-4 调整依赖后须同步改为断言非 WPF 程序不需要 WindowsDesktop。

[验证脚本](../tools/verify/package-boundaries.ps1)使用唯一预发布版本、本地源映射和独立缓存，检查直接引用、`project.assets.json` 的编译与运行资产、包哈希、`runtimeconfig.json`、程序集引用和实际启动。[共享模块](../tools/verify/package-boundaries/SharedModule/ReportModule.cs)只针对通用契约编译一次。两个 Core 宿主和 WPF 对照均加载同一哈希的 DLL。通用目标检查没有加载桌面程序集；WPF 对照启动独立 STA 调度器，使用透明、自动关闭的测试窗口验证真实导航和对话框。

```powershell
# Windows：从仓库根目录运行。仅本机验证时可省略 -OutputBundle；导出须指定新目录。
pwsh -File tools/verify/package-boundaries.ps1 -OutputBundle ./artifacts/verify/boundary-feed
# 将整份 boundary-feed 复制至 Linux 的相同位置后，使用同一份包和模块，不重新编译框架。
pwsh -File tools/verify/package-boundaries.ps1 -InputBundle ./artifacts/verify/boundary-feed -PortableOnly
```

[CI](../.github/workflows/ci.yml) 通过制品在 Windows 和 Linux 作业间传递包及模块。已在 Windows 上用导出制品重跑两组通用目标，并在临时副本中验证错误的直接包引用会被拦截。[本地 Linux 验收](#d1-1-双平台验收)已通过，未触发远端工作流。目标框架与资产选择的背景见 [Microsoft 目标框架文档](https://learn.microsoft.com/dotnet/standard/frameworks)。

### 2.2 源码层：哪些能复用，哪些不能直接移动

| 当前契约 | 处理决定 |
| --- | --- |
| `IMessageBus`、`ICommandRegistry`、`IBackgroundTasks`、`IInteractionService` | 保留通用入口。请求确认表达意图，宿主决定使用窗口、终端还是默认拒绝。按钮与快捷键事件由适配器产生。 |
| `INavigationService`、`INavigationAware`、`IConfirmNavigation`、`NavigationContext`、`NavigationResult`、`NavigationFailureKind` | 第一批中立化候选。已去掉 `NavigationResult` 对 `WpfHostingEventIds` 的反向引用，并保留事件号与失败语义。`Type` 仅用于受信的进程内 ViewModel，`object` 参数不能传入控件。 |
| `IDialogAware`、`IDialogResult`、`DialogResult`、`DialogParameters` | 可复用对话框生命周期和结果；`IDialogService` 接收 `Window`，保留 WPF 版本。先验证现有确认接口是否足够，再决定是否新增通用对话框入口。 |
| `IViewLocator`、`ThemeDescriptor`、`IThemeService` | `Type` 和 `Uri` 是通用类型，但返回 WPF View 类型或传 `pack://` 仍绑定平台。视图映射留给 Shell；业务选择主题 ID，适配器映射具体资源。 |
| `IWpfUiContributionProvider`、`IWpfUiContributionCatalog` | 当前静态路径携带 `Type`，部分诊断引用 WPF 事件目录。不要只去掉名称中的 Wpf；动态插件继续使用命令 ID、展示信息、资源 key，不长期保存插件类型、实例或委托。 |
| `IWindowManager`、`IRegion`、`IRegionManager`、`IUiDispatcher`、`IWpfCommandSurface`、`IWpfInteractionPresenter` | 公开签名包含 `Window`、`ContentControl`、`FrameworkElement`、`Dispatcher`、`ItemsControl` 等，属于 C 层。不要用 `object` 包装后下沉。 |

例：同一模块登记 `reports.export`，确认导出后请求选择格式并打开预览。WPF 宿主负责显示对话框和切换页面，无界面宿主提供选择策略并记录预览结果。若模块必须知道当前窗口、菜单类型或 `DispatcherPriority`，说明适配器的职责泄漏到了业务层。

### 2.3 非 WPF 的 Windows 假设

- **插件目录身份与边界**：[PluginPaths](../src/Axinyp.AppFramework/Internal/Plugins/PluginPaths.cs) 统一启动扫描、运行期加载和未确认卸载记录的目录判定。配置时固定绝对根目录，只接受直接子目录。路径拼写仅大小写不同时，要求两者都可访问且每个差异段在父目录中只有一个匹配条目，不按操作系统推断；插件 ID 和资源 key 仍不区分大小写。
- **部署约束**：从配置根目录本身起，插件目录、清单、入口 DLL、声明资源及中间目录不得经过符号链接或目录联接。无法读取清单前不信任其可选标记，启动时按必需项失败；运行时目录拒绝为 `path`。入口装载和资源打开、获取 URI 前复核路径。已有链接部署需改为真实目录。配置根的上级由部署方信任；检查与使用之间仍可能发生替换，不提供恶意插件沙箱或文件系统原子隔离。
- **文件存储**：[JsonSettingsStore](../src/Axinyp.AppFramework/Settings/JsonSettingsStore.cs) 直接读取文件，只有明确不存在才按空配置初始化。暂时不可读时返回默认值但不缓存为空，写入前重读；Windows 独占锁重试不作为其他系统的行为要求。
- **WPF 程序集缓存**：已有[运行期装载时机约束](collaboration-and-contributions.md#phase-c动态贡献生命周期)。首次渲染前装载可能导致 `Unconfirmed`；这属于 WPF 宿主策略，不应把“等待首帧”变成通用插件运行时的前提。

## 3. 实施顺序与验收

### D1-0　恢复可复现构建（P0，先决条件）

`5eed47f` 缺少 `src/Axinyp.AppFramework/PublicAPI.Shipped.txt` 和 `PublicAPI.Unshipped.txt`。本次对工作区及隔离导出的框架源码分别执行 Release 构建，均出现 60 个 `RS0016` / `RS0037` 错误。此前工作区的 361 项测试结果不能替代这次提交的干净构建。

- 从可信基线恢复并评审 Core 公开签名，正确区分已发布和待发布成员；不得禁用分析器、降低告警级别或直接把全部新接口标为已发布。参考[基线规则](framework-diagnostics-and-api.md)。
- **完成条件**：仅通过受版本控制的文件恢复、Release 构建、运行框架测试、打出三个包并独立消费；记录提交号与日志。后续各批次均保留这条门禁。

#### D1-0 执行清单

1. 从受版本控制的源码复现问题，核对 [Core 项目](../src/Axinyp.AppFramework/Axinyp.AppFramework.csproj)、Git 历史和已有发布证据。找不到原始清单时，逐项审查重建依据，不把当前实现当成历史发布事实。
2. 变更范围限定为 Core 基线、必要的构建检查和验证记录。确认两份文件均纳入版本控制，保留可空性跟踪；不调整公共签名，不修改现有 WPF 与 Abstractions 基线来消除报错。
3. 在新的干净检出中，按下面顺序执行。每条命令失败即停止；测试不能复用先前检出的 DLL。打包目录应为空，消费验证使用独立 NuGet 缓存，并确认解析的三个 Axinyp 包来自本轮本地源。

```powershell
dotnet restore Axinyp.AppFramework.slnx
dotnet build Axinyp.AppFramework.slnx -c Release --no-restore
dotnet test Axinyp.AppFramework.slnx -c Release --no-build
dotnet pack src/Axinyp.AppFramework.Abstractions -c Release --no-build -o artifacts/packages
dotnet pack src/Axinyp.AppFramework -c Release --no-build -o artifacts/packages
dotnet pack src/Axinyp.AppFramework.Wpf -c Release --no-build -o artifacts/packages
$cache = Join-Path $env:TEMP ("axinyp-consumer-" + [guid]::NewGuid())
dotnet restore consumer-smoke --configfile consumer-smoke/NuGet.Config --packages $cache
# 按 CI 的 Restore package-only consumer from fresh packages 步骤比对三个包的 SHA-256。
dotnet build consumer-smoke -c Release --no-restore
```

4. 记录提交号、SDK、构建告警和错误数、Core/WPF 各自通过及跳过数量、包版本、消费来源与日志位置。以零警告、零错误、全部应跑测试通过、独立消费编译成功为准。若测试数与历史 361 项不同，解释增减；仅有文件、看板无漂移或旧测试记录均不能放行。
5. 通过后更新[进度清单](progress/plan.json)及本文“当前推进”，将 D1-1 调入当前里程碑；重新生成看板并严格校验。未通过则停留在 D1-0 并记录剩余阻塞。

#### D1-0 验收记录

2026-12-18，Windows，SDK 11.0.100。基准提交 `5eed47f`，验证对象为 Git 暂存树 `bee6364c3386acade3173d8275631ff74daf6ef6`（仅增加 Core 两份清单、修改 [CI](../.github/workflows/ci.yml)，不是新提交）。用 `git archive` 导出到空目录，不带工作区产品改动或旧构建产物。

- **基线依据**：Git 历史中没有可直接恢复的 Core 清单。用接入分析器前的 `677465d` 重建并与 `5eed47f` 对照，36 条公开声明一致。核对可空性后写入 [Shipped](../src/Axinyp.AppFramework/PublicAPI.Shipped.txt)，[Unshipped](../src/Axinyp.AppFramework/PublicAPI.Unshipped.txt) 仅保留 `#nullable enable`。这是分析器初始兼容基线，不证明曾对外发布。未改公共签名、其他包清单或分析规则。
- **构建与测试**：框架 Release 构建 0 警告、0 错误。分项目运行 Core 213/213、WPF 148/148，合计 361 项，0 失败、0 跳过。
- **打包与消费**：三个包及符号包均为 `1.0.0`。使用独立空缓存还原 `consumer-smoke`，三个包的来源均为本轮 `artifacts/packages`，SHA-256 逐包一致。独立 Release 编译 0 警告、0 错误；未启动 WPF 界面或发布包。
- **门禁复核**：本地执行新增 CI 步骤，旧提交因缺少两份清单被拦截，修复后 8 份全部通过。未代替远端 CI、产品及联合 solution 验证。
- **本机临时日志**：`%TEMP%\axinyp-d10-c3206ebc\` 下的 `tree.txt`、`restore.log`、`build.log`、两份 `.trx`、`pack.log`、`consumer-*.log`、`package-hashes.txt`、`negative-check.log` 和 `positive-check.log`。临时文件不入库；复验按上方清单重新生成结果。

### D1-1　落实跨平台边界（P0，依赖 D1-0）

1. **Windows 已通过**：固化包级测试，覆盖只引用 Abstractions、只引用 Core、显式引用 WPF 三种依赖图。用独立包源和唯一版本，检查 `project.assets.json`、运行配置与实际启动，避免命中旧包。
2. **Windows 和 Linux 均已通过**：分别跑通用目标。Linux 只构建通用项目和目标，不强求整个 WPF solution 在 Linux 构建。用真实宿主跑启停、命令、消息、设置迁移、可信插件装卸；WPF 继续在 Windows 验证。
3. **文件系统回归已通过**：Windows 验证目录别名与文件锁，Linux 验证大小写敏感目录和真实写权限限制。
4. **Windows 已通过**：最小无界面宿主与 WPF 共用一份 `net11.0` 模块二进制，使用同一组断言验证导航、取消、对话框结果和失败恢复。

**完成条件**：通用宿主不加载 UI；两个平台测试留档；大小写敏感卷上不同目录不混淆；Windows 非 WPF 的额外桌面依赖有回归用例。此阶段先记录 Windows 资产的现状，不能把它误报成已经解除，最终消除见 D1-4。

#### D1-1 中立表示契约验证

2026-12-18，Windows，SDK 11.0.100。框架 Release 构建 0 警告、0 错误；Core **224/224**（含文件系统子集 **48/48**）、WPF **148/148**，共 **372/372**，无跳过。五组包消费全部通过，其中三个宿主分别使用同一份模块二进制跑通下列六个场景。Linux 专项探针次日完成[实跑](#d1-1-双平台验收)。

**结论：业务模块可以复用，不需要复制 WPF 服务接口。** [报表模块](../tools/verify/package-boundaries/SharedModule/ReportModule.cs)只通过现有命令、确认和通知服务，以及消费方自己的 [IReportPresentation](../tools/verify/package-boundaries/SharedModule/IReportPresentation.cs) 请求选择格式与打开预览。它只传递格式枚举、可空结果和取消令牌，不持有窗口、视图类型或区域名。这是验证项目里的接口，不是框架新 API。

[同一套场景](../tools/verify/package-boundaries/Consumer/HostProbe.cs)分别跑在两个 [Core 无界面宿主](../tools/verify/package-boundaries/Consumer/HeadlessPresentation.cs)和 [WPF 适配器](../tools/verify/package-boundaries/Consumer/WpfPresentation.cs)上。WPF 用真实的 `IDialogService`、`IRegionManager` 和 `INavigationService`；无界面实现记录选择和预览状态，不模拟窗口。

| 场景 | 必须观察到的行为 |
| --- | --- |
| 没有确认策略 | 默认拒绝，不打开对话框 |
| 用户关闭对话框 | 无格式结果，不触发导航 |
| 选择期间调用方取消 | 对话框关闭后传播取消，不提交导航；不承诺令牌能强行关闭模态窗口 |
| 当前页面拒绝离开 | 保留编辑页，不发通知；WPF 取消诊断保持 `navigation.cancelled` / 1101 |
| 预览进入失败 | 技术失败与取消分开，保留编辑页，命令可重试；WPF 验证日志中预期出现一次 1102 |
| 重试成功 | 预览收到选择的 SVG 而非默认 PDF，只通知一次，对话框打开与关闭计数相等；停止后命令撤销 |

**源码可移植性与包可用性分开验收。** [仅编译项目](../tools/verify/package-boundaries/PortableContracts/PortableContracts.csproj)直接编译 8 个原始契约文件（导航 6 个、对话框 2 个），不引用 WPF，不打包、不加载。修复前 `NavigationResult` 因读取 WPF 事件目录报 CS0103；现在由结果声明内部编号，WPF 日志目录复用，两个入口均锁定 1101。该项目和包消费矩阵由同一脚本执行。通用 NuGet 资产仍不对外提供这些类型，迁移及二进制兼容评审留在 D1-4。`IDialogService` 的 Owner、主题资源地址和视图映射仍留在适配器。

#### D1-1 文件系统验证

2026-12-18 第一批，Windows，SDK 11.0.100。修复前回归用例复现了目录链接进入清单解析、入口 DLL 经过链接加载、资源目录被替换后仍可取得 URI，以及设置路径恢复后旧偏好被覆盖。修复后框架 Release 构建 0 警告、0 错误；Core **223/223**（比 D1-0 新增 10 项）、WPF **148/148**，无跳过，五组包消费重新打包运行通过。

- [发现](../tests/Axinyp.AppFramework.Tests/PluginDiscoveryTests.cs)和[运行期装卸](../tests/Axinyp.AppFramework.Tests/PluginLifecycleServiceTests.cs)：同前缀、嵌套目录、尾分隔符、合并根目录、大小写别名或独立目录、未确认卸载后的重装限制。
- [插件资源](../tests/Axinyp.AppFramework.Tests/PluginResourceTests.cs)：根目录、插件目录、入口路径与资源目录链接，发现后替换、拒绝访问和恢复。优先使用符号链接，Windows 无相应权限时使用目录联接。
- [设置恢复](../tests/Axinyp.AppFramework.Tests/JsonSettingsStoreTests.cs)：以同名目录制造读写和替换冲突，验证失败后原始数据、内存回滚、临时文件清理及同一实例重试。该方法不等同于实际移除目录写权限。

第一批文件系统子集在 Windows 运行 **47/47**，计入上面的 Core 总数。[Linux 作业](../.github/workflows/ci.yml)仅运行通用目标；`EnableWindowsTargeting` 供还原多目标契约项目时使用。不把 Windows 的大小写别名分支算作大小写敏感卷验证。

后续补充：[默认路径](../src/Axinyp.AppFramework.Abstractions/Settings/SettingsStoreOptions.cs)不再要求目录预先存在；系统不能提供绝对目录时，要求显式指定 `DirectoryPath`，避免落到当前工作目录。[Linux 专项探针](../tools/verify/package-boundaries/Consumer/LinuxSettingsProbe.cs)在独立消费进程内使用临时 `XDG_DATA_HOME`，验证首次读写、大小写敏感卷、撤销目录写权限后的内存与磁盘数据、临时文件及恢复权限后的重试。使用普通用户运行上方包消费脚本；仅执行下方单元测试不能替代该探针。

```powershell
dotnet test tests/Axinyp.AppFramework.Tests -c Release -f net11.0 -p:EnableWindowsTargeting=true --filter 'Suite=PortableFileSystem&Platform!=Windows'
```

#### D1-1 双平台验收

2026-12-19，本地 Windows 与 Ubuntu 26.04 x64（WSL2，UID 1000），SDK 11.0.100。Linux 源码副本在发行版文件系统，测试目录在大小写敏感的 `/tmp`，不使用 Windows 挂载目录模拟权限。

- 先用 12 月 18 日生成的原包与模块复跑 Linux 两个通用消费程序和适用的 Core 测试 **221/221**，包括设置迁移、模块启停、可信插件装卸及文件系统子集 **48/48**。只排除 3 个标注 Windows 的独占替换用例。
- 实际设置一个不存在的 `XDG_DATA_HOME`，确认首次寻址不创建目录；写入后撤销目录写权限，第二次保存失败，内存与原文件不变、无临时文件；恢复权限后保存并用新容器读回成功。大小写不同的插件目录在同一卷上可独立使用。
- D1-2 首批改动后重新打包，Windows **5/5**、Linux **2/2**；后者只依赖 `Microsoft.NETCore.App`。包版本 `1.0.0-boundary.ga8be37efd6b840eeb0a7982dc6a96e04`，两个平台的 SharedModule.dll SHA-256 均为 `CF75BCF7B90B689E8583E374A2C83DBFDEA2A9856C01AAAEB2E6C40727E200ED`。
- [CI](../.github/workflows/ci.yml) 的 Linux 作业按 `Suite=PortableFileSystem` 和 `Suite!=PortableFileSystem` 分组，均排除 `Platform=Windows`，分别校验非空并保留 TRX。以上为本地执行结果，不是远端 CI 运行记录。

### D1-2　停止、卸载和任务可靠性（P0，可与 D1-1 并行）

- [CollaborationScope](../src/Axinyp.AppFramework/Internal/Collaboration/CollaborationScope.cs) 取消后等待 `_idle.Task`。为取消回调、排空和停止分别记录耗时，给调用方明确等待预算。检测命令等待自身卸载或宿主退出，拒绝重入或移交宿主协调，不能形成自等待。
- 超时后撤销入口，保留仍被使用的依赖和唯一清理责任；不得继续释放在用容器、误报 `Released` 或允许同 ID / 目录重装。明确区分“调用方放弃等待”和“后台清理已结束”。在途任务最终结束后只能清理一次。
- 为后台任务补充所有者、状态、耗时、取消原因和可选进度；以实测决定是否需要并发上限和有界队列。通用任务服务不替代产品文档操作顺序和一致性协议。

**完成条件**：故障注入覆盖忽略取消、阻塞取消回调、回调自卸载、并发停止、延迟完成和释放异常。调用方有界返回，迟到清理可观察，不提前释放资源；WPF 退出探针原时间限制不放宽。

#### D1-2 协作回调自等待

2026-12-19，首批故障注入。修复前，命令停止自身宿主、后台任务停止自身宿主、嵌套命令卸载调用方插件三个测试均超时。修复后：

- [协作作用域](../src/Axinyp.AppFramework/Internal/Collaboration/CollaborationScope.cs)按宿主跟踪异步调用链，包括发送和接收两端。释放时让已捕获的节点失效。不同宿主可相互停止，回调返回后旧上下文也不再阻止退出。
- [模块化宿主](../src/Axinyp.AppFramework/Internal/Collaboration/CollaborationHost.cs)在发起停止或释放前拒绝自等待；[运行期插件](../src/Axinyp.AppFramework/Internal/Plugins/PluginLifecycleService.cs)在等待写锁前返回 `Failed / self-wait`。即使外层卸载已持锁，取消回调也不会再等待同一把锁。具体使用限制见[回调内的退出请求](collaboration-and-contributions.md#回调内的退出请求)。
- [插件测试](../tests/Axinyp.AppFramework.Tests/PluginLifecycleServiceTests.cs)还复现了异步排空后回收结果为 `Unconfirmed`。将弱引用检查从释放调用栈切到异步续体，不增加 GC 轮数，不放宽回收标准。Linux 连续 8 轮验证取消回调、嵌套命令和外部保留引用；外部保留引用仍为 `Unconfirmed`。
- Release 构建 0 警告、0 错误。Windows Core **228/228**、WPF **148/148**，合计 **376/376**；Linux Core **225/225**（48 + 177），均无跳过。未放宽 WPF 探针时限。

#### D1-2 运行期卸载的等待与清理

2026-12-21，第二批。修复前，[三组故障测试](../tests/Axinyp.AppFramework.Tests/PluginLifecycleServiceTests.cs)在卸载进入排空后取消令牌，均等到测试超时。现在由[卸载事务](../src/Axinyp.AppFramework/Internal/Plugins/PluginLifecycleService.cs)独占写入许可，调用方可用自己的令牌结束等待。详见[使用约束](collaboration-and-contributions.md#运行期插件卸载的等待预算)。

| 故障 | 验收行为 |
| --- | --- |
| 命令忽略取消 | 入口撤销，状态停留在 `StopRequested`；第二个等待者取得原事务结果，排队时取消的重装和直接装载均不执行。 |
| 取消回调阻塞 | 即使唯一等待者已取消，宿主停止与释放也不抢先清理；解除阻塞后模块停止、容器释放和最终事件各一次。 |
| 迟到的容器释放异常 | 结论为 `Failed / services-dispose`，同 ID 重装与原目录直接装载均返回 `restart-required`。 |

事件 [1049](../src/Axinyp.AppFramework/Internal/Plugins/PluginRuntimeEventIds.cs)只记录插件 ID、最终结论、失败阶段和总耗时，不保留异常或插件对象。Windows Release 构建 0 警告、0 错误，Core **231/231**、WPF **148/148**，合计 **379/379**；5 个关键用例另跑 6 轮均通过。Ubuntu 26.04（WSL2，非 root）Core **228/228**，两端均无跳过。

**尚未完成**：无插件宿主的停止与释放协调、取消回调和排空分段耗时、后台任务诊断。调用方必须显式提供等待预算；没有强制终止不合作的插件。

### D1-3　生产诊断和性能（P0，先测量再优化）

- 复用事件号和 `IFrameworkDiagnostics`，增加模块启动、插件装卸、命令执行、慢订阅、任务排空和停止阶段的关联 ID、阶段耗时、失败分类与阻塞者。指标和快照不保存原始参数、文档内容、插件对象和异常实例。
- 固定参考机器、构建、数据规模与采样方式，记录启动 P50/P95、命令与分发 P95/P99、工作集、线程与句柄趋势、GC 暂停、WPF Dispatcher 响应。重点测量插件卸载多轮阻塞 GC 对大文档的影响，不以取消回收验证换性能。
- 初始场景：100 模块、10 万次消息/命令操作、100 次插件装卸、1000 次导航或窗口开关；夜间 24 小时、候选版 72 小时运行。固定场景连续三轮形成基线后评审每项预算，超预算须解释、修复或审批，不能凭测试数宣告达标。

**完成条件**：仅靠脱敏诊断即可定位一例慢启动、一次停机阻塞和一次回收未确认；保留性能趋势报告，泄漏、崩溃、未观察异常或退出残留均须定责。

### D1-4　公共契约、包与升级兼容（P0，稳定版前）

1. **先迁最小契约**：以 D1-1 的真实用例挑选 B 层接口。优先让同一份声明编入通用目标；命名空间迁移、程序集迁移、运行时依赖调整分开评审。不要把全部 `Wpf/**` 移入 Core，也不要让同一宿主出现两套同名契约身份。
2. **解除 Windows 非 WPF 消费者被动依赖**：目标是纯通用 Abstractions；WPF 专属接口放入现有 WPF 程序集，或在确有只依赖 WPF 契约的插件时提供独立 WPF 契约包。原多目标包内只移动文件不能解决 Windows 资产依赖。先做依赖图、共享程序集白名单、旧程序集解析以及类型身份验证，再决定包数。
3. **保护消费者**：同程序集、同命名空间优先；跨程序集迁移需验证旧二进制，不能只依赖改名或类型转发，尤其不能为兼容而把 WPF 反向引入通用包。无法同时满足时保留旧版本维护线，采用明确的破坏性版本与迁移指南。
4. **发布纪律**：建立不可覆盖的版本、发布说明、弃用周期、包来源和完整性校验、依赖审计、升级与回退演练。用真实上一版包做 API/二进制比较；固定旧宿主、旧插件和旧设置样本，不重编译旧样本。没有历史正式版时，先以明确标注的内部预览包建立首个基线。

**完成条件**：`net11.0` 与 `net11.0-windows` 的非 WPF 消费项目都可使用计划内 B 层能力，运行配置不要求 WindowsDesktop；显式 WPF 项目仍可正常导航、确认、显示命令和重装插件；承诺兼容范围内的旧样本通过。旧版不能读取新设置时必须有可验证的恢复路径，不得强制降级覆盖。

### D2　StellarDraw 作为首个真实消费者（D1-0 后逐步并行）

- 从打开、保存、导出中选一条完整链路，统一菜单、快捷键、命令条件、取消、进度及用户确认。验证同一操作只执行一次，保存期间编辑不会被误标为已保存，取消后不丢数据，退出可定位阻塞点。
- 保留产品的文档协调器、文件格式、自动保存与崩溃恢复职责。至少一次使用打包版本而非源码引用完成安装、升级、启动、操作、关闭与回退验证。记录大文档、真实触控笔与多 DPI 的产品结果，不计作 Core 的跨平台证明。

### 按需求启动的 P1 / P2

- 第二个图形 Shell 有实际用户后，再验证多窗口、导航前进/历史清理、主题映射和可访问性；出现真实订阅问题再增加过滤、频道和 UI 调度策略。先写小型示例，重复接入稳定后再做模板。
- 第一阶段仅允许受信任的进程内插件。对外开放前另立来源验证、禁用与安全模式、进程隔离、权限和协议协商方案。ALC 不是安全边界。任意 XAML 热卸载、跨语言插件和统一控件库均不作为当前承诺。

## 4. 交付判断

| 节点 | 必备证据 | 此时不代表 |
| --- | --- | --- |
| 内部开发恢复 | D1-0 干净构建和包消费通过 | 已可对客户发布 |
| 受控产品试用 | D1-1 通用验证、D1-2 故障验证、D1-3 初始基线、D2 一条业务链路 | 所有系统和 Shell 都已支持 |
| 正式产品候选 | D1-3 长稳与性能预算、D1-4 兼容和回退、D2 真实产品验收，列明支持系统、已知限制和责任人 | 对第三方提供稳定插件 SDK |

每批交付记录：提交号、SDK/OS、消费包版本、测试命令与结果、未通过项、回退方式。**先恢复可构建基线，再验证中间层，最后决定物理拆包。** 不以新增接口数量、进度百分比或模拟宿主单独作为商业发布依据。
