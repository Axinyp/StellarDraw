[根目录](../../../CLAUDE.md) > [src](../../) > **Axinyp.AppFramework**

# Axinyp.AppFramework

## 模块职责
Generic Host 的非 WPF 默认实现：Build 前模块收集与拓扑排序、模块生命周期、启动期插件发现与 collectible ALC、JSON 设置存储、ResourceManager 本地化及服务生命周期校验。

## 入口与关键符号
- `Extensions/HostApplicationBuilderExtensions.cs`：`AddModularHosting`、`AddModule`、`BuildModularHost`，是模块世界进入运行时世界的唯一入口。
- `Internal/ModuleRegistry.cs`、`ModuleGraphSorter.cs`：收集、重复校验、缺失依赖检查和稳定排序。
- `Internal/FrameworkHostedLifecycleService.cs`：Initialize → startup tasks → Start，停止/失败时反向清理，并发布框架 EventId 1000–1032。
- `Internal/Plugins/StartupPluginDiscoverer.cs`：读取 `plugin.json`（含 `schemaVersion`/`runtime`/`protocolVersion` 与未知顶层字段策略）、校验依赖与资源清单、加载模块并生成安全失败结果。
- `Internal/Plugins/StartupPluginLoadContext.cs`、`StartupPluginRuntime.cs`：隔离加载和 Host 释放时卸载；仅是依赖隔离，不是安全沙箱。
- `Internal/Plugins/PluginServiceContainer.cs`、`PluginServiceRegistry.cs`：每个被接受插件一个独立 `ServiceProvider`，白名单转发宿主服务并转发 `IKeyedServiceProvider`；同步 `Dispose` 委托异步释放（与 `Host.Dispose` 同语义）；注册表把插件模块映射到其容器，供 `ModuleContext` 与启动任务使用。
- `Internal/LifetimeSubscriptionRegistry.cs`：宿主与插件容器内 `IApplicationLifetimeAware` 的统一订阅所有权，支持部分挂接失败回滚与宿主启动失败/释放前的确定性退订。
- `Settings/JsonSettingsStore.cs`：带键名敏感段拒绝、临时文件原子替换、损坏文件隔离和 I/O 降级的偏好存储。

## 对外接口
主要通过 `Axinyp.AppFramework.Abstractions` 暴露 `IModule`、`IApplicationLifetime`、`IPluginCatalog`、`IPluginResourceCatalog`（插件资源 key 入口）、`ISettingsStore` 和扩展方法；实现层不应成为插件默认共享边界。

## 依赖与配置
目标 `net10.0`；引用 Abstractions、`Microsoft.Extensions.Hosting` 和 `CommunityToolkit.Mvvm`。全局规则启用 nullable、隐式 using、文档生成、警告视为错误和确定性构建。插件目录、共享程序集和设置路径由 `PluginDiscoveryOptions`、`SettingsStoreOptions` 等配置提供。

## 测试
`tests/Axinyp.AppFramework.Tests` 覆盖生命周期顺序、失败回滚、状态通知异常隔离、模块排序、Build guard、插件清单/依赖/ALC 发现、设置、定位服务和本地化。

## 边界与导航
- 模块必须在 `BuildModularHost()` 前注册；直接 `builder.Build()` 会触发暂存模块 fail-fast。
- 插件模块的服务注册写入插件容器而非宿主根集合：`host.Services` 解析不到插件服务，插件之间互不可见；白名单仅 `ILoggerFactory`、`ILogger<>`、`IConfiguration`、`IHostEnvironment`、`IHostApplicationLifetime`，且由宿主独占——构建前剔除插件对同名服务（含封闭 `ILogger<T>`）的注册；白名单接口所在程序集（Logging/Hosting Abstractions）默认共享，保证跨 ALC 类型身份一致。插件 `IStartupTask` 与 `IApplicationLifetimeAware` 都在插件容器内工作，启动任务在宿主任务之后执行；生命周期订阅经 `LifetimeSubscriptionRegistry` 统一持有，在正常停止、启动失败回滚、宿主启动失败（其他 `IHostedService` 抛异常、Host 不回滚）与插件容器释放前退订。宿主终结路径（`PluginAwareHost` 直接清空模块目录（覆盖从未启动的宿主）、`FrameworkHostedLifecycleService.Dispose`、`BuildModularHost` 装配失败、`ModuleRegistry` 终结性失败）清空模块目录/暂存注册/服务注册表引用；插件依赖排序失败时暂存记录被丢弃且禁止复用 builder；调用方保留 builder 时插件模块仍可回收（弱引用测试覆盖）。
- 当前插件只支持构建前发现与启动期装配，不承诺 runtime hot-load/hot-unload。
- 原始异常只进入日志，不进入公共 failure/catalog；插件代码受信任，ALC 不是 sandbox。
- 相关契约见 [Abstractions](../Axinyp.AppFramework.Abstractions/CLAUDE.md)，WPF 适配见 [Hosting.Wpf](../Axinyp.AppFramework.Wpf/CLAUDE.md)。

