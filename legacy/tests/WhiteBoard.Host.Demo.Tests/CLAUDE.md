[根目录](../../../CLAUDE.md) > [legacy](../../) > [tests](../) > **WhiteBoard.Host.Demo.Tests**

# WhiteBoard.Host.Demo.Tests

## 模块职责
冻结 Demo 宿主与 legacy Plugin 的运行时生命周期回归测试。

## 入口与关键符号
`RuntimePluginLifecycleTests.cs` 覆盖插件加载、启动、视图承载、停止/释放和 ALC 相关边界；`StaDispatcher.cs` 提供 WPF STA 测试运行器。

## 依赖与配置
`net10.0-windows`、WPF、不可打包；ProjectReference 到 WhiteBoard.Host.Demo，使用 xUnit/Test SDK。

## 测试策略与边界
测试按受信任 legacy 插件假设运行，不能解释为 sandbox 或 Axinyp runtime plugin 验证。活跃消费者桥接回归见 `tests/StellarDraw.Axinyp.Spike.Tests`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结测试文档。
