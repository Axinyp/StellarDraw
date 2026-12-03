# Furion 微内核源码审查报告（对照 `Axinyp-Wpf-Hosting × Furion 架构吸收与演化方案`）

> 审查对象：`monksoul/Furion` 分支 `microkernel`，提交 `23fe4c734b56ca7b56b80b46bc2af092d79d8548`
> 仓库版本：`6.0.0-preview.2`（见 `backend/Directory.Build.props`），框架项目目标 `net11.0`
> 执行者：Codex（reviewer 角色，只读）
> 整理落盘：Qoder，2026-12-03
> 结论：**NEEDS_IMPROVEMENT。可批准进入「架构基线 + 纯 .NET 插件回收 + WPF 支持边界 PoC」；不得据此确认「Furion 已提供事务式 Reload、任意插件零残留卸载或不可信代码安全沙箱」。**

方案总体方向合理，尤其是将通用 Runtime、WPF Adapter、白板业务契约分开，以及对 XAML/BAML 热卸载保持谨慎。需要修订的重点不是推翻路线，而是补齐 Furion 实际实现与我方目标设计之间的差异。

---

## 一、审查基线与边界

- 已完整阅读指定方案。
- 审查分支：`microkernel`；审查提交：`23fe4c734b56ca7b56b80b46bc2af092d79d8548`。
- 仓库配置版本：`6.0.0-preview.2`（`backend/Directory.Build.props`）；三个框架项目均目标 `net11.0`，`global.json` 固定 SDK `11.0.100`。
- 仓库根目录无 `.context/`、`.codegraph/`，无对应偏好与历史决策可核对。
- **未执行构建、测试或运行宿主**。「有测试覆盖」指已检查测试代码及其断言，不代表本次验证通过。
- 未获得 Axinyp、星算白板自身源码，因此我方现有依赖图、迁移工作量及当前卸载能力仍属**未确认**。

---

## 二、事实核对总表（覆盖方案 §0、§2、§10）