## 相关文件清单
`Extensions/`、`Internal/`、`Internal/Plugins/`、`Localization/`、`Modules/`、`Plugins/`、`Settings/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块文档。
- 2026-12-04：插件服务注册升级为每插件独立容器 + 白名单转发，补充隔离边界说明。
- 2026-12-04：第三轮 codex 复审整改——同步释放转异步语义、`IKeyedServiceProvider` 转发、生命周期订阅所有权收拢、终结路径引用切断与弱引用测试；修正「Host 自动停止已启动服务」的错误描述（.NET 10 源码核实）。
- 2026-12-04：第四轮复审整改——未启动宿主由包装器直接清空模块目录；排序失败丢弃暂存并禁止复用 builder（`EnsureUsable` 覆盖模块暂存与插件发现入口）；WPF 优雅停机与二次关闭改等待 `DisposeAsync`，`Application.Exit` 同步兜底为有界等待。
- 2026-12-04：第七轮复审整改——`AddStartupPlugins` 配置回调后重新校验 builder（`EnsureUsable` 同时拒绝失效与已装配 builder）；WPF 协调停机引入 `Disposing` 状态（释放返回前重复关闭继续取消）、Exit 兜底捕获释放异常、新增 `WpfApplicationLifecycle.ShutdownAsync` 可控退出入口（共享在途停机、后台调用调度到 UI Dispatcher）与 `ForceExitTimeout` 强制退出上限（UI 线程外释放、启动校验）；停机日志经安全封装。
- 2026-12-04：第七轮复核整改——`AddStartupPlugins` 检测 `Services.IsReadOnly`，配置回调内直接 `Build()` 后拒绝装载插件（句柄无宿主负责释放）；`ForceExitTimeout` 启动校验上限对齐 `Task.Delay`（`(0, uint.MaxValue - 1 ms]`）；WPF 二次关闭在优雅停机在途未返回时按上限放行关窗且不重复释放。
- 2026-12-04：第八轮复审整改——`ModuleRegistry` 在调用模块 `ConfigureServices` 前进入「装配中」状态，`EnsureUsable` 拒绝装配期间新增模块/插件（纯宿主排序失败仍可重试）；WPF 关窗放行与强制退出计时分离、`Application.Exit` 兜底尊重在途停机所有权、强制释放超时/失败以异常告知 `ShutdownAsync` 调用方。
- 2026-12-04：第九轮复审整改——「装配中」前移覆盖 `GetDescriptor` 读取（描述回调重入同样被拒）；WPF `Completed` 状态重放恢复出的停机结论（重复调用不假成功）、`_hostDisposed` 仅在释放成功后置位（失败可重试）、首次关闭同步 `Dispose` 移入线程池、Exit 兜底按强制计时剩余量等待。
- 2026-12-04：第十轮复审整改（WPF 宿主侧配套）——释放对所有宿主统一离 UI 线程执行（含默认 DI 的 `DisposeAsync` 内联同步服务 `Dispose` 的情况）；释放失败结论独立保存，强制重试返回不覆盖；计时中在途停机先失败仍在剩余额度内尝试强制释放；Exit 同步等待按 10s 截断。
- 2026-12-04：第十一轮复审整改——`BuildModularHost` 在拥有清理责任的 `try` 之前调用 `ModuleRegistry.EnsureNotMaterializing`，拒绝模块回调内重入构建（否则外层清理会释放内层宿主正在使用的插件状态）；WPF 期限超时广播、重入抛出与线程契约文档同步。
- 2026-12-04：第十二轮复审整改——同一入口再调用 `ModuleRegistry.EnsureNotMaterialized`：已装配 builder 的二次构建在进入清理区之前被拒绝，不再释放首个宿主正在使用的插件状态；WPF 强制释放与关窗统一截止时间。
- 2026-12-04：第十三轮复审整改——`AddStartupPlugins` 在 `Discover` 返回后、登记插件状态前复查 builder：发现阶段执行的插件构造函数可重入构建同一 builder，拒绝时先释放本轮运行时再上抛，避免「已登记但无宿主负责释放」的句柄；WPF 宿主停止移入线程池、迟到停机失败仍尽力释放。
