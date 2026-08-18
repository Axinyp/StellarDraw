[根目录](../../CLAUDE.md) > [tests](../) > **TestSupport**

# TestSupport

## 模块职责
活跃测试共享辅助代码，目前主要是 `RecordingLoggerProvider`，用于捕获结构化日志、EventId、异常和属性，供框架测试断言。

## 入口与关键符号
- `RecordingLoggerProvider.cs`：测试 LoggerProvider 及日志条目记录模型。

## 依赖与配置
不是独立项目；由 Hosting.Tests 和 Hosting.Wpf.Tests 通过 `Compile Include` 链接使用。

## 测试
无独立测试；由引用它的两个测试项目间接验证。

## 边界与导航
只放无业务语义的测试基础设施，不放生产代码、源项目引用或状态共享。WPF 专属 STA helpers 保留在对应测试项目内。

## 相关文件清单
`RecordingLoggerProvider.cs`。

## 变更记录 (Changelog)
- 2026-08-14T15:45:50：首次扫描生成测试辅助文档。
