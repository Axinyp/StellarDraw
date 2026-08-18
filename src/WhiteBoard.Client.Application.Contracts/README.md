# WhiteBoard.Client.Application.Contracts

产品 Application 层的本地稳定边界，包含 facade、不可变工作区 DTO 和稳定错误码。

该项目不可打包、不依赖 WPF 或 legacy runtime。`WhiteBoard.Client.LegacyAdapters` 通过 friend assembly 使用内部契约，Client Shell 也只通过这些 DTO 与 facade 交互。

## 边界

- 不传递 `WhiteboardSession`、plugin、View、ViewModel、`Type`、`Assembly` 或原始 `Exception`。
- 失败结果只包含 `ProductErrorCode`。
- 不加入 Axinyp 公共包或 `consumer-smoke`。
