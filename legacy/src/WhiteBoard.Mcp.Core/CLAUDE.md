[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Mcp.Core**

# WhiteBoard.Mcp.Core

## 模块职责
冻结 MCP 双向集成核心：嵌入式 HTTP/Streamable HTTP/SSE Server、外部 MCP Client、命名管道 IPC、Session Registry、token 认证和白板工具导出。

## 入口与关键符号
- `Hosting/EmbeddedMcpServerHost.cs`：进程内 Kestrel MCP Server，Bearer token 解析、Session 绑定和工具集合初始化。
- `Registry/McpSessionRegistry.cs`、`McpSessionRegistryTokenFactory.cs`：token 到 AI Session 的受控映射。
- `Server/McpToolBridge.cs`、`WhiteboardMcpServerTool.cs`：工具能力到 MCP Tool 的桥接和 destructive policy。
- `IPC/WhiteboardMcpPipeClient.cs`、`WhiteboardMcpPipeServer.cs`：WPF 进程与外部 McpHost 的命名管道通信。
- `Client/McpClientProvider.cs`：连接外部 MCP Server 并注册工具。

## 依赖与配置
`net10.0-windows`、启用 WPF；依赖 WhiteBoard.AI、ModelContextProtocol 1.4.0、AspNetCore 扩展和 `Microsoft.AspNetCore.App`。token/pipe 名称通过配置或环境变量注入，禁止硬编码凭据。

## 测试
当前未发现专属 `WhiteBoard.Mcp.Core.Tests`；由 legacy Host/McpHost 运行链路、AI 工具测试和 CI 构建间接验证。缺口是 HTTP 认证失败、工具 capability 初始化、IPC 断线和取消清理的独立回归。

## 边界与导航
冻结基线；当前 MCP 设计资料见 `.claude/plan/mcp-integration.md`。不要把 legacy MCP 契约直接下沉到 Axinyp 框架。

## 相关文件清单
`Hosting/`、`Server/`、`Client/`、`Registry/`、`IPC/`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
