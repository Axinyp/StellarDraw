# Axinyp.AppFramework 包说明

Axinyp.AppFramework 是基于 Microsoft Generic Host、Microsoft DI 和 WPF 的可复用应用基础设施。仓库同时维护 StellarDraw 白板产品，但白板业务不属于这些包的公共 API。

## 包关系

```text
Axinyp.AppFramework.Abstractions
        ↓
Axinyp.AppFramework
        ↓
Axinyp.AppFramework.Wpf
```

- `Axinyp.AppFramework.Abstractions`：稳定的模块、生命周期、设置、本地化和 WPF 契约。
- `Axinyp.AppFramework`：Generic Host 模块装配、生命周期、启动期插件发现、设置和本地化实现。
- `Axinyp.AppFramework.Wpf`：Window、Region、Navigation、Dialog、Theme、本地化绑定和 WPF 应用生命周期实现。

## 最小 WPF 接入

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.AddModularHosting();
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

`WpfApplicationLifecycle` 统一处理启动失败、协调关闭、宿主停止和 `Application.Exit` 兜底释放。消费者不需要在 `OnExit` 中重复停止和释放 Host。

## 设计边界

- 模块必须在 `BuildModularHost()` 前注册；直接调用 `builder.Build()` 不会完成模块装配。
- 当前插件能力是构建前发现与启动期加载；`AssemblyLoadContext` 只提供依赖隔离，不是安全沙箱。
- 不包含业务 Shell、白板领域、AI、MCP、协作或保存实现。
- 不使用命名约定扫描，ViewModel 到 View 的映射必须显式注册。
- 设置存储拒绝敏感键，不能替代凭据管理器。

## 本地包验证

仓库通过 `dotnet pack` 生成本地包，并使用 `consumer-smoke/` 以纯 `PackageReference` 验证 clean restore/build。包不自动发布到线上源。
