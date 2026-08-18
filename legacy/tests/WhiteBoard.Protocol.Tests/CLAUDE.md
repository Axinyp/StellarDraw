[根目录](../../../CLAUDE.md) > [legacy](../../) > [tests](../) > **WhiteBoard.Protocol.Tests**

# WhiteBoard.Protocol.Tests

## 模块职责
冻结 Protocol 和 Contracts 序列化回归，确保 envelope、页面 DTO 和协议版本数据可往返。

## 入口与关键符号
`HubEnvelopeSerializerTests.cs`、`PageSerializerTests.cs`。

## 依赖与配置
`net10.0`，不可打包；ProjectReference 到 WhiteBoard.Protocol，使用 xUnit/Test SDK。

## 测试策略与边界
关注兼容数据格式和无效输入边界；修改协议必须同步评估 Core、Plugin、协作和 legacy 测试。该模块不验证 Axinyp Hosting 契约。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结测试文档。
