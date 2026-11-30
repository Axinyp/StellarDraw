[根目录](../../CLAUDE.md) > [tests](../) > **WhiteBoard.Client.Tests**

# WhiteBoard.Client.Tests

## 模块职责
验证活跃 Client Shell 的主窗口激活、首次 Region 导航完成信号、正式 Product Document Mode 的安全状态、产品 facade、按 `PageId` 的工作区用例、P4 产品操作串行化、内容 checkpoint 文档持久化以及 Client 不引用 legacy runtime；不重复覆盖冻结白板领域行为。

## 入口与关键符号
- `MainWindowShellTests.cs`：主窗口、Shell-ready 信号、导航失败安全状态以及正式 Shell 仅保留产品 Region 的边界。
- `ApplicationFacadeContractsTests.cs`：产品 DTO/fake facade、legacy snapshot 映射、New/AddPage/按 ID 选页/空 history 操作、稳定错误码、DI 注册、P4 FIFO 协调器、workspace ViewModel 以及 Client 输出程序集不引用 legacy runtime。
- `DocumentPersistenceTests.cs`：打开/保存/另存为、内容 checkpoint、保存期间 mutation 不误清 dirty、文件 store 边界。
- `Sta.cs`：共享 WPF STA Dispatcher 测试运行器。

## 依赖与配置
`net10.0-windows`、启用 WPF、不可打包；ProjectReference 到 `src/WhiteBoard.Client`、`src/WhiteBoard.Client.Application.Contracts` 和 `src/WhiteBoard.Client.LegacyAdapters`，引用 xUnit 和 Test SDK。

## 测试策略
UI 测试必须在 STA 上执行并显式关闭窗口；正式 Client 测试确认 Product Document Mode 不加载插件宿主，Compatibility 生命周期由 `WhiteBoard.Legacy.Compatibility.Tests` 与 Spike trusted artifact smoke 覆盖。真实 legacy 领域行为由 `legacy/tests` 持续回归。

## 边界与导航
Client 测试不应推动领域逻辑回写 `src` 框架；不得恢复正式 Client 的 plugin host、plugin view 或双 runtime 路径。

## 相关文件清单
`MainWindowShellTests.cs`、`ApplicationFacadeContractsTests.cs`、`Sta.cs`、`WhiteBoard.Client.Tests.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成模块测试文档。
