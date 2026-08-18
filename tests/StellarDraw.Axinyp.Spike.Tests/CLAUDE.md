[根目录](../../CLAUDE.md) > [tests](../) > **StellarDraw.Axinyp.Spike.Tests**

# StellarDraw.Axinyp.Spike.Tests

## 模块职责
验证 Spike 消费者的参数解析、私有消息总线、主窗口激活和 legacy 插件 bridge 的失败清理/兼容性路径。

## 入口与关键符号
`SpikeIntegrationTests.cs` 包含 `LegacyPluginOptionsTests`、`LegacyPluginMessageBusTests`、`LegacyWhiteboardPluginBridgeTests` 和 `MainWindowActivationTests`；STA 辅助器验证 WPF 内容槽位和 Dispatcher 规则。

## 依赖与配置
`net10.0-windows`、不可打包；ProjectReference 到 `consumers/StellarDraw.Axinyp.Spike`，引用 xUnit 和 Test SDK。

## 测试策略
默认只运行消费者私有 bridge、参数边界和 Shell 激活测试；带 `LegacyCompatibility` trait 的真实插件测试只有设置 `STELLARDRAW_TRUSTED_LEGACY_PLUGIN` 为绝对 DLL 路径才启用。

## 边界与导航
测试不能把 legacy plugin 变成 Axinyp 公共依赖，也不能把 ALC 描述为安全隔离。包消费问题优先在 Spike/consumer-smoke 验证，不修改框架契约以迁就旧插件。

## 相关文件清单
`SpikeIntegrationTests.cs`、`GlobalUsings.cs`、`StellarDraw.Axinyp.Spike.Tests.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块测试文档。
