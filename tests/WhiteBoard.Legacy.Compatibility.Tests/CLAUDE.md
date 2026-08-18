[根目录](../../CLAUDE.md) > [tests](../) > **WhiteBoard.Legacy.Compatibility.Tests**

# WhiteBoard.Legacy.Compatibility.Tests

## 模块职责
以 STA/WPF 测试验证共享 legacy compatibility host 的输入验证、容器所有权、Dispatcher 线程约束、失败回滚和重新加载语义，不重复冻结领域行为。

## 入口与关键符号
- `LegacyWhiteboardPluginHostTests.cs`：路径、空 host、容器占用、非所属 Dispatcher、失败后重试，以及每个初始化/卸载阶段失败后继续清理和安全错误模型。
- `LifecycleFixturePlugin.cs`：仅用于测试的 collectible artifact；通过受控环境变量注入单阶段失败并记录生命周期顺序，不模拟 legacy 领域行为。
- `Sta`：长期存活的 STA Dispatcher runner，确保 `ContentControl` 生命周期在其所属线程执行。

## 依赖与配置
`net10.0-windows`、WPF、xUnit；项目引用 Compatibility 与冻结 Contracts/Contracts.Wpf。真实 `WhiteBoard.Plugin` artifact 生命周期 smoke 由 Spike 测试的 `LegacyCompatibility` 分类负责。

## 边界
测试只能使用公开 legacy contracts 或 Compatibility 的 internal 受控入口；不得反射 plugin 私有状态、View/DataContext 或领域 Session。