| 对应文档项 | 文档描述或待确认问题 | 源码事实与判断 | 关键证据 |
|---|---|---|---|
| §0：版本与平台 | 6.0 预览版，目标 .NET 11 | **一致**，更精确为 `6.0.0-preview.2`、`net11.0` | `backend/Directory.Build.props`；`framework/Furion/Furion.csproj`；`global.json` |
| §0、§2：常驻内核与独立性 | Runtime Kernel 独立于插件；查循环依赖 | **一致但需限定**。引用链 `Furion → Furion.Hosting → Furion.Abstractions`，无循环；不等于平台无关 Runtime | `framework/Furion/Furion.csproj`；`framework/Furion.Hosting/Furion.Hosting.csproj`；`framework/Furion.Abstractions/Furion.Abstractions.csproj` |
| §0、§2：插件契约 | Abstractions 为宿主/插件共同稳定契约 | **一致**。但该项目直接引用 `Microsoft.AspNetCore.App`，并非纯 BCL/桌面无关契约 | `framework/Furion.Abstractions/Furion.Abstractions.csproj`；`Modules/FurionModuleAppContext.cs` |
| §0、§2：Hosting | 宿主侧扩展契约 | **一致**。管理/观测/重启/签名等宿主接口，不能理解为我方 Generic Host/WPF 生命周期适配器 | `framework/Furion.Hosting/Plugins/Registry/IFurionPluginRegistry.cs`；`.../Packaging/IFurionPackageSignature.cs` |
| §0、§2：插件形态 | InProcess、Frontend、根 Frontend、Process | **一致，分类需澄清**。实际 `Shape` 只有 InProcess/Process/Frontend；「根 Frontend」= Frontend + `mountAt: root` | `Plugins/Manifest/FurionPluginShape.cs`；`FurionPluginMountSlot.cs` |
| §0、§2：CLI | new…restart 全套 | **一致**，确有实现而非仅 README 名称 | `backend/tools/Furion.Tool/CliCommands.cs`：`CliCommands.All` 等 |
| §0、§2、§10：Manifest 基础字段 | 至少含 id/name/version/entry | **部分不准确**。无条件必需为 id/name/version；InProcess 必需 entry，Frontend/Process 不能声明 entry | `Plugins/Manifest/furion-plugin.schema.json`：`required`；`shared/Furion.Shared/Plugins/Manifest/FurionPluginManifestParser.Validation.cs`：`Validate` |
| §10：ALC | collectible、共享程序集、私有依赖 | **已实现**。每个插件 collectible ALC；共享框架/契约回 Default，私有依赖用 `AssemblyDependencyResolver`，默认回退有版本检查 | `Plugins/Loading/FurionPluginLoadContext.cs`：`Load`、`ResolveByDefault`、`EnsureCompatibleVersion` |
| §10：Native DLL | 解析与释放 | **解析已实现；全面释放未确认**。resolver→插件目录→RID native 目录；不等于原生句柄/回调均被托管 | `FurionPluginLoadContext.cs`：`TryLoadUnmanagedDll`、`GetUnmanagedProbePaths`；`tools/Furion.Pack/FurionRuntimeRiskInspector.cs` |
| §10：入口创建与 DI | 定位入口、构造注入 | **应澄清**。入口 = 入口程序集内首个非抽象 `IFurionPlugin`，经 `Activator.CreateInstance` 创建，非构造注入；插件服务另经模块注册 | `Plugins/Loading/FurionPluginAssemblyLoader.cs`；`Plugins/Runtime/FurionPluginRuntimeHost.cs`：`AssembleModuleBuildersAsync` |
| §10：独立 Provider/Scope | 插件容器独立、不污染根容器 | **已实现**（有受限桥接）。插件注册进独立 collection/Provider；请求与插件 Scope 有释放路径；不能保证插件任意的 Scope 都自动释放 | `Plugins/Scope/FurionDynamicServiceRegistry.Activation.cs`：`BuildPlugin`；`...Resolution.cs`：`GetPluginProvider`、`CreatePluginScope` |
| §10：生命周期 | 串行、失败回滚、超时、幂等 | **主体已实现，不能扩大为强事务/强制终止**。全局变更门 + 每插件生命周期门；重复激活短路；普通失败撤销登记；超时可能隔离并等待重启 | `Plugins/Registry/Gate/FurionPluginGateCoordinator.cs`：`RunExclusiveAsync`；`Plugins/Runtime/FurionPluginRuntimeHost.cs`：`ActivateCoreAsync`/`DeactivateAsync` |
| §10、§5.5、ADR-007：Reload | Shadow Copy、新旧并存、Commit | **所建议的事务式模型未实现**。实际先 Deactivate 再 Activate；无 Shadow Copy / 新版预启动原子发布 | `Plugins/Registry/FurionPluginRegistry.Lifecycle.cs`：`ReloadAsync`、`RecoverReloadAsync`；`tests/Furion.Tests/FurionPluginRegistryTests.cs` |
| §10、§13：安装升级目录 | 原子安装、回滚、版本目录分离 | **部分一致；版本目录高估**。有 `.stage-*`/`.backup`/`.pending-upgrade`，安装目录仍是 `furion-plugins/<pluginId>`，非不可变 `pluginId/version` | `Plugins/Storage/FurionFileSystemPluginStorage.cs`：`GetInstallPath`/`StageAsync`/`Backup`；`Plugins/Registry/FurionPluginRegistry.Installation.cs` |
| §10：Unload/Uninstall | 清引用、WeakReference 验证 | **有实质实现，非绝对零残留**。撤销多类登记、释放、请求 Unload，再由弱引用探测与后台回收协调；逻辑卸载返回 ≠ 物理回收完成 | `Runtime/FurionPluginRuntimeHost.cs`：`DeactivateCoreAsync`；`Registry/FurionPluginRegistry.cs`：`UninstallCoreAsync`；`Registry/Reclamation/FurionPluginReclaimer.cs` |
| §2：diagnose/restart | 可诊断残留、受管重启 | **一致且更完整**。来源探针、待重启报告、Full Dump 与 GC 根链分析 | `Plugins/Residue/FurionPluginResidueDiagnoser.cs`；`tools/Furion.Diagnose/FurionResidueDumper.cs` |
| §10：动态 Endpoint | EndpointDataSource 如何更新 | **已实现**。按插件跟踪端点、失效快照、通知 change token；不能当成 WPF UI 贡献机制 | `Web/Endpoints/FurionPluginEndpointDataSource.cs` |
| §10：版本/依赖/路径 | Schema、版本、依赖、路径校验 | **已实现但兼容语义有限**。有 SemVer、依赖上下界、环检测、路径校验；Host 兼容主要查目标主版本不高于宿主，非完整 API 兼容 | `Plugins/Dependency/FurionPluginDependency.cs`；`FurionPluginDependencyResolver.cs`；`FurionPluginHostVersion.cs` |
| §2、§10：包签名与信任 | 来源、完整性、信任策略 | **一致，已实现**。签名覆盖规范化 Manifest、包摘要、入口摘要；默认 Strict，有 Warn/可信渠道/显式例外 | `tools/Furion.Pack/FurionPacker.Signing.cs`；`Plugins/Registry/Trust/FurionPackageTrustEvaluator.cs` |
| §2、§10：Process/IPC | 独立进程、协议、超时、心跳、崩溃恢复 | **部分实现，安全表述高估**。有 loopback HTTP 代理、通道 token、启动健康挑战、事件桥接、限时关停、异常退出处理；**无持续心跳、自动重启、OS 权限沙箱** | `Plugins/Runtime/ExternalProcess/FurionExternalProcessHost.cs`；`FurionPluginRegistry.Lifecycle.cs`：`OnExternalProcessUnexpectedExitAsync` |
| §0、§10：许可证 | 是否 MPL-2.0 | **一致**。不能仅按「改过的原文件」理解覆盖；复制到新文件的受保护代码亦需考虑 | 根 `LICENSE`：§1.10、§3.1–§3.4；`backend/Directory.Build.props`：`PackageLicenseExpression` |

