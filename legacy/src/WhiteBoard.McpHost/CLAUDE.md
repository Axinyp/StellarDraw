[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.McpHost**

# WhiteBoard.McpHost

## 模块职责
冻结的外部 MCP stdio 宿主：通过命名管道连接 WPF 进程，获取工具列表，将工具包装成 MCP Server Tool，并通过 stdio 提供给 Claude Desktop/Cursor 等客户端。

## 入口与关键符号
`Program.cs`：读取 `WHITEBOARD_MCP_TOKEN`/`WHITEBOARD_MCP_PIPE_NAME`，连接 `WhiteboardMcpPipeClient`，注册 `McpPipeBackedAiFunction` 和 stdio transport。

## 依赖与配置
`net10.0-windows` Exe；依赖 `WhiteBoard.Mcp.Core`、ModelContextProtocol 1.4.0 和 Microsoft.Extensions.Hosting。token 缺失、管道连接失败或无工具时返回不同非零退出码。

## 测试
对应 `legacy/tests` 未发现专属 McpHost 测试；主要由构建和 MCP Core 相关链路验证。

## 边界与导航
冻结参考实现，不是活跃框架的 MCP API。环境变量和管道名称来自运行时配置，不能写入 token 或原始异常日志。

## 相关文件清单
`Program.cs`、`McpPipeBackedAiFunction.cs`、`WhiteBoard.McpHost.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
