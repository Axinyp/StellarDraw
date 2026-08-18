[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Contracts**

# WhiteBoard.Contracts

## 模块职责
冻结白板插件与宿主共享的非 WPF 契约：消息、Hub envelope、事件/能力模型、插件接口、消息总线和协作/保存/OCR/预测服务接口。

## 入口与关键符号
`Plugin/IPlugin.cs`、`IPluginMessageBus.cs`、`IHostCapabilities.cs`；`Models/PluginMessage.cs`、`WhiteboardEvent.cs`；`Hub/HubEnvelopeSerializer.cs`；`Services/` 中的服务契约。

## 依赖与配置
`net10.0`，不使用中央包版本管理；主要使用框架内置序列化能力，并对历史 XML 注释告警做局部兼容处理。

## 测试
`legacy/tests/WhiteBoard.Protocol.Tests` 验证协议/序列化相关行为；AI、Core、UI 和 Host 测试通过这些契约进行集成验证。

## 边界与导航
冻结契约不能被 Axinyp 公共 API 继承或改名混用。活跃 Client 可以 ProjectReference 它进行回接，但 consumer bridge 必须保持私有。

## 相关文件清单
`Plugin/`、`Models/`、`Services/`、`Hub/`、`WhiteBoard.Contracts.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
