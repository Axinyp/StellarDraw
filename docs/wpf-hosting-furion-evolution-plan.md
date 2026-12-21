# Axinyp.AppFramework × Furion Microkernel：架构吸收与产品演化方案

> **历史参考：V1.1**。当前实施顺序与验收标准见 [框架演进计划 V1.2](framework-evolution-plan.md#当前推进)。
>
> 日期：2026-11-30  
> 定位：基于 Furion `microkernel` 分支公开设计进行架构对标，为 Axinyp.AppFramework 和星算白板制定可执行的演进路线。

> 修订记录（V1.1）：依据 Codex 对 `microkernel`（`6.0.0-preview.2`，提交 `23fe4c73`）实际源码的核对，修正并补充：Reload 在 Furion 并非事务、Process 并非安全沙箱、Runtime「平台无关」需收窄、安装目录/Manifest/签名细节、许可证义务、生命周期状态与测试覆盖口径。详见 `docs/furion-microkernel-source-audit.md`（源码证据与确认清单）。V1.0 原有分析作为基线保留。

---

## 0. 评审范围与结论边界

本方案将证据分为三类：

1. **已核对的 Furion 公开设计**：来自 `https://raw.githubusercontent.com/monksoul/Furion/microkernel/README.md`。
2. **架构推导与建议**：基于 .NET、WPF、DI、AssemblyLoadContext 的技术约束提出，不代表 Furion 已采用相同实现。
3. **待源码验证项**：需要进一步检查 Furion `backend/framework/Furion`、`Furion.Abstractions`、`Furion.Hosting`、`Furion.Tool` 和 tests 中的具体实现。

本次可访问到 microkernel 分支 README，但 GitHub/Gitee 的目录与源码页面在本次检索环境中未能稳定读取。因此，本文件是**公开设计级架构审计和我方演化方案**，不是对 Furion 内部实现质量的逐行代码审计。不得把 README 中“卸载零残留”“安全隔离”等产品声明当作已通过独立验证的结论。

Furion README 当前声明：
- Furion 6.0 预览版，目标 .NET 11。
- 核心包 `Furion` 是随宿主运行、不可卸载的运行时。
- `Furion.Abstractions` 是宿主和插件共同依赖的插件契约。
- `Furion.Hosting` 提供宿主侧扩展契约。
- 插件形态包含 InProcess、Frontend、根 Frontend、Process。
- 工具链包含 new、pack、schema、install、upgrade、enable、disable、reload、uninstall、diagnose、restart。
- 插件 Manifest 至少包含 id、name、version、entry 等字段。
- README 声明采用 MPL-2.0。正式吸收代码前必须单独核对许可证、版权和文件级义务。

## 1. 战略结论

### 1.1 我们不做“WPF 版 Furion”

Furion 的价值在于把插件作为可独立交付、安装、升级、启停、诊断的运行时能力；Axinyp 的差异化不应是照搬其 ASP.NET Core 路由和管理面，而应解决 WPF 特有的难题：

- WPF View、Window、ResourceDictionary、Binding、Command 的完整生命周期。
- 插件程序集卸载与 UI 对象引用释放之间的闭环。
- 插件容器与宿主 DI 容器的边界。
- 插件 UI 贡献模型和宿主 Shell 解耦。
- 桌面应用升级、插件兼容、崩溃恢复和离线部署。
- 运行时重载期间 UI、后台任务、设备资源和文档会话的安全交接。

### 1.2 产品目标

**Axinyp.AppFramework：通用 WPF 应用框架。**

逐步具备：
1. 通用应用 Host 与生命周期。
2. 可选 Shell 和 UI Composition。
3. 稳定的模块系统。
4. 独立 Plugin Runtime Kernel。
5. WPF Runtime Adapter。
6. 插件打包、安装、升级、诊断工具链。
7. 可选进程插件能力。

**星算白板：框架的复杂业务验证产品。**

负责白板领域模型、文档会话、画布、元素、编辑、历史、渲染、持久化、AI、协作等业务能力。框架不引用白板程序集。

### 1.3 架构总原则

- Host、Module System、Plugin Runtime 是不同概念。
- Plugin Runtime 核心不依赖 WPF；WPF 能力通过 Adapter 提供。
- 插件只依赖公开 Abstractions，不依赖 Runtime 实现包。
- 插件不能修改宿主根 `IServiceCollection`；每个插件有自己的服务 Provider/Scope。
- 插件生命周期是状态机，不是几个散落的 Load/Unload 方法。
- Reload 是事务，不是简单 Unload 后 Load。
- `AssemblyLoadContext` 不是安全沙箱。
- 插件卸载必须有可重复的回收验证，而不是只调用 `Unload()`。
- Shell、菜单、导航、窗口管理应可选，框架不能强制所有应用采用同一种 UI。
- 先验证真实能力，再承诺“零残留”“无重启热更新”等产品指标。

---

## 2. Furion microkernel 设计吸收矩阵

| Furion 公开设计 | 值得吸收的思想 | 不应照搬的部分 | Axinyp 落地 |
|---|---|---|---|
| Runtime Kernel 独立于插件 | 插件运行时作为常驻内核 | ASP.NET Core 专属路由与中间件模型 | `PluginRuntime` 独立项目 |
| Abstractions 独立包 | 插件只依赖稳定契约 | 过早承诺过多公共接口 | `Hosting.Plugin.Abstractions` |
| Hosting 扩展契约 | 宿主管理能力与插件契约分开 | Web 管理面 API | `PluginRuntime.Hosting` |
| Manifest | 插件声明式描述、可校验、可工具化 | 直接复制字段结构 | `axinyp-plugin.json` |
| 多形态插件 | 运行方式可扩展 | 首版同时实现所有形态 | InProcess 优先，Process 后置 |
| 插件工具链 | 插件开发到安装运维闭环 | 先做市场/在线分发 | `axinyp` CLI 分阶段建设 |
| diagnose | 把卸载残留变成可诊断问题 | 仅输出“成功/失败” | ALC、UI、任务、句柄诊断 |
| restart | 明确某些操作需要受管重启 | 承诺任何插件都可无重启卸载 | RestartRequired 状态和宿主协调 |
| 包签名 | 交付来源与完整性校验 | 把签名等同于沙箱安全 | 包完整性、签名验证、信任策略 |
| Process 插件 | 真正隔离不可信/不稳定插件 | 把进程模型当成简单 DLL 代理 | IPC 协议和宿主代理后续实现 |

### 2.1 最重要的吸收：三层契约

建议采用类似的依赖方向：

```text
Plugin Author
    │
    ▼
Axinyp.AppFramework.Plugin.Abstractions
    ▲
    │
Axinyp.AppFramework.PluginRuntime
    ▲
    │
WPF Application Host
```

更准确地说：
- 插件引用 `Plugin.Abstractions`。
- 宿主引用 `PluginRuntime` 和所需 Adapter。
- Runtime 实现 Abstractions。
- 业务应用另有自己的业务插件契约，例如 `IWhiteBoardPlugin`，该契约继承/组合框架生命周期能力，但框架绝不引用白板业务契约。

### 2.2 插件形态策略

| 形态 | 定义 | 目标阶段 | 备注 |
|---|---|---|---|
| InProcess | 独立 ALC + 插件 Provider | P0-P2 | 首个正式支持形态 |
| Metadata | 只声明菜单、命令、页面入口、资源等，由宿主解释 | P1-P2 | 安全、易卸载、适合轻量扩展 |
| Process | 独立进程 + IPC | P5 | 仅用于崩溃隔离/独立运行时，**不是安全沙箱**（无 OS 级隔离、无心跳/自动重启） |
| Web/Frontend | WPF WebView/浏览器承载的前端插件 | 暂不纳入核心 | 未来通过独立 Adapter 实现 |

不要把 Metadata Plugin 误认为“没有运行时代码的插件”；它仍可能携带资源和声明，但其执行能力应由宿主受控解释。

---

## 3. 我方目标架构

```text
┌──────────────────────────────────────────────────────────────┐
│                    WPF Application                           │
│  App / Generic Host / Configuration / Logging / Shutdown     │
└──────────────────────────────┬───────────────────────────────┘
                               │
              ┌────────────────┴─────────────────┐
              │                                  │
┌─────────────▼─────────────┐       ┌────────────▼─────────────┐
│       Module System      │       │      Plugin Runtime      │
│  启动期、宿主内模块       │       │  运行期、独立插件实例     │
│  Host Build 前装配        │       │  Install/Load/Reload     │
└───────────────────────────┘       └────────────┬─────────────┘
                                                 │
                          ┌──────────────────────┼─────────────────────┐
                          │                      │                     │
                ┌─────────▼────────┐  ┌──────────▼─────────┐  ┌───────▼────────┐
                │ Runtime Kernel   │  │ WPF Adapter       │  │ Process Adapter│
                │ Manifest/ALC/DI  │  │ View/Window/Theme  │  │ IPC/Process    │
                │ Lifecycle/Reload │  │ Dispatcher/Command│  │ Recovery       │
                └──────────────────┘  └────────────────────┘  └────────────────┘
                                                 │
                                    ┌────────────▼────────────┐
                                    │ Contribution Contracts  │
                                    │ Menu/Command/Page/Tool  │
                                    └─────────────────────────┘
```

### 3.1 建议项目结构

首期不要拆成十几个 NuGet 包，先按职责建立项目边界：

```text
src/
├── Axinyp.AppFramework.Abstractions/
├── Axinyp.AppFramework/
├── Axinyp.AppFramework.Wpf/
├── Axinyp.AppFramework.Modules/
├── Axinyp.AppFramework.Plugin.Abstractions/
├── Axinyp.AppFramework.PluginRuntime/
├── Axinyp.AppFramework.PluginRuntime.Wpf/
├── Axinyp.AppFramework.Diagnostics/
└── Axinyp.AppFramework.Shell/             # 可选

tools/
└── Axinyp.AppFramework.Tool/

samples/
├── MinimalWpfApp/
├── ModuleSample/
├── RuntimePluginHost/
├── RuntimePlugin.Sample/
├── WpfPlugin.Sample/
└── PluginUnloadStress/

tests/
├── Abstractions.Tests/
├── PluginRuntime.Tests/
├── PluginRuntime.IntegrationTests/
├── WpfLifecycle.Tests/
└── PluginPackaging.Tests/
```

后续根据稳定性决定是否合并/拆分项目与 NuGet 包。

### 3.2 项目职责

| 项目 | 负责 | 禁止 |
|---|---|---|
| Abstractions | Host 基础抽象、应用生命周期 | 依赖 WPF UI |
| Hosting | Generic Host 集成、应用启动关闭 | 实现插件 ALC 细节 |
| Wpf | Dispatcher、WPF 生命周期基础设施 | 承载插件业务 |
| Modules | 启动期模块注册与排序 | 运行期动态插件管理 |
| Plugin.Abstractions | 插件契约、Manifest DTO、状态模型 | 依赖 Runtime |
| PluginRuntime | 发现、解析、加载、生命周期、Reload | 引用 PresentationFramework |
| PluginRuntime.Wpf | View/Window/Resource/Command 清理 | 负责通用插件发现 |
| Diagnostics | 诊断接口、快照和报告 | 强依赖某个业务应用 |
| Shell | 可选主窗口、导航和区域 | 成为框架强制入口 |
| Tool | pack/install/enable/disable/reload/diagnose | 直接操作宿主内存对象 |

---

## 4. 核心领域模型与 API 草案

以下是设计草案，不是要求一次性全部公开。先内部实现，经过样例和真实应用验证后再稳定为公共 API。

### 4.1 插件 Manifest

建议文件名：`axinyp-plugin.json`

```json
{
  "$schema": "https://axinyp.dev/schemas/plugin.schema.json",
  "id": "com.example.hello",
  "name": "Hello Plugin",
  "version": "1.0.0",
  "publisher": "Example",
  "description": "Sample runtime plugin",
  "entryAssembly": "Example.Plugin.dll",
  "entryType": "Example.Plugin.Plugin",
  "runtime": {
    "kind": "inProcess",
    "targetFramework": "net11.0-windows",
    "minimumHostVersion": "1.0.0"
  },
  "dependencies": [],
  "capabilities": [
    "ui.menu",
    "ui.command"
  ],
  "files": []
}
```

设计要求：
- `id` 全局稳定，不随显示名称改变。
- 版本使用 SemVer。
- 明确插件 API 版本与 Host 兼容范围。
- 依赖必须支持版本约束和冲突检测。
- `capabilities` 声明插件请求的宿主能力。
- Manifest 不能自动赋予权限，必须由宿主策略决定是否授权。
- 包内文件清单可用于完整性校验。
- 不把绝对路径、机器信息和用户数据写入 Manifest。

### 4.2 插件生命周期

建议状态：

```text
Discovered
   │
   ▼
Validated ───────► Rejected
   │
   ▼
Installed
   │
   ▼
Resolved
   │
   ▼
Loaded
   │
   ▼
Starting ────────► Faulted
   │
   ▼
Running
   │
   ▼
Stopping
   │
   ▼
Unloading
   │
   ├─────────────► Unloaded
   │
   └─────────────► RestartRequired
```

补充状态：
- `Disabled`：已安装但不启动。
- `Quarantined`：策略禁止启动（含连续失败后被隔离）。
- `UnloadRequested`：已发起卸载但尚未观测到收集完成。
- `Collected`：ALC 收集确认（区别于逻辑上的 `Unloaded`）——以诊断观测为准，而非口号。
- `RestartRequired`：当前进程无法安全完成某项清理（如共享契约升级、Default ALC 已加载旧版本）。
- `Faulted`：启动或运行时发生不可恢复故障。
- `OperationTimedOut`：加载/停止/卸载单步超时，进入可诊断的可恢复或隔离路径。

状态变化必须经过 Runtime 统一协调，不能允许插件自行把状态改成 Running。

### 4.3 生命周期接口

```csharp
public interface IRuntimePlugin
{
    ValueTask StartAsync(
        IPluginContext context,
        CancellationToken cancellationToken);

    ValueTask StopAsync(
        IPluginContext context,
        CancellationToken cancellationToken);
}

public interface IPluginContext
{
    string PluginId { get; }
    Version PluginVersion { get; }
    IPluginLogger Logger { get; }
    IPluginHostServices Host { get; }
    IPluginContributionRegistry Contributions { get; }
}
```

设计注意：
- 不建议把宿主根 `IServiceProvider` 作为长期公共契约。
- `IPluginHostServices` 应按能力拆分，例如日志、配置、调度、通知、UI 贡献。
- 插件服务 Provider 由 Runtime 创建和释放。
- Stop 必须可重复调用或由 Runtime 保证幂等。
- 每个生命周期操作都要有 CancellationToken 和超时策略。
- 插件启动失败时必须回滚已经注册的贡献和后台任务。

### 4.4 生命周期管理 API

```csharp
public interface IPluginRuntime
{
    Task<IReadOnlyList<PluginDescriptor>> DiscoverAsync(
        CancellationToken cancellationToken = default);

    Task<PluginOperationResult> InstallAsync(
        string packagePath,
        CancellationToken cancellationToken = default);

    Task<PluginOperationResult> EnableAsync(
        string pluginId,
        CancellationToken cancellationToken = default);

    Task<PluginOperationResult> DisableAsync(
        string pluginId,
        CancellationToken cancellationToken = default);

    Task<PluginOperationResult> ReloadAsync(
        string pluginId,
        CancellationToken cancellationToken = default);

    Task<PluginOperationResult> UninstallAsync(
        string pluginId,
        CancellationToken cancellationToken = default);

    Task<PluginDiagnosticReport> DiagnoseAsync(
        string pluginId,
        CancellationToken cancellationToken = default);
}
```

不要把 `LoadAssembly(string path)` 作为面向应用开发者的主要 API。程序集加载属于 Runtime 内部实现。

---

## 5. 最难的技术问题及设计决策

### 5.1 ALC 与依赖隔离

每个 InProcess 插件原则上使用独立、可回收的 `AssemblyLoadContext`。

> **V1.1 源码核对**：Furion 不止共享框架 Abstractions——插件可经 `sharedContracts` 把程序集加载进 **Default ALC**（`Loading/FurionSharedContracts.cs`），`Remove` 只撤销归属、不卸载已进入 Default 的程序集。故「插件实现 ALC 可回收」≠「Default 共享契约可回收」；共享契约升级需单独的版本与重启政策。我方首版只允许宿主随附、版本受控的共享契约。

建议规则：
- 框架 Abstractions、共享契约和必要的运行时基础程序集由 Default ALC 提供。
- 插件私有依赖由插件 ALC 加载。
- 对共享程序集建立显式共享清单，避免同一契约类型在不同 ALC 中形成不同类型身份。
- 不允许插件随意携带/覆盖宿主框架的共享依赖。
- 依赖冲突在加载前检测并报告。
- P/Invoke、COM、原生 DLL、静态事件和非托管句柄需要单独记录，因为它们可能不受普通 ALC 卸载模型完全约束。

### 5.2 插件 DI

推荐每个插件一个独立服务容器：

```text
Host ServiceProvider
    ├── Host Singleton Services
    ├── Plugin Runtime
    └── Host Capability Facades

Plugin A
    ├── Plugin ServiceCollection
    ├── Plugin ServiceProvider
    └── Plugin Scope(s)

Plugin B
    ├── Plugin ServiceCollection
    ├── Plugin ServiceProvider
    └── Plugin Scope(s)
```

约束：
- 插件注册不回写 Host `IServiceCollection`。
- 插件不能取得宿主完整根容器的任意服务访问权。
- 插件只通过 Host Capability Facades 访问宿主功能。
- 插件 Provider 必须先停止新请求，再释放 Scope/Singleton。
- 需要识别宿主单例反向持有插件对象的风险。
- 插件之间默认不共享 ServiceProvider；共享能力通过契约和受控服务实现。

### 5.3 WPF UI 生命周期

`PluginRuntime.Wpf` 必须有独立的 UI 资源登记机制。

```text
WpfPluginLifetime
    ├── WindowRegistry
    ├── ViewRegistry
    ├── RegionContributionRegistry
    ├── ResourceDictionaryRegistry
    ├── CommandRegistry
    ├── EventSubscriptionRegistry
    ├── DispatcherWorkRegistry
    └── Binding/Navigation cleanup hooks
```

卸载顺序建议：

1. 将插件状态切换为 Stopping，阻止新的 UI/业务调用。
2. 停止插件后台服务、定时器和异步循环。
3. 取消插件拥有的 CancellationToken。
4. 关闭插件拥有的 Window、Dialog、Popup。
5. 从区域、导航、菜单、工具栏中移除插件 View/贡献。
6. 清除宿主 ResourceDictionary 对插件资源的引用。
7. 清理 Command、Event、Binding、DataContext、静态事件订阅。
8. 释放插件创建的 IDisposable/IAsyncDisposable 对象。
9. 释放插件 ServiceProvider 和所有 Scope。
10. 清理反射缓存、Type 缓存、委托缓存、序列化元数据缓存。
11. 解除 Runtime 对插件入口、上下文、Assembly、ALC 的强引用。
12. 调用 ALC.Unload()。
13. 通过 WeakReference 在测试/诊断场景验证回收。

重要：不能在生产主线程中无限循环 GC 强制回收。GC/WaitForPendingFinalizers 验证适合测试和诊断流程；运行时卸载以释放引用为首要目标。

### 5.4 WPF XAML/BAML 风险

WPF 的 XAML/BAML 类型解析和非默认 ALC 有额外限制。第一版不应默认承诺所有插件都能使用任意 XAML 资源并可热卸载。

推荐分级支持：

| UI 类型 | 首版策略 |
|---|---|
| 插件贡献菜单/命令元数据 | 正式支持 |
| 宿主创建 View，插件提供 ViewModel/业务服务 | 优先支持并验证 |
| 插件自带 UserControl | 实验性，专项验证 |
| 插件自带 ResourceDictionary/ControlTemplate | 实验性，专项验证 |
| 插件动态注册全局 WPF 类型/MarkupExtension | 暂不承诺 |
| 插件创建独立 Window | 在清理协议完备后支持 |

优先采用 Metadata UI Contribution：插件声明菜单、命令、页面 ID、图标资源 key 等，宿主通过已知 View Factory 创建 UI。这样降低插件程序集类型进入宿主全局资源系统的概率。

### 5.5 Reload 事务

> **V1.1 源码核对**：Furion `microkernel` 的 `ReloadAsync` 为同一安装记录的先 `Deactivate` 后 `Activate`，**未实现** Shadow Copy + 新版预启动 + 原子切换（`Registry/FurionPluginRegistry.Lifecycle.cs: ReloadAsync`）；包升级另有 `.backup`/`.pending-upgrade` 备份与待重启机制，也不等于双版本事务切换。下列事务模型是我方**新增设计**，不是复刻 Furion 现有能力。

不要采用：

```text
Unload old
Load new
```

推荐：

```text
Prepare New Package
       │
       ▼
Validate Manifest / Signature / Dependencies
       │
       ▼
Shadow Copy to Versioned Directory
       │
       ▼
Load New Context (Staged)
       │
       ▼
Start New Instance in Staging
       │
       ▼
Validate Health / Contributions
       │
       ▼
Commit Routing & UI Contributions
       │
       ▼
Drain Old Instance
       │
       ▼
Stop Old / Remove Old UI
       │
       ▼
Unload Old ALC
       │
       ▼
Verify / Diagnose
```

失败策略：
- Commit 前失败：销毁新实例，旧实例继续运行。
- Commit 后旧实例无法卸载：新版本保持运行，旧版本进入残留诊断，不回滚到两个版本同时对外提供能力。
- 插件有不可迁移的状态：通过 `IPluginStateTransfer` 可选协议导出/导入，默认不假设状态可迁移。
- 资源、文件、数据库 Schema 等副作用必须由插件升级协议单独处理。

### 5.6 安全边界

- ALC 只解决程序集加载上下文和卸载，不是权限沙箱。
- 插件签名证明来源/完整性，不代表插件安全。
- 插件权限应由宿主显式授权。
- 不可信插件必须使用 Process Plugin（注：Furion Process 仅提供进程故障边界——无 shell 启动、通道 token、健康挑战、进程树清理——**未含低权限身份/AppContainer/FS·网络隔离/CPU·内存配额，也无持续心跳与自动重启**；完整 OS 沙箱完成前不开放不可信插件执行）。
- Process Plugin 通过 IPC DTO 通信，不传递宿主内部对象、WPF 控件或 IServiceProvider。
- 进程插件需要超时、取消、心跳、崩溃重启、协议版本和资源配额策略。

---

## 6. 插件包与开发者工具链

### 6.1 包格式

建议第一版采用 ZIP 容器，扩展名 `.axplugin`：

```text
hello.axplugin
├── axinyp-plugin.json
├── payload/
│   ├── Hello.Plugin.dll
│   ├── DependencyA.dll
│   └── Resources/
├── manifest.files.json
└── signature.json                 # 可选
```

要求：
- 解压路径规范化，防 Zip Slip。
- 限制包大小、文件数量、路径长度。
- 校验文件哈希。
- 安装目录按插件 ID + 版本隔离（注：Furion 实际为 `furion-plugins/<pluginId>` + `.backup`/`.pending-upgrade`，不含不可变 `pluginId/version/instanceId` 运行目录，且 `StageAsync` 目标存在时会先删目标；`pluginId/version` 是我方**改造**，非现成能力）。
- 不覆盖当前运行版本目录。
- 插件数据目录和程序文件目录分离。
- 卸载默认保留用户数据，提供显式清理选项。

### 6.2 CLI 命令路线

```text
axinyp plugin new
axinyp plugin validate
axinyp plugin pack
axinyp plugin install
axinyp plugin list
axinyp plugin enable
axinyp plugin disable
axinyp plugin reload
axinyp plugin upgrade
axinyp plugin uninstall
axinyp plugin diagnose
```

阶段策略：
- P0：new、validate、pack。
- P1：list、install、enable、disable。
- P2：reload、upgrade、diagnose。
- P4：process、restart、签名策略与远程仓库。

### 6.3 管理面

先做框架 API 和示例管理 UI，不要把插件管理 UI 固化进 Hosting 核心。

管理信息至少包括：
- ID、名称、版本、发布者。
- 安装版本和运行版本。
- 生命周期状态。
- 依赖关系和兼容状态。
- 授权能力。
- 最近一次启动/停止/重载结果。
- 错误和诊断报告。
- 是否需要重启。
- 插件文件和数据目录位置。

---

## 7. 星算白板的联合演进

### 7.1 双层插件契约

```text
Axinyp.AppFramework.Plugin.Abstractions
    └── IRuntimePlugin / IPluginContext / Lifecycle

WhiteBoard.Plugin.Abstractions
    ├── IWhiteBoardPlugin
    ├── IWhiteBoardTool
    ├── IWhiteBoardPanel
    ├── IWhiteBoardCommand
    └── IWhiteBoardDocumentExtension
```

白板业务契约引用框架插件契约；框架不能引用白板契约。

### 7.2 白板模块边界

建议先按领域边界整理，不必一开始拆成很多程序集：

```text
WhiteBoard.Application
├── Document
├── Session
├── Editing
├── History
├── Commands
└── UseCases

WhiteBoard.Domain
├── Elements
├── Geometry
├── Canvas
└── DocumentModel

WhiteBoard.Infrastructure
├── Persistence
├── Rendering
├── ImportExport
└── Collaboration

WhiteBoard.AI
├── Providers
├── Context
├── Workflow
└── Tools

WhiteBoard.Presentation
├── Views
├── ViewModels
├── Regions
└── Themes
```

### 7.3 Document Session 与插件生命周期解耦

文档会话不能由某个 View 的生命周期拥有。

建议：
- Document Session 由 Application 层管理。
- View 只是 Session 的呈现。
- 插件卸载时先撤销它对文档的扩展/订阅，再释放 View。
- 插件重载时可以恢复声明式工具和面板贡献，但不能假设所有插件运行态都能恢复。
- AI 通过 Application Commands/Use Cases 修改文档，不直接操作 WPF 控件。
- 所有 AI 变更进入 History/Undo/Redo 体系。

---

## 8. 演进路线图

按可验证里程碑推进，不按功能清单堆砌。

### Phase 0：架构基线与风险验证（2-3 周）

**目标：避免先写一套未来无法卸载的插件系统。**

任务：
1. 梳理现有 Hosting 项目引用图和启动生命周期。
2. 明确 Module System 与 Runtime Plugin 的边界。
3. 定义 Abstractions API 草案与 Manifest schema。
4. 建立独立 ALC + 插件 Provider 的最小 Demo。
5. 建立 WPF 插件 View/Window/ResourceDictionary 卸载实验。
6. 测试插件引用默认上下文共享契约的策略。
7. 对 WPF XAML/BAML 非默认 ALC 场景做 PoC。
8. 对 Furion 源码待验证项形成审计记录。

**退出条件：**
- 至少一个纯 .NET 插件可加载、停止、卸载并通过 WeakReference 回收测试。
- WPF UI 插件的可支持范围有测试证据。
- 明确哪些 UI 模式必须采用 Metadata Contribution。
- 公开 API 暂不冻结。

### Phase 1：Runtime Kernel MVP（4-6 周）

交付：
- Plugin.Abstractions。
- Manifest 解析和验证。
- 插件目录发现。
- 依赖解析基础版。
- 独立 ALC。
- 插件 Provider。
- 生命周期状态机。
- Load/Start/Stop/Unload。
- 结构化错误码和诊断快照。
- Runtime 单元测试和集成测试。

**退出条件：**
- 同一插件可重复启动/停止。
- 多插件依赖关系可检测。
- 依赖冲突有明确诊断。
- 卸载测试稳定通过，不依赖偶然 GC 时机。
- 宿主根 DI 不被插件污染。

### Phase 2：WPF Adapter（4-6 周）

交付：
- WPF Dispatcher Adapter。
- Window/View Registry。
- Menu/Command/Page Contribution。
- ResourceDictionary Registry。
- Event/Subscription Registry。
- 插件 UI 关闭与卸载流程。
- 插件 UI 样例宿主。
- UI 卸载压力测试。

**退出条件：**
- 插件窗口、菜单、命令可完整移除。
- 重复加载/卸载后无持续增长的插件实例、窗口和资源引用。
- WPF UI 线程无死锁。
- 明确支持/不支持的 XAML 模式。

### Phase 3：Reload、包管理和兼容性（4-6 周）

交付：
- Shadow Copy。
- `.axplugin` 包格式。
- Pack/Validate/Install。
- 插件版本和 Host API 兼容性。
- 事务式 Reload。
- Upgrade/Rollback 策略。
- Diagnose 命令。
- 插件数据目录和配置迁移策略。

**退出条件：**
- 新版本启动失败时旧版本仍可工作。
- 文件占用不阻断版本并存。
- 包损坏、依赖缺失、版本不兼容可诊断。
- 卸载失败会报告残留，不伪报成功。

### Phase 4：星算白板迁移与验证（持续 4-8 周）

交付：
- 将现有 WhiteBoard PluginManager 的通用部分迁入 Runtime。
- 白板业务插件契约独立。
- 工具栏、面板、命令使用贡献模型。
- Document Session 独立于 View。
- AI 通过 Application 命令修改文档。
- 建立真实白板插件的 Reload/Unload 测试。

**退出条件：**
- 白板 Client 不再自行实现通用 ALC/插件生命周期。
- 框架没有 WhiteBoard 命名空间或业务引用。
- 至少两个白板业务插件可独立开发和部署。
- 一个插件重载不会破坏其他插件和文档会话。

### Phase 5：Process Plugin 与生态（后续）

交付：
- Plugin Worker 进程宿主。
- IPC 协议和版本协商。
- 崩溃检测与恢复。
- 权限能力模型。
- 签名/信任策略。
- Plugin SDK、模板、文档和样例。
- 可选插件管理 UI。

只有在确实存在第三方、不可信或高风险扩展需求时才启动此阶段。

---

## 9. 测试与质量门禁

### 9.1 必须建设的测试矩阵

| 类别 | 场景 |
|---|---|
| 生命周期 | Load、Start、Stop、Unload、重复调用 |
| 异常 | 构造失败、Start 失败、Stop 超时、异常退出 |
| 依赖 | 缺失、版本不兼容、循环依赖、冲突 |
| DI | 插件间隔离、Scope 释放、宿主引用泄漏 |
| ALC | 私有依赖、共享契约、重复加载、卸载回收 |
| WPF | Window、UserControl、Binding、Command、ResourceDictionary |
| 并发 | 同一插件并发 Reload/Disable、跨插件操作 |
| 包管理 | 损坏包、路径穿越、文件哈希错误、重复安装 |
| Reload | 新版启动失败、提交失败、旧版清理失败 |
| 兼容性 | Host API 版本、插件目标框架、依赖版本 |
| 长稳 | 多轮加载卸载、内存/句柄/线程趋势 |

### 9.2 核心质量指标

第一阶段不要以“卸载成功率 100%”这种无法解释的口号作为目标。建议采集：
- 插件 Load/Start/Stop/Unload 耗时。
- 插件生命周期失败率。
- Reload 成功率。
- ALC 回收验证通过率（测试环境）。
- 插件残留引用诊断数量。
- 插件后台任务残留数。
- 插件窗口/资源贡献残留数。
- 进程插件崩溃与恢复次数。

### 9.3 自动化门禁

每个 PR 至少执行：
- 编译全部目标框架。
- 单元测试。
- Plugin Runtime 集成测试。
- 插件包验证测试。
- WPF Windows Runner 测试。
- API 兼容性检查。
- 示例宿主启动 Smoke Test。

---

## 10. Furion 源码级审计清单

在完成以下检查前，不对 Furion 的内部实现给出“优于/劣于”的结论。

| 审计项 | 重点问题 | 对我方的决策影响 |
|---|---|---|
| Runtime 项目结构 | Kernel 是否真正独立，是否存在循环依赖 | 项目边界 |
| ALC 实现 | 是否 collectible、共享程序集如何解析、Native DLL 如何处理 | 加载策略 |
| 插件实例创建 | 入口类型如何定位、构造函数依赖如何注入 | 插件激活 |
| DI 生命周期 | 插件 Provider 是否独立、Scope 如何回收 | 容器模型 |
| Lifecycle | Start/Stop 是否串行、失败是否回滚、超时如何处理 | 状态机 |
| Reload | 是否 Shadow Copy、是否新旧版本并存、Commit 点在哪里 | 事务方案 |
| Unload | 是否清理所有引用、是否 WeakReference 验证 | 卸载可信度 |
| Endpoint 动态注册 | ASP.NET EndpointDataSource 如何更新 | WPF 不直接采用 |
| Process 插件 | IPC 协议、超时、心跳、崩溃恢复 | 进程扩展 |
| Manifest | Schema、版本约束、权限、依赖和路径校验 | 包规范 |
| Installer | 原子安装、升级回滚、数据目录策略 | CLI |
| Security | 签名验证、信任策略、权限边界 | 安全模型 |
| Tests | 是否有真实卸载、并发、故障注入测试 | 验收标准 |
| License | MPL-2.0 对复制/修改文件的义务 | 是否可吸收代码 |

源码审计报告应记录：文件路径、类型/方法、代码行为、测试覆盖、风险、我方吸收决策。没有代码证据的项目标记为“未确认”。

> **V1.1 核对结果**：本清单已对照 Furion microkernel @ 23fe4c73 逐项核对，结论落表于 §14 与仓库 `docs/furion-microkernel-source-audit.md`。其中 Lifecycle / Reload / Unload / Process / Security 五项与我方 V1.0 假设存在偏差，已按 §14 修正；ALC / DI / Manifest / Installer / License 已确认可用。

---

## 11. 近期 30 天执行清单

### 第 1 周：基线

- [ ] 固化现有 Hosting 项目依赖图。
- [ ] 盘点 Module、Plugin、Shell、DI、Host 生命周期。
- [ ] 创建 ADR-001：Module 与 Runtime Plugin 分离。
- [ ] 创建 ADR-002：插件容器边界。
- [ ] 创建 ADR-003：插件 UI Contribution 模型。
- [ ] 建立 Furion 源码审计表。

### 第 2 周：PoC

- [ ] 建立独立 ALC 插件 Demo。
- [ ] 建立独立 Plugin ServiceProvider。
- [ ] 建立 WeakReference 回收测试。
- [ ] 建立 WPF Window/View/ResourceDictionary 插件实验。
- [ ] 验证 XAML/BAML 类型解析和卸载风险。

### 第 3 周：契约与内核

- [ ] 定义 Manifest 初版。
- [ ] 定义 PluginDescriptor/PluginState/PluginOperationResult。
- [ ] 实现状态机。
- [ ] 实现发现、验证、加载、启动、停止。
- [ ] 加入超时、取消和错误码。

### 第 4 周：白板验证

- [ ] 盘点 WhiteBoard.PluginManager 可迁移代码。
- [ ] 定义 `WhiteBoard.Plugin.Abstractions`。
- [ ] 将菜单/工具/面板贡献建模。
- [ ] 选一个低风险白板插件做端到端验证。
- [ ] 输出 Phase 1 迭代计划和风险清单。

---

## 12. ADR 建议

至少先建立以下架构决策记录：

- ADR-001：启动期 Module 与运行期 Plugin Runtime 分离。
- ADR-002：插件使用独立 ALC。
- ADR-003：插件使用独立 ServiceProvider，禁止修改 Host 根容器。
- ADR-004：框架级插件契约与业务插件契约分层。
- ADR-005：Metadata UI Contribution 作为首选 UI 扩展模型。
- ADR-006：WPF 插件卸载必须经过 UI 生命周期清理。
- ADR-007：Reload 采用 Shadow Copy + Stage + Commit + Retire（**自研方案，非 Furion 实现**；Furion 为 Deactivate→Activate）。
- ADR-008：ALC 不作为安全沙箱；进程隔离只提供崩溃/运行时隔离，**不等价于 OS 级安全边界**，不可信插件的安全承诺需另立。
- ADR-009：插件包与用户数据目录分离。
- ADR-010：公开 API 延迟冻结，先用样例和星算白板验证。

---

## 13. 最终决策

### 应当吸收
1. Runtime Kernel 与 Abstractions 分离。
2. 插件独立 Manifest 和依赖声明。
3. 插件多形态的扩展思路。
4. 插件包、安装、升级、诊断工具链。
5. 管理面与运行时核心解耦。
6. 插件安装目录、数据目录和版本目录分离。
7. 通过诊断而非口号证明卸载结果。

### 应当改造
1. 将 ASP.NET Core 的端点/路由动态装配思想改成 WPF Contribution Registry。
2. 将 Web 请求转发改成桌面 IPC 和插件代理。
3. 将 Web 插件生命周期扩展成 WPF UI 生命周期闭环。
4. 将 Furion 的管理面改成可选桌面插件管理 UI 或 CLI。
5. 将插件权限与 WPF 宿主能力接口绑定。

### 暂时不做
1. 插件市场。
2. 在线远程仓库和自动更新。
3. 任意第三方 XAML/BAML 热卸载承诺。
4. 不可信插件进程沙箱的完整产品化。
5. 复杂插件间动态依赖注入。
6. 大规模公共 API 一次性发布。

### 产品定位总结

**Axinyp.AppFramework 不应成为一个带插件功能的 WPF 框架，而应逐步演进为具备应用宿主、模块治理、插件运行时、WPF UI 生命周期管理和插件交付工具链的通用桌面应用基础设施。**

**星算白板不应成为框架的业务依赖，而应成为验证框架复杂度、可靠性和扩展性的旗舰样例。**

**Furion 是插件产品化和运行时内核设计的参考对象；我们的核心竞争力应建立在 WPF 生命周期、可卸载 UI、桌面插件体验和业务应用验证之上。**

---

## 14. V1.1 源码核对确认（对照 Furion microkernel @ 23fe4c73）

本节把本文档中此前「基于架构判断的推断」与「Furion 源码已证实/已修正的事实」分开，作为后续 4 周 PoC 的确认口径。完整证据见仓库 `docs/furion-microkernel-source-audit.md`。

### 已由源码确认、可直接照搬的假设

| 文档假设 | 源码结论 | 证据位置 |
| --- | --- | --- |
| 管理面与运行时核心解耦 | 成立，管理面走独立插件与 HTTP/端点层 | PluginRuntime 管理插件 |
| 插件独立 Manifest + 依赖声明 | 成立，含 Manifest/Schema 校验 | `Manifest/`、`Schema/` |
| 插件独立 Provider / DI Scope | 成立，每插件独立容器与作用域 | `PluginRuntime` Provider 构建 |
| 可回收 ALC（InProcess） | 成立，`AssemblyDependencyResolver` + collectible ALC | `Loading/` |
| 依赖解析器按插件目录解析依赖 | 成立 | `AssemblyDependencyResolver` |
| 安装目录/数据目录/版本信息分离 | 部分成立：安装目录为 `furion-plugins/<pluginId>`，用 `.backup` / `.pending-upgrade` 表达升级，不是不可变版本目录 | `PluginRuntime` 安装逻辑 |
| 诊断优先于口号 | 成立，有插件诊断/审计类能力可借鉴 | 诊断插件/工具 |

### 已修正的关键假设（V1.0 原表述不再成立）

| 原表述 | 实际行为 | 对本方案的影响 |
| --- | --- | --- |
| Reload = 影子复制 + 事务切换 | Furion Reload 实为 `Deactivate → Activate`，无影子复制、无事务回滚 | §5.5 事务式 Reload 属自研新设计，不能声称「照搬 Furion」 |
| 不可信插件用 Process Plugin 即可隔离 | Furion Process 形态无 OS 级沙箱、无心跳、无自动重启 | §5.6「不可信即进程隔离」需降级为「进程隔离 ≠ 安全沙箱」 |
| 共享契约都在插件 ALC 内 | 共享契约可进 **Default ALC**，`Remove` 不卸载 | §5.1 必须限定共享契约版本受控、宿主随附 |
| 安装目录按「插件 ID + 版本」不可变隔离 | 按 pluginId 单目录 + 备份/待升级标记 | §6.1 版本目录需自研，不照搬 |

### 据此调整的落地优先级（取代原「全量对齐」）

1. **Approved 基线**：Manifest/Schema + 独立 Provider/Scope + collectible ALC + `AssemblyDependencyResolver` —— 直接吸收。
2. **自研改造**：WPF UI 生命周期闭环、Contribution Registry、事务式 Reload、版本化安装目录 —— Furion 无对应实现，按我方设计。
3. **PoC 先行、不做承诺**：进程隔离的安全边界、零残留卸载 —— 先做实证（诊断/内存与句柄观测），确认后再写入正式承诺。
4. **暂缓**：插件市场、在线更新、不可信沙箱产品化、插件间动态 DI。

> 结论：Furion 可吸收的是「产品化骨架 + 依赖隔离 + 诊断手段」；「事务式热更、零残留、安全沙箱」三项是我方待验证命题，不应在 V1.1 文档里当作既有事实承诺。
