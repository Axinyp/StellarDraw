[根目录](../../CLAUDE.md) > [consumers](../) > **StellarDraw.Axinyp.Spike**

# StellarDraw.Axinyp.Spike

## 模块职责
Axinyp 包边界消费者 Spike，验证真实 WPF Shell、主题、本地化、Region 和应用侧共享 legacy plugin compatibility host。默认使用 NuGet 包；只有显式开启时才使用 ProjectReference 方便本地联调。

## 入口与关键符号
- `App.xaml.cs`：通过 `WpfApplicationLifecycle.RunAsync` 构建消费者 Host，并在停机前卸载 legacy plugin。
- `MainWindow.xaml(.cs)`：Region 导航成功后调用 `LegacyWhiteboardPluginHost`，并在协调停机时卸载。
- `LegacyPluginOptions.cs`、`LegacyPluginMessageBus.cs`、`LegacyHostCapabilities.cs`：消费者私有参数、消息与宿主能力适配。
- `StatusRegionView*`：Shell 状态区域。

## 依赖与配置
`net10.0-windows` WinExe，默认 PackageReference `Axinyp.AppFramework`/`.Wpf` 1.0.0；`UseAxinypProjectReferences=true` 可切换源码联调。应用侧本地引用 Compatibility，legacy Contracts/Contracts.Wpf 使用 ProjectReference。可信插件路径由 `--legacy-plugin` 或测试环境变量 `STELLARDRAW_TRUSTED_LEGACY_PLUGIN` 提供。

## 测试
`tests/StellarDraw.Axinyp.Spike.Tests` 覆盖参数边界、消息总线、窗口激活和 shared host 的失败清理/兼容性路径；标记 `LegacyCompatibility` 的测试仅在显式注入可信 DLL 时执行。

## 边界与导航
- Compatibility host 是产品侧适配，不是 `IModule`，不导出 `WhiteboardSession`，不构成安全沙箱。
- 不能让 Axinyp 框架或公共包依赖 legacy 项目；不得用源码引用掩盖默认包消费问题。
- 详细边界见 [`docs/development-boundaries.md`](../../docs/development-boundaries.md)。
