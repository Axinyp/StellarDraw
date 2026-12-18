# WPF 应用关闭与异常处理

`AddModularHosting()` 注册默认的 `IApplicationExceptionReporter`，但不订阅全局事件。关闭守卫与异常处理器均从**宿主根容器**解析，不会扫描插件私有容器。两项能力可独立使用。

## 接入

以下示例中 `DocumentCloseGuard` 和 `EditorExceptionHandler` 是应用自己的实现，`ShowShellAsync` 是已有的窗口工厂。

```csharp
using Axinyp.AppFramework.Abstractions.Diagnostics;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Wpf;

var builder = Host.CreateApplicationBuilder();
builder.AddModularHosting();
builder.Services.AddSingleton<IApplicationCloseGuard, DocumentCloseGuard>();
builder.Services.AddSingleton<IApplicationExceptionHandler, EditorExceptionHandler>();

await WpfApplicationLifecycle.RunAsync(application, new()
{
    HostFactory = () => builder.BuildModularHost(),
    ShellFactory = ShowShellAsync,
    EnableGlobalExceptionHandling = true,
});
```

## 关闭守卫：先确认，再停机

实现 `ValueTask<bool> CanCloseAsync(ApplicationCloseReason reason, CancellationToken cancellationToken)`。守卫按注册顺序在 UI 线程开始执行；遇到首个拒绝、取消或异常就停止询问。需要保存时应等待保存真正结束，根据结果返回是否允许关闭，不能在提交保存任务后直接返回 `true`。

| 阶段 | 行为 |
| --- | --- |
| 询问中 | 关窗与 `ShutdownAsync` 共享首个请求的来源和结果；重复点击不触发强制退出计时。不要在守卫里等待 `ShutdownAsync`，重入会被拒绝。 |
| 拒绝、取消或抛错 | 窗口与宿主保持运行，下次请求重新询问。非取消异常记录 `ApplicationCloseGuardFailed`（1166）。 |
| 全部同意 | 只进入一次停机，在线程池执行 `BeforeHostStopAsync`、停止和释放。该阶段已不可撤回，不应再询问是否保存。 |
| `Application.Exit` 接管 | 不等待守卫；通知取消并忽略迟到的同意。强制退出不是可靠的持久化机会。 |

菜单“退出”应先请求协调停机，不能直接调用 `Application.Shutdown()` 或在 `finally` 里无条件退出：

```csharp
try
{
    await WpfApplicationLifecycle.ShutdownAsync(application);
}
catch (OperationCanceledException)
{
    return; // 未确认完成，保留窗口。
}
application.Shutdown(); // 仅成功后执行；超时、释放失败等异常仍交给上层处理。
```

## 应用异常：默认只报告

业务代码可以注入 `IApplicationExceptionReporter` 并调用 `reporter.Report(new(error))`，不需要 WPF。默认实现先记录原始异常（1070），再顺序通知全部 `IApplicationExceptionHandler`。处理器抛错会单独记录（1071），不会替换原始异常或阻断后续处理器。同一线程的递归报告直接返回 `false`。

仅进程主宿主应打开 `EnableGlobalExceptionHandling`。监听从 Shell 协调器注册开始，守卫拒绝关闭时保留；一旦进入停机、退出接管或 Dispatcher 关闭即退订。启动失败沿用原有启动清理逻辑。异常处理器在事件来源线程同步执行，应保持线程安全、避免等待 UI、避免重复写入含敏感信息的异常详情。

- **主 Dispatcher**：只对可明确识别、已安全恢复的错误返回 `true`。只有 `CanHandle` 为真且有策略明确处理时才设置 `Handled`。终止中的异常，或异常链中含内存耗尽、栈溢出、访问冲突的错误均不可恢复。没有处理器时不吞异常。
- **AppDomain / 未观察任务**：仅报告，不阻止进程终止，也不调用 `SetObserved()`。后台任务仍需由发起方等待并处理失败。

验证见 `ApplicationExceptionReporterTests` 与 `ApplicationProtectionTests`；原有协调停机和进程退出回归分别由 `WpfApplicationLifecycleTests`、`WpfLifecycleProcessProbeTests` 覆盖。
