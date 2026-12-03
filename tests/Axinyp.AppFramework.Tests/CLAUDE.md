[根目录](../../CLAUDE.md) > [tests](../) > **Axinyp.AppFramework.Tests**

# Axinyp.AppFramework.Tests

## 模块职责
验证非 WPF Hosting 实现的模块装配、生命周期、插件发现、设置、本地化和服务生命周期边界。

## 入口与关键符号
测试以 xUnit 为主；`FrameworkLifecycleTests` 验证状态/模块/启动任务顺序、失败回滚和 lifetime-aware 异常隔离；`ModuleOrderingTests`、`ModularHostBuildGuardTests` 验证排序与 Build 前约束；`PluginDiscoveryTests` 覆盖清单、依赖、失败分类和加载；`JsonSettingsStoreTests`、`LocalizationServiceTests` 覆盖存储和文化切换。

## 依赖与配置
`net10.0`、不可打包；ProjectReference 到 Hosting，引用 xUnit 和 Microsoft.NET.Test.Sdk。`TestSupport/RecordingLoggerProvider.cs` 通过 Compile Link 复用。

## 测试策略
测试重点是可观察事件顺序、反向清理、安全诊断和公共契约，而不是内部实现细节。插件测试使用 fixture/临时目录，避免依赖真实不受控 DLL。

## 边界与导航
只验证 Hosting 层，不测试 WPF Dispatcher；WPF 行为见 [Axinyp.AppFramework.Wpf.Tests](../Axinyp.AppFramework.Wpf.Tests/CLAUDE.md)。修改模块/插件生命周期时应先更新这里的回归场景。

## 相关文件清单
`FrameworkLifecycleTests.cs`、`ModuleOrderingTests.cs`、`PluginDiscoveryTests.cs`、`JsonSettingsStoreTests.cs`、`LocalizationServiceTests.cs`、`ServiceLifetimeValidatorTests.cs`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块测试文档。