### 对 §2 吸收矩阵的总体判断
十项吸收方向均有参考价值，需调整两行措辞：
1. **Process 插件**：「真正隔离不可信插件」→「提供进程故障边界；承载不可信代码仍需额外 OS 沙箱与权限策略」。
2. **Runtime Kernel 独立**：「独立于插件」成立；「可原样作为 WPF 平台无关内核」不成立。
其余如包签名、diagnose、restart 并非仅口号，确有实现可研究。

---

## 三、必须修订的关键问题

### P1-1：明确「我方事务式 Reload」不是「Furion 已有能力」
位置 §1.3、§5.5、ADR-007。建议补充：
> Furion 当前 Reload 为同一安装记录的先停后启；包升级另有备份恢复与待重启升级机制。我方拟实现的 Shadow Copy + Stage + Commit + Retire 是**新增设计**，不是复刻。
- `ReloadAsync` 先 `DeactivateEntryAsync`，再 `ActivateRecordAsync`；重新激活失败可形成 `Failed`。
- 旧 ALC 未回收时可让替代实例服务并登记待重启，但这不是两个健康版本间的原子路由切换。
- 我方决策：首版允许「有中断的重新激活」，不要过早命名为事务热更新；双实例切换独立里程碑验收。

### P1-2：Process ≠ 不可信代码沙箱
位置 §2 Process 行、§5.6、ADR-008。Furion 有价值治理：无 shell 启动、`ArgumentList` 传参、环境变量筛选、通道 token + 健康 HMAC 挑战、关停超时与进程树清理、父进程退出治理。但**未找到低权限身份、AppContainer、FS/网络隔离、CPU/内存配额等完整沙箱**；`ProbeHealthyAsync` 首次成功即返回非持续心跳；异常退出标记 `Failed`，无自动重启/退避。建议文案：不稳定或需进程级故障隔离者用 Process；**不可信插件还须满足独立 OS 安全隔离，完整沙箱完成前不开放不可信执行**。

### P1-3：补充 Default ALC 共享契约常驻边界
位置 §5.1、§5.3、§13。Furion 不止共享框架 Abstractions，插件可经 `sharedContracts` 声明共享契约（`FurionSharedContracts.Preload/Resolve/LoadFromPath`，后者用 `Default.LoadFromStream`）；`Remove` 仅撤销归属，不解已进入 Default 的程序集；身份变化进入需重启处理。应补充：插件实现 ALC 可回收 ≠ Default 共享契约可回收；共享契约升级需单独版本与重启政策。我方决策：首版只允许宿主随附、版本受控的共享契约。

