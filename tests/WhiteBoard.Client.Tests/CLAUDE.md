[根目录](../../CLAUDE.md) > [tests](../) > **WhiteBoard.Client.Tests**

# WhiteBoard.Client.Tests

## 模块职责
验证活跃 Client Shell 的主窗口激活、首次 Region 导航完成信号、失败时 legacy 插件槽保持为空及安全 Shell 状态，不重复覆盖冻结白板领域行为。

## 入口与关键符号
- `MainWindowShellTests.cs`：主窗口、Shell-ready 信号、导航失败安全状态以及 legacy 插件槽边界。
- `ApplicationFacadeContractsTests.cs`：产品 DTO/fake facade、legacy snapshot 映射、错误码、DI 注册、workspace ViewModel 以及 Client 输出程序集不引用 legacy runtime。
- `Sta.cs`：共享 WPF STA Dispatcher 测试运行器。

## 依赖与配置
`net10.0-windows`、启用 WPF、不可打包；ProjectReference 到 `src/WhiteBoard.Client`、`src/WhiteBoard.Client.Application.Contracts` 和 `src/WhiteBoard.Client.LegacyAdapters`，引用 xUnit 和 Test SDK。

## 测试策略
UI 测试必须在 STA 上执行并显式关闭窗口；legacy plugin 兼容生命周期由 `WhiteBoard.Legacy.Compatibility.Tests` 与 Spike trusted artifact smoke 覆盖。真实 legacy 领域行为由 `legacy/tests` 持续回归。

## 边界与导航
Client 测试不应推动领域逻辑回写 `src` 框架；插件视图清理必须保持“先 detach、再 ALC unload”。

## 相关文件清单
`MainWindowShellTests.cs`、`ApplicationFacadeContractsTests.cs`、`Sta.cs`、`WhiteBoard.Client.Tests.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块测试文档。
