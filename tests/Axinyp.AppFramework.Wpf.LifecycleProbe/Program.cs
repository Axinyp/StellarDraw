using System.IO;
using System.Windows;
using System.Windows.Threading;
using Axinyp.AppFramework.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Axinyp.AppFramework.Wpf.LifecycleProbe;

/// <summary>
/// 生命周期子进程探针：以真实 WPF 消息循环驱动 <see cref="WpfApplicationLifecycle"/>，
/// 供测试验证 <see cref="Application.Shutdown()"/> / 窗口关闭在进程退出边界上的顺序。
/// 场景由环境变量 <c>PROBE_SCENARIO</c> 选择，事件行写入 <c>PROBE_EVENTS_PATH</c>。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var application = new ProbeApplication();
        return application.Run();
    }
}

internal sealed class ProbeApplication : Application
{
    private const string ScenarioClose = "close";
    private const string ScenarioApplicationShutdown = "application-shutdown";
    private const string ScenarioShutdownDuringStartup = "shutdown-during-startup";
    private const string ScenarioShutdownDuringStartupContext = "shutdown-during-startup-context";
    private const string ScenarioExitDuringHostStartup = "exit-during-host-startup";
    private const string ScenarioExitDuringStopFailure = "exit-during-stop-failure";

    private readonly ProbeLog _log = new(Environment.GetEnvironmentVariable("PROBE_EVENTS_PATH"));
    private readonly string _scenario = Environment.GetEnvironmentVariable("PROBE_SCENARIO") ?? ScenarioClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _log.Write("startup");

        if (_scenario == ScenarioExitDuringHostStartup)
            ScheduleShutdownDuringHostStartup();

        try
        {
            await WpfApplicationLifecycle.RunAsync(this, new WpfApplicationLifecycleOptions
            {
                HostFactory = BuildHost,
                ShellFactory = CreateShellAsync,
                AfterShellShownAsync = AfterShellShownAsync,
                BeforeHostStopAsync = TeardownAsync,
                ForceExitTimeout = TimeSpan.FromSeconds(5),
                ShowFailureDialogs = false,
            });
        }
        catch (Exception exception)
        {
            _log.Write($"fatal:{exception.GetType().Name}");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // WPF 由 OnExit 的基类实现触发 Exit 事件：协调停机会在 base.OnExit 内同步完成
        // （或按额度超时放弃）。先调基类再记录，事件文件的先后才代表清理是否早于退出返回。
        base.OnExit(e);
        _log.Write("app-exit");
    }

