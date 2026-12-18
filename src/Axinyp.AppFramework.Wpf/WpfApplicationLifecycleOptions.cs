using System.Windows;
using Microsoft.Extensions.Hosting;

namespace Axinyp.AppFramework.Wpf;

/// <summary>
/// <see cref="WpfApplicationLifecycle.RunAsync"/> 的启停编排配置。
/// </summary>
/// <remarks>
/// 释放线程契约：协调停机（含强制退出）一律在线程池执行宿主释放，避免默认 DI 的同步
/// <c>Dispose</c> 在 UI 线程阻塞 Dispatcher。释放实现不得依赖 UI 线程亲和；
/// 需要访问 WPF 对象的资源必须自行经 <c>Dispatcher.InvokeAsync</c> 调度，
/// 并注意真实应用退出（<see cref="System.Windows.Application.Shutdown()"/>）期间
/// Dispatcher 可能不再推进——退出路径上的 UI 工作应在退出请求之前完成。
/// 宿主停止（含模块 <c>StopAsync</c>）同样在线程池执行：同步阻塞的停止不得留在 UI 线程，
/// 否则第二次关闭无法进入、强制退出计时无从启动；需要 UI 线程的停止逻辑必须自行调度。
/// 业务收尾（<see cref="BeforeHostStopAsync"/>）与停止、释放一并移入线程池：
/// 在 UI 线程启动会让它的 await 续体排进 Dispatcher，真实应用退出时永远不会被推进。
/// </remarks>
public sealed class WpfApplicationLifecycleOptions
{
    /// <summary>
    /// 构建模块化宿主（含全部服务与模块注册）。仅调用一次，在调用线程（通常是 UI 线程）执行。
    /// 宿主启动（<c>StartAsync</c> 与模块启动）随后在线程池执行：
    /// 托管服务与模块的启动逻辑不得依赖 UI 线程亲和，需要 UI 的初始化须自行调度到 Dispatcher
    /// （启动捕获 UI 上下文后，真实应用退出会把续体永远留在已停止的 Dispatcher 上，
    /// 清理便无法确认宿主启动结束）。
    /// </summary>
    public required Func<IHost> HostFactory { get; init; }

    /// <summary>
    /// 宿主启动成功后创建并显示 Shell 主窗口（通常经 IWindowManager）。
    /// 返回的窗口会被挂接协调停机：首次关闭请求先取消、异步完成宿主停止后再真正关闭。
    /// </summary>
    public required Func<IHost, Task<Window>> ShellFactory { get; init; }

    /// <summary>
    /// Shell 显示完成后的后续初始化（如加载业务插件）。
    /// 异常会记录并按 <see cref="ShowFailureDialogs"/> 提示，但不会终止应用——
    /// 后续初始化属于业务接入层，其失败不应被混淆为宿主启动失败。
    /// </summary>
    public Func<IHost, Window, Task>? AfterShellShownAsync { get; init; }

    /// <summary>
    /// 协调停机时、停止宿主之前执行的业务收尾（如插件卸载、视图脱离）。
    /// 抛出的异常会使本次停机失败并保持窗口打开；下一次关闭请求将强制退出。
    /// 与停止、释放一样在线程池执行：不得直接访问 UI 线程亲和的对象；
    /// 需要 UI 的收尾自行经 <c>Dispatcher.InvokeAsync</c> 调度，并在 Dispatcher
    /// 已开始关闭（真实应用退出）时跳过——此时宿主仍会停止与释放。
    /// 不可取消的退出（<see cref="System.Windows.Application.Exit"/>）会同步阻塞 Dispatcher 线程：
    /// 只要 Dispatcher 尚未开始拆除，框架在退出等待期间泵消息并继续等待收尾；
    /// 只有 Dispatcher 开始/完成拆除（排回 UI 的续体不会再执行）时才放弃收尾，
    /// 直接停止与释放宿主。收尾因此必须可被放弃，不能把关键持久化只放在这里。
    /// </summary>
    public Func<Task>? BeforeHostStopAsync { get; init; }

    /// <summary>
    /// 在 Shell 协调器就绪后订阅主 Dispatcher、AppDomain 和未观察任务异常，默认关闭。
    /// 进程级事件只报告；仅明确处理的可恢复 Dispatcher 异常会标记为已处理。
    /// 仅应由进程主宿主启用。进入停机或不可取消退出时撤销订阅。
    /// </summary>
    public bool EnableGlobalExceptionHandling { get; init; }

    /// <summary>失败对话框标题。</summary>
    public string FailureCaption { get; init; } = "应用错误";

    /// <summary>宿主启动失败时的用户提示文本；不得包含敏感信息。</summary>
    public string StartupFailureMessage { get; init; } = "应用无法启动，请查看应用日志后重试。";

    /// <summary>协调停机失败时的用户提示文本。</summary>
    public string ShutdownFailureMessage { get; init; } = "应用关闭未能完成，请查看应用日志；再次关闭窗口将强制退出。";

    /// <summary>
    /// 停机失败后强制退出等待宿主释放的上限；超时后跳过等待、记录告警并继续关闭窗口。
    /// </summary>
    public TimeSpan ForceExitTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>是否弹出失败提示对话框。无人值守或测试场景可关闭，仅保留日志。</summary>
    public bool ShowFailureDialogs { get; init; } = true;

    /// <summary>
    /// 启动失败时的退出动作，默认 <c>application.Shutdown(exitCode)</c>。
    /// 测试宿主共享 Application 时可替换，避免真正关闭消息循环。
    /// </summary>
    public Action<int>? ShutdownAction { get; init; }
}