### P1-4：不要把「生命周期超时」写成「插件已被终止」
watchdog 将回调解到后台，超时后取消、观察遗留任务并返回失败，无法保证不合作代码停止。建议区分状态：`OperationTimedOut`（不再等待）/`Quarantined`（禁新调用，可能仍在执行）/`UnloadRequested`/`Collected`（弱引用验证回收完成）/`RestartRequired`。

### P2-1：修正目录布局与「原子安装」范围
位置 §6.1、§13。实际安装目录 `furion-plugins/<pluginId>`，升级用 `.backup`/`.pending-upgrade` 协调，非 `plugins/<pluginId>/<version>/<instanceId>`；`StageAsync` 在目标存在时先删目标，不能等同无中断原子发布。保留我方「不可变版本/实例目录」设计，但注明是相对 Furion 的**改造**。

### P2-2：补齐 Manifest、安全模型与路线图细节
1. `entry` 非所有形态必需。
2. Furion `permission` 主要表达端点调用授权意图，≠ 我方插件申请文件/设备/UI 能力的授权模型。
3. `targetFurionVersion` 非完整 SemVer API 兼容范围。
4. 签名协议将 `extensions`、`$schema` 排除在签名字段外；**安全关键声明不能放进未签名扩展字段再假设受签名保护**。
5. 阶段编号不一致：§2.2 将 Process 放 P4，§6.2 将 process/restart/签名放 P4，§8 将 Process 与签名/信任放 Phase 5。建议：可信离线插件的包校验/信任基线随安装能力交付；Process/完整不可信环境另设后续阶段。

---

## 四、生命周期、DI 与卸载的进一步确认

1. **DI 边界值得借鉴但与「能力门面」不同**：Furion 独立 Provider 真实（模块注册进插件专属 collection、`BuildPlugin` 启用 `ValidateScopes`、`FurionPluginServiceScope` 受限视图 + 宿主回退）。但 Furion 仍公开 `IFurionPluginContext.Services`；我方「只暴露能力门面」更窄，是合理自定义。Scope 责任需写清：框架创建的请求 Scope 有托管路径；插件自建的长期 Scope 必须由插件/资源登记拥有。
2. **模块系统不只「Host Build 前」**：Furion 有宿主模块与插件模块，插件激活时仍发现/排序/执行自己的 `ConfigureBuilder`/`ConfigureApp`。我方「Module=启动期、Plugin=运行期」可保留，但应注明是**我方简化边界**，非 Furion 原样分类。
3. **卸载是分阶段完成，不是布尔值**：`UninstallCoreAsync` 依次停用→移除逻辑记录/共享契约归属→处理持久化→调度后台回收/清理；停用涉及端点、管道、事件、发现、健康、资源、模块、入口、缓存锚点。应吸收分阶段与可观测性，而非「返回成功即零残留」。Furion 生产回收路径也会做有节流/预算的强制 GC 探测——WPF 不能直接搬到 Dispatcher 线程。

---

## 五、测试覆盖：真实覆盖了什么，不能证明什么

| 测试来源 | 实际断言/覆盖 | 不能据此推导 |
|---|---|---|
| `FurionHotInstallEndToEndTests` | 运行中真实安装，验证控制器/端点/静态资源/视图/后台服务/Hub；卸载后入口 404 | 未用 WeakReference 断言 ALC 回收；404 ≠ 内存卸载 |
| `FurionControllerPluginAlcResidueTests` | 捕获 ALC 弱引用，卸载后断言不再存活，另一插件继续工作 | 仅该夹具/场景，非所有第三方组件可卸载 |
| `FurionPinnedPluginUnloadTests` | 制造外部引用，清理后断言 ALC 回收与记录移除 | 不覆盖 WPF 全局资源/BAML/Dispatcher/UI 自动化 |
| `FurionFaultInjectionTests` | Stop 抛异常仍可卸载；事件异常被记录；CPU 死循环超时后子进程可结束 | 不能在原进程强制终止死循环线程 |
| `FurionPluginDependencyContractTests` | 真实提供方/消费方包、缺依赖拒绝、跨插件调用、反向卸载 | 未断言两个实现 ALC 回收，更未断言 Default 共享契约卸载 |
| `FurionRegistryRaceTests` | 并发安装、安装/卸载竞争、存活 Scope 不因 Provider 重建失效 | 部分用 `RegistryTestContext` 未激活插件，不替代真实回调/UI 并发 |
| `FurionPluginGateCoordinatorTests`/`FurionPluginDeactivationTests` | 第二操作等待、重入拒绝、停用门超时、门表回收 | 未确认真实插件 Reload/Disable/Uninstall 全组合混跑 |
| `FurionPluginScaleLifecycleTests` | 抽样真实运行时清请求/端点并验证弱引用回收 | 万级注册 ≠ 万级真实程序集/WPF 控件压力 |
| `FurionExternalProcessPluginTests` | 激活/停用/异常退出标记 Failed/事件桥接/多进程清理 | 不能证明持续心跳、自动重启、OS 权限隔离 |

