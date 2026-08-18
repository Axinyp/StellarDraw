[根目录](../../../CLAUDE.md) > [legacy](../../) > [src](../) > **WhiteBoard.Protocol**

# WhiteBoard.Protocol

## 模块职责
冻结白板文档和实时操作协议：页/文档 DTO、对象类型、操作类型、版本和序列化边界。

## 入口与关键符号
`Dtos/WhiteboardDocument.cs`、`PageDto.cs`；`Operations/WhiteboardOperation.cs`、`ObjectKind.cs`、`OpType.cs`；`Serialization/ProtocolVersion.cs`。

## 依赖与配置
`net10.0`，无额外项目依赖，显式关闭中央包版本管理。协议应保持可序列化、版本可识别和跨模块稳定。

## 测试
`legacy/tests/WhiteBoard.Protocol.Tests` 覆盖 Hub envelope、PageSerializer 和协议 DTO 序列化。

## 边界与导航
冻结基线协议；修改需评估 Core、AI、Plugin、UI 和远端协作兼容性。活跃框架不应引用此业务协议。

## 相关文件清单
`Dtos/`、`Operations/`、`Serialization/`、`WhiteBoard.Protocol.csproj`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成冻结模块文档。
