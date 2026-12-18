# 诊断快照和公共 API 基线

## 读取宿主状态

`AddModularHosting()` 注册单例 `IFrameworkDiagnostics`。在宿主构建完成、容器释放之前均可调用，不需要启用插件或 WPF。启动失败后应在释放宿主前采集。

```csharp
using Axinyp.AppFramework.Abstractions.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

var diagnostics = host.Services.GetRequiredService<IFrameworkDiagnostics>();
var snapshot = diagnostics.Capture();
Console.WriteLine($"{snapshot.CapturedAtUtc:O} {snapshot.State} " +
    $"{snapshot.Startup.Stage} tasks={snapshot.Startup.CompletedTaskCount} " +
    $"modules={snapshot.Modules.Count} plugins={snapshot.Plugins.Count}");
```

- `State` 是应用生命周期状态。`Startup` 只描述框架自己的启动流程：`Pending → Initialize → StartupTask → Start → Completed`。其他托管服务仍可能失败，不能仅凭 `Completed` 判定整个宿主已启动。
- 失败回滚完成后，`Startup.Stage` 保留失败阶段，`ExceptionType` 给出异常类型。`CompletedTaskCount` 只统计成功返回的宿主及启动期插件任务，不包含动态装载时执行的任务。构建宿主之前的错误仍查看构建异常和日志。
- `Modules` 按目录顺序复制标识、类型名和依赖类型名，不保留模块或 `Type`。`Plugins` 记录插件句柄状态；`DiscoveryFailures` 单列发现错误，不把缺失的 ID 替换成目录。诊断不会再次执行任务或触发插件装载。
- 默认快照可在卸载插件后继续保存或序列化。它不包含目录字段、原始异常、错误消息或配置内容。模块 ID、插件 ID 等仍由应用提供，对外发送前请按业务要求脱敏。若替换插件服务，自定义实现也应遵守该约定。
- 采集不是跨目录事务。各集合独立复制；启停或动态装卸期间可能观察到相邻阶段。需要核对最终结果时，请等待相应操作完成后再采集。不要长期持有宿主服务来代替保存快照。

## 变更公共 API

三个可打包项目使用 `Microsoft.CodeAnalysis.PublicApiAnalyzers`，只在构建时使用，不向消费者传递。日常构建和 CI 共用同一检查：

```powershell
dotnet restore Axinyp.AppFramework.slnx
dotnet build Axinyp.AppFramework.slnx -c Release --no-restore
dotnet test Axinyp.AppFramework.slnx -c Release --no-build
```

`PublicAPI.Shipped.txt` 的初始内容以引入检查时的工作树为准，**不是历史发布包的逆向还原**。新增诊断契约登记在 `PublicAPI.Unshipped.txt`。`Abstractions` 两个目标共用主清单，Windows 专属签名写入 `PublicAPI.Shipped.Wpf.txt` / `PublicAPI.Unshipped.Wpf.txt`，避免将 WPF 类型带入通用目标。

1. 新增公开类型或成员触发 `RS0016`：先判断能否保持 `internal`。确需公开时，审查签名、可空性、默认值和 XML 文档，把分析器提示的声明登记到对应的 Unshipped 清单。不要把诊断输出整批覆盖到 Shipped。
2. 既有声明消失触发 `RS0017`：先排查误删、改名、参数或返回类型变化。优先保留旧入口，提供新入口和迁移说明。确需破坏兼容性时单独评审版本和迁移计划，不要通过禁用规则放行。
3. 发布时才将确认发布的新增声明归入对应的 Shipped 清单，保留共享清单的 `#nullable enable`。两个目标都须构建通过。

这是签名变更检查，不证明行为兼容，也没有与历史 NuGet 包做二进制比较。仍需运行框架测试和包消费验证。