**测试语义问题**：`FurionPluginDeactivationTests.Deactivate_IncompleteCacheEviction_KeepsLoadContextAndRegistersRestart` 名称/注释声称「不卸载上下文」，实际主要断言 `WeakReference.IsAlive == true`；而 `ShouldUnloadAfterIncompleteEviction` 当前恒返回 `true`。**弱引用仍存活不能证明没调用过 `Unload()`**——我方必须分别验证「已请求卸载」与「已回收」。

测试结论：Furion 有真实端到端/回收/并发/故障测试，但不能概括为「所有卸载/并发/故障已完整覆盖」，更不能作为 WPF 测试依据。

---

## 六、我方演进确认清单

### A. 应吸收（设计与机制层面，非可直接移植的生产组件）
- Runtime/插件契约/宿主管理契约分层；`Plugin.Abstractions` 不依赖 Runtime/WPF/白板。
- 插件独立 Provider + 受控宿主访问；不回写宿主根 collection，明确 Singleton/Scope/借用服务所有权。
- collectible ALC + 共享清单 + 私有依赖解析；首版固定宿主共享契约，拒绝随意扩大共享面。
- 变更门控 + 生命周期门控；明确串行范围、重入拒绝、取消语义、排队超时；不在 UI 线程阻塞等待。
- 资源归属与可撤销登记；事件/任务/Scope/贡献返回可释放租约，失败可逆序撤销。
- 逻辑卸载/回收/文件删除分离；API 返回结构化结果，不用单一 Success。
- 包验证与安全解压（大小、总量、条目数、路径穿越、符号链接、重复规范化路径）。
- 签名字段分类与信任策略；完整性/来源信任/运行授权分别建模。
- 残留诊断 + `RestartRequired`；深度 Dump 作为显式诊断（考虑敏感数据与停顿成本）。

### B. 应改造/自研（Furion 不能替代）
1. **平台无关 Runtime**：Furion 契约与激活路径用 ASP.NET Core 类型，不能直接作为通用桌面内核。自研 `PluginRuntime`（平台无关 Manifest/ALC/DI/Lifecycle）+ `WpfAdapter` + 后续 `ProcessAdapter`。
2. **WPF UI 生命周期与可卸载 UI**：审查范围内**未找到任何 WPF UI 生命周期实现或验收测试**。须自研/验证：Dispatcher 创建切换销毁、Window/Dialog/Popup 所有权、View/DataContext/Binding/Command/事件订阅清理、导航/区域/历史引用释放、ResourceDictionary/模板撤销、Dispatcher 排队工作与后台任务交接、XAML/BAML/Pack URI 支持范围、UI 对象与实现 ALC 联合弱引用测试。优先级：菜单/命令/页面元数据 → 宿主建 View+插件 VM/服务 → 插件自带 UserControl/资源字典（实验）→ 任意第三方 XAML/BAML 热卸载不作承诺。
3. **真正的 Stage/Commit/Retire**：不可变版本/实例目录、新实例隔离贡献区、健康与依赖检查、UI 贡献提交点、旧命令排空/失效、Commit 前失败恢复、Commit 后旧实例残留隔离与诊断、文档会话/设备/文件/数据库等不可双持资源的互斥交接。并非所有白板插件都适合双实例并存。
4. **桌面状态与恢复**：文档会话、撤销历史、未保存内容由 Application/宿主会话层拥有，插件只持租约或受控接口（现有白板代码是否符合仍需另行审查）。