    private void ScheduleShutdownDuringHostStartup()
    {
        // 真实退出发生在宿主启动仍在途、且启动工作还在等 Dispatcher 续体的时候：
        // Exit 回调同步阻塞 Dispatcher，只有嵌套消息泵才能让启动完成、清理开始。
        // 抑制执行流，让退出回调像普通 UI 消息一样运行（不携带启动期的 StartupActive 上下文）。
        var dispatcher = Dispatcher;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                await dispatcher.InvokeAsync(() => Shutdown()).Task;
            });
        }
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting();
        builder.Services.AddSingleton(_log);
        builder.Services.AddSingleton(_ => new ProbeContainerMarker(_log));
        builder.Services.AddSingleton<IHostedService>(
            new ProbeHostedService(_log, failStop: _scenario == ScenarioExitDuringStopFailure));
        if (_scenario == ScenarioExitDuringStopFailure)
        {
            // 释放实现依赖 Dispatcher：Exit 阻塞 Dispatcher 线程期间只有消息泵能完成释放。
            var dispatcher = Dispatcher;
            builder.Services.AddSingleton<IAsyncDisposable>(
                _ => new ProbeDispatcherDisposeService(_log, dispatcher));
        }

        if (_scenario == ScenarioExitDuringHostStartup)
        {
            // 模拟宿主启动期的 Dispatcher 依赖（例如本地化绑定的初始化）：
            // 启动完成要靠排回 UI 的续体，Exit 期间只能由消息泵推进。
            var dispatcher = Dispatcher;
            builder.Services.AddSingleton<IHostedService>(
                new ProbeDispatcherStartupService(_log, dispatcher));
        }

        var host = builder.BuildModularHost();
        _ = host.Services.GetRequiredService<ProbeContainerMarker>();
        if (_scenario == ScenarioExitDuringStopFailure)
            _ = host.Services.GetRequiredService<IAsyncDisposable>();
        return host;
    }

    private async Task<Window> CreateShellAsync(IHost host)
    {
        if (_scenario is ScenarioShutdownDuringStartup or ScenarioShutdownDuringStartupContext)
        {
            // 真实退出发生在 Shell 工厂还挂着 UI 续体的时候：Exit 回调同步阻塞
            // Dispatcher，启动续体只能靠 Exit 内的嵌套消息泵推进。
            var dispatcher = Dispatcher;
            if (_scenario == ScenarioShutdownDuringStartupContext)
            {
                // 不抑制执行流：退出回调携带启动期的执行上下文（StartupActive=true），
                // 但它已不在启动调用栈上——必须与普通排队回调一样等待清理完成，
                // 不能把上下文来源当作「仍在启动栈上」而立即返回。
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    await dispatcher.InvokeAsync(() => Shutdown()).Task;
                });
            }
            else
            {
                // 抑制执行流，让退出回调像普通 UI 消息一样运行（不携带启动期的 StartupActive 上下文）。
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(300);
                        await dispatcher.InvokeAsync(() => Shutdown()).Task;
                    });
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        var window = new Window
        {
            Title = "LifecycleProbe",
            Width = 120,
            Height = 80,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -2000,
            Top = -2000,
        };
        window.Show();
        _log.Write("shell");
        return window;
    }

    private Task AfterShellShownAsync(IHost host, Window shell)
    {
        if (_scenario == ScenarioApplicationShutdown)
        {
            // 复现「收尾尚未完成时被不可取消的退出打断」：先发起关闭让优雅停机进入业务收尾，
            // 再像操作系统关机/菜单退出那样直接调用 Application.Shutdown()——
            // 它在 UI 线程上同步执行 Exit 并阻塞消息泵。
            shell.Close();
            Shutdown();
            _log.Write("after-shutdown");
        }
        else if (_scenario == ScenarioClose)
        {
            shell.Close();
            _log.Write("after-close");
        }
        else if (_scenario == ScenarioExitDuringStopFailure)
        {
            // 先关窗触发优雅停机（StopAsync 失败，窗口保持打开），再像系统关机那样直接
            // Application.Shutdown()：Exit 在 UI 线程同步执行，只能有界等待接管后的释放，
            // 而这里的释放必须排回 Dispatcher——不泵消息就会等满上限。
            var dispatcher = Dispatcher;
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(async () =>
                {
                    await dispatcher.InvokeAsync(() => shell.Close()).Task;
                    await Task.Delay(300);
                    await dispatcher.InvokeAsync(() => Shutdown()).Task;
                });
            }
        }

        return Task.CompletedTask;
    }

    private async Task TeardownAsync()
    {
        _log.Write("teardown-enter");
        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            _log.Write("teardown-skipped");
            return;
        }

        try
        {
            // 消费者的 UI 亲和收尾形态：Application.Exit 阻塞 Dispatcher 时该续体不会再执行。
            await dispatcher.InvokeAsync(() => _log.Write("teardown-ui")).Task;
        }
        catch (OperationCanceledException)
        {
            _log.Write("teardown-canceled");
            return;
        }

        _log.Write("teardown-done");
    }
}

internal sealed class ProbeHostedService(ProbeLog log, bool failStop = false) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        log.Write("host-start");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        log.Write("host-stop");
        return failStop
            ? Task.FromException(new InvalidOperationException("Expected stop failure."))
            : Task.CompletedTask;
    }
}

/// <summary>释放必须排回 Dispatcher 的服务：Exit 阻塞 Dispatcher 线程后只有消息泵能推进它。</summary>
internal sealed class ProbeDispatcherDisposeService(ProbeLog log, Dispatcher dispatcher) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        log.Write("dispose-enter");
        await dispatcher.InvokeAsync(() => log.Write("dispose-ui")).Task;
    }
}

/// <summary>
/// 宿主启动期依赖 Dispatcher 的服务：完成后半段要排回 UI 线程，
/// Exit 阻塞 Dispatcher 后只有嵌套消息泵能让启动真正结束。
/// </summary>
internal sealed class ProbeDispatcherStartupService(ProbeLog log, Dispatcher dispatcher) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        log.Write("host-start-enter");
        // 保证退出请求在启动仍在途时到达。
        await Task.Delay(500, CancellationToken.None);
        await dispatcher.InvokeAsync(() => log.Write("host-start-ui")).Task;
        log.Write("host-start-done");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class ProbeContainerMarker(ProbeLog log) : IDisposable
{
    public void Dispose() => log.Write("disposed");
}

/// <summary>逐行追加写事件文件：进程退出边界上的顺序以文件内容为准。</summary>
internal sealed class ProbeLog(string? path)
{
    private readonly object _sync = new();

    public void Write(string message)
    {
        if (string.IsNullOrEmpty(path))
            return;

        lock (_sync)
            File.AppendAllText(path, message + Environment.NewLine);
    }
}