### C. 暂不做
插件市场/在线仓库/自动更新；任意第三方 XAML/BAML 热卸载承诺；完整不可信代码执行平台（完成前不接收不可信代码）；首版同时支持所有插件形态；复杂跨插件动态服务共享（首版优先显式依赖与窄契约）；全量公共 API 一次冻结；为「零残留」在 UI 线程同步 GC/Dump/长清理。

---

## 七、建议的可执行门禁（近 30 天收敛为 4 个结果）

| 阶段 | 必须产出 | 退出条件 |
|---|---|---|
| 第 1 周：边界 | 依赖图、资源所有权表、ADR-001/002/003 | 明确常驻/随插件回收的对象；框架不引用白板业务 |
| 第 2 周：纯 .NET PoC | 独立 ALC、独立 Provider、受控宿主接口 | 重复加载/卸载；入口/Singleton/Scope/ALC 有回收证据；失败不污染下一轮 |
| 第 3 周：WPF PoC | Metadata Contribution、宿主 View+插件 VM；实验性插件 View/资源字典 | 撤销贡献、关闭 UI 后对象与 ALC 可回收；不支持模式明确列出 |
| 第 4 周：故障与白板接入 | 一个低风险白板插件、故障注入矩阵 | Start 失败、Stop 超时、并发关闭/停用、残留待重启均有真实断言；文档会话不被销毁 |

首轮必加故障测试：Start 注册部分贡献后抛异常；Stop 忽略取消时 Runtime 不伪报已回收；同插件 Reload/Disable/Uninstall 与窗口关闭并发；宿主事件/Command/资源字典/后台任务各自钉住插件；新版本加载失败时恢复语义成立；旧版本回收失败时对外状态唯一明确；包路径穿越/篡改/依赖缺失/签名信任失败。**双实例事务切换放在上述门禁通过之后。**

---

## 八、许可证确认与吸收代码义务

根 `LICENSE` 确认为 **MPL-2.0**；`backend/Directory.Build.props` 亦声明 `PackageLicenseExpression=MPL-2.0`。依据 §1.10、§3.1–§3.4 与 MPL FAQ：
1. 只借鉴思想、独立实现，与复制受保护源码不是同一情形；建议保留设计参考与独立实现记录。
2. 对外分发含 MPL 代码的源码/二进制时，须满足受覆盖源码的许可、可获取性与告知要求；**不只修改过才有义务**。
3. 修改 MPL 文件或把受保护代码复制到新文件，均需考虑 MPL 覆盖；改名/搬文件不是规避办法。
4. 独立新增、不含 MPL 代码的文件及更大作品可采用其他许可（不意味整个项目必须开源）。
5. 保留版权/许可声明；发布包附许可说明及获取受覆盖源码的方式。
6. 内部使用/修改与对外分发义务不同，不应写成「内部一改就必须公开」。

建议：思想吸收可先行；代码复制建立文件级来源与许可台账，对外交付前做法务复核。以上为工程合规提示，不替代法律意见。

---

## 九、正面评价与最终建议

**做得好的部分**：没有把 README「零残留」当已验证结论；正确识别 ALC 非安全沙箱、签名非代码安全；把 WPF 生命周期、UI 引用释放、Document Session 独立列为核心问题；首选 Metadata Contribution 并对 XAML/BAML 分级；主张真实样例与回收测试后再冻结 API。Furion 的独立 Provider、变更门控、故障隔离、回收协调、诊断和包信任实现提供了可研究的工程证据。

**最终确认**：
> 批准「架构基线 + 纯 .NET 插件回收 + WPF 支持边界 PoC」。
>
> 暂不批准「已具备事务式热更新、任意 UI 可卸载、不可信插件安全执行」的产品承诺。
>
> Furion 可直接借鉴的是插件治理机制与验证方法；平台无关桌面 Runtime、WPF UI 清理闭环、白板会话交接及真正的版本切换事务，必须由我方适配、自研并以测试建立证据。
