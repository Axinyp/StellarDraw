using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Wpf.Internal;

namespace Axinyp.AppFramework.Wpf.Tests;

public sealed class WpfApplicationLifecycleTests
{
    [Fact]
    public async Task RunAsync_CoordinatedClose_RunsTeardownStopsHostThenClosesWindow()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: false, loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = () =>
                {
                    events.Add("teardown");
                    return Task.CompletedTask;
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => events.Add("shutdown"),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);
            Assert.Contains("start:module", events);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close();
            try
            {
                await closed.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"协调停机未完成。events=[{string.Join(",", events)}]; " +
                    $"logs=[{string.Join(",", loggerProvider.Entries.Select(entry => $"{entry.EventId.Name}:{entry.Exception?.ToString() ?? "-"}"))}]");
            }

            Assert.Equal(
                ["start:module", "teardown", "stop:module"],
                events.Where(item => item is "start:module" or "teardown" or "stop:module"));
            Assert.DoesNotContain("shutdown", events);
        });
    }

    [Fact]
    public async Task RunAsync_WhenHostStopFails_KeepsWindowOpenThenForceClosesOnSecondRequest()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await WaitForLogAsync(loggerProvider, WpfHostingEventIds.ApplicationShutdownFailed);

            // 优雅停机失败：窗口保持打开，等待用户决定。
            Assert.True(shell.IsVisible);

            // 第二次关闭请求强制退出：窗口必须能关闭，容器被释放。
            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_WhenHostFactoryThrows_HandlesFailureAndRequestsShutdown()
    {
        await Sta.RunAsync(async () =>
        {
            var exitCodes = new List<int>();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("Expected startup failure."),
                ShellFactory = _ => Task.FromResult<Window>(new Window()),
                ShowFailureDialogs = false,
                ShutdownAction = exitCodes.Add,
            };

            // RunAsync 承诺不抛出：async void OnStartup 调用方依赖该契约。
            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            Assert.Equal([-1], exitCodes);
        });
    }

    [Fact]
    public async Task RunAsync_GracefulClose_WaitsForDispatcherAffineDispose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: new DispatcherAffineAsyncDisposalProbe(events)),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 释放实现必须回到 Dispatcher；同步阻塞 UI 线程的旧路径会在此死锁。
            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("dispatcher-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_SecondCloseDuringForcedDispose_KeepsWindowOpenUntilRelease()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var probe = new BlockingAsyncDisposalProbe(events);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, loggerProvider: loggerProvider,
                    asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await WaitForLogAsync(loggerProvider, WpfHostingEventIds.ApplicationShutdownFailed);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：进入 Disposing，等待阻塞的异步释放
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            shell.Close(); // 第三次关闭：释放未完成前仍取消
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            probe.Release.TrySetResult();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("blocking-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_CompletesDispatcherAffineDisposeBeforeReturning()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events,
                    asyncDisposable: new DispatcherAffineAsyncDisposalProbe(events)),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);
            await WpfApplicationLifecycle.ShutdownAsync(Application.Current);

            // 可控退出路径在返回前已完成异步释放；窗口此时才允许真正关闭。
            Assert.Contains("dispatcher-disposed", events);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_OnDispatcherThread_PumpsDispatcherAffineDispose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var host = BuildHost(events,
                asyncDisposable: new DispatcherAffineAsyncDisposalProbe(events));
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(5),
                });

            // Application.Exit 在 UI 线程同步执行、直接认领释放：释放实现必须排回 Dispatcher，
            // 有界等待只能靠嵌套消息泵把它推进；无泵等待会等满上限后谎报「清理未完成」。
            var watch = System.Diagnostics.Stopwatch.StartNew();
            coordinator.DisposeHostOnProcessExit();
            watch.Stop();

            Assert.Contains("dispatcher-disposed", events);
            Assert.Contains("container-disposed", events);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Exit 兜底等待了 {watch.Elapsed}。");
            // 退出后只重放成功结论，不得再推进一次停机。
            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2));
        });
    }

    [Fact]
    public async Task OnApplicationExit_AsyncDisposeFailure_IsLoggedAndDoesNotThrow()
    {
        await Sta.RunAsync(async () =>
        {
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IAsyncDisposable>(_ => new ThrowingAsyncDisposalProbe());
            builder.AddModularHosting();
            var host = builder.BuildModularHost();
            _ = host.Services.GetRequiredService<IAsyncDisposable>();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, shell,
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                });

            // Exit 是同步契约：释放失败只能记录日志，不得把异常抛回退出回调。
            coordinator.DisposeHostOnProcessExit();

            // 退出路径上的日志投递到线程池（避免阻塞退出），等待写出后再断言。
            await WaitForLogAsync(loggerProvider, WpfHostingEventIds.ApplicationShutdownFailed);
            Assert.Contains(loggerProvider.Entries,
                entry => entry.EventId.Id == WpfHostingEventIds.ApplicationShutdownFailed.Id);
        });
    }

    [Fact]
    public async Task ShutdownAsync_WhileGracefulCloseInFlight_WaitsForSameShutdown()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = async () =>
                {
                    events.Add("teardown-start");
                    await release.Task;
                    events.Add("teardown-end");
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await Task.Delay(100);
            Assert.DoesNotContain("teardown-end", events);

            var shutdown = WpfApplicationLifecycle.ShutdownAsync(Application.Current);
            await Task.Delay(100);
            // 关窗发起的停机仍在途：可控退出必须等待同一次停机，不能提前返回。
            Assert.False(shutdown.IsCompleted);

            release.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("teardown-end", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_FromBackgroundThread_CompletesTeardownOffDispatcher()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = () =>
                {
                    events.Add("teardown");
                    return Task.CompletedTask;
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);
            await Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current))
                .WaitAsync(TimeSpan.FromSeconds(10));

            // 业务收尾与停止、释放一并在线程池执行：真实应用退出期间 Dispatcher
            // 不再推进，依赖 UI 续体的收尾会让宿主永远得不到释放。
            Assert.Contains("teardown", events);
            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_SecondCloseAfterFault_TimesOutHangingReleaseAndClosesWindow()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, loggerProvider: loggerProvider, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await WaitForLogAsync(loggerProvider, WpfHostingEventIds.ApplicationShutdownFailed);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 强制退出：释放挂起，等待上限后跳过并关闭窗口
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("blocking-disposed", events);

            // 放行后台释放，避免残留任务影响后续用例。
            probe.Release.TrySetResult();
        });
    }

    [Fact]
    public async Task RunAsync_SecondCloseWhileGracefulReleaseHangs_ClosesWindowAfterDeadline()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await Task.Delay(100);
            // 停止成功、释放挂起：窗口保持打开，等待用户决定。
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：超过等待上限后放行，不重复释放
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("blocking-disposed", events);

            probe.Release.TrySetResult();
        });
    }

    [Fact]
    public async Task RunAsync_SecondCloseAfterFault_SyncBlockingDisposeStillClosesWindow()
    {
        await Sta.RunAsync(async () =>
        {
            var host = new BlockingSyncHost();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => host,
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = () => throw new InvalidOperationException("Expected stop failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close();
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            // 同步阻塞的 Dispose 不得拖住窗口关闭：强制退出必须离开 UI 线程并有界。
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            host.Release();
        });
    }

    [Fact]
    public async Task RunAsync_ThirdCloseBeforeForcedExitDeadline_KeepsWindowOpen()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(500),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 首次关闭：停止成功，释放挂起
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            shell.Close(); // 二次关闭：启动强制退出计时
            await Task.Delay(50);
            Assert.True(shell.IsVisible);

            // 计时未到时的再次关闭不得放行窗口。
            shell.Close();
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            probe.Release.TrySetResult();
        });
    }

    [Fact]
    public async Task RunAsync_ExitWhileStopHangs_DoesNotStartSecondDispose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe, stopGate: stopGate),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机卡在 StopAsync
            await Task.Delay(100);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：超过上限后放行关窗
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            // Application.Exit 兜底不得在模块仍 StopAsync 时另起释放，也不得追加满额等待。
            var coordinator = WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current)!;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            coordinator.DisposeHostOnProcessExit();
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Exit 兜底等待了 {watch.Elapsed}。");
            Assert.DoesNotContain("blocking-disposed", events);

            // 放行停止与释放：在途任务完成唯一一次释放。
            stopGate.TrySetResult();
            probe.Release.TrySetResult();
            for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Contains("stop:module", events);
            Assert.Equal(1, events.Count(item => item == "blocking-disposed"));
            Assert.Equal(1, events.Count(item => item == "container-disposed"));
        });
    }

    [Fact]
    public async Task ShutdownAsync_WhenForcedReleaseTimesOut_PropagatesTimeout()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, loggerProvider: loggerProvider, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机失败 → Faulted
            await WaitForLogAsync(loggerProvider, WpfHostingEventIds.ApplicationShutdownFailed);
            Assert.True(shell.IsVisible);

            // 可控退出承诺「清理完成才成功返回」：强制释放超时必须让调用方感知。
            await Assert.ThrowsAsync<TimeoutException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            // 重复调用必须重放同一结论，不能把「已允许退出」当成「清理完成」。
            await Assert.ThrowsAsync<TimeoutException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            probe.Release.TrySetResult();
            var closed = WaitForClosed(shell);
            shell.Close(); // 强制释放已结束（超时结论），窗口允许关闭
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task ShutdownAsync_AfterApplicationPropertiesCleared_ReplaysPublishedFailure()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, asyncDisposable: new ThrowingAsyncDisposalProbe()),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(500),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机失败 → Faulted
            await Task.Delay(100);

            // 强制释放失败成为已发布的停机结论。
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            // Application.Exit 后 WPF 会清空 Properties：停机结论不能因此丢失，
            // 退出后的公开调用必须重放同一失败，而不是按「从未启动」静默成功。
            Application.Current.Properties.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_AfterForcedReleaseTimeout_DoesNotWaitSecondWindow()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, failStop: true, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(300),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机失败 → Faulted
            await Task.Delay(100);

            // 强制释放超时成为结论；释放任务仍在后台挂起。
            await Assert.ThrowsAsync<TimeoutException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            // 期限已过的 Application.Exit 兜底不得再追加一个完整窗口（修复前固定 10 秒）。
            var coordinator = WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current)!;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            coordinator.DisposeHostOnProcessExit();
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Exit 兜底等待了 {watch.Elapsed}。");
            Assert.DoesNotContain("blocking-disposed", events);

            probe.Release.TrySetResult();
            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_FromIdle_PublishesReplayableSuccess()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var host = BuildHost(events);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    BeforeHostStopAsync = () =>
                    {
                        events.Add("before-stop");
                        return Task.CompletedTask;
                    },
                    ShowFailureDialogs = false,
                });

            // 模拟 Application.Exit 在协调停机从未启动时直接接管释放。
            coordinator.DisposeHostOnProcessExit();
            Assert.Contains("container-disposed", events);

            // 退出后的公开调用只重放终态：不得在后台推进一次停机，
            // BeforeHostStopAsync/StopAsync 不得在已释放的宿主上重跑。
            await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("before-stop", events);
            Assert.DoesNotContain("stop:module", events);
        });
    }

    [Fact]
    public async Task RunAsync_FirstCloseSyncBlockingDispose_SecondCloseStillCloses()
    {
        await Sta.RunAsync(async () =>
        {
            var host = new BlockingSyncHost();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => host,
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 首次关闭：同步 Dispose 挂起不得冻结 Dispatcher，否则二次关闭永远发不出去。
            shell.Close();
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：超过上限后放行
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            host.Release();
        });
    }

    [Fact]
    public async Task RunAsync_ExitBeforeForcedDeadline_WaitsRemainingWindow()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new BlockingAsyncDisposalProbe(events);
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe, stopGate: stopGate),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(800),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机卡在 StopAsync
            await Task.Delay(100);
            shell.Close(); // 二次关闭：启动强制退出计时（剩余约 700ms）
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            var coordinator = WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current)!;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            coordinator.DisposeHostOnProcessExit();
            watch.Stop();

            // 计时未到期时 Exit 不得提前跳过：应等待剩余窗口而不是立即返回。
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(200), $"Exit 只等待了 {watch.Elapsed}。");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Exit 等待了 {watch.Elapsed}。");
            Assert.DoesNotContain("blocking-disposed", events);

            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            stopGate.TrySetResult();
            probe.Release.TrySetResult();
            for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Equal(1, events.Count(item => item == "blocking-disposed"));
            Assert.Equal(1, events.Count(item => item == "container-disposed"));
        });
    }

    [Fact]
    public async Task RunAsync_DisposeFailureRetriedOnSecondClose()
    {
        await Sta.RunAsync(async () =>
        {
            var host = new FlakyAsyncHost();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => host,
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromSeconds(2),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅释放抛错 → Faulted，窗口保持打开
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 强制路径必须重试释放：失败不能被当成已释放
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, host.DisposeCount);

            // 重试返回不代表补齐（默认 DI 在首个服务抛错后不再遍历剩余服务）：
            // 首次释放失败的结论必须保留，不能被重试改写成成功。
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
        });
    }

    [Fact]
    public async Task RunAsync_GracefulDisposeBlocksBeforeFirstSuspension_SecondCloseStillCloses()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new SyncBlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 真实 DI 容器的 DisposeAsync 在首次挂起前同步阻塞：不得冻结 Dispatcher。
            shell.Close();
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：强制退出计时仍能启动并放行
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            probe.Release.TrySetResult();
            for (var attempt = 0; attempt < 200 && !events.Contains("sync-blocking-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Contains("sync-blocking-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_InFlightShutdownFailsWhileForcedTimerRuns_DisposesBeforeClosing()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                BeforeHostStopAsync = async () =>
                {
                    await stopGate.Task;
                    throw new InvalidOperationException("Expected teardown failure.");
                },
                ForceExitTimeout = TimeSpan.FromMilliseconds(500),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机阻塞在 BeforeHostStopAsync
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：启动强制退出计时
            await Task.Delay(100);
            stopGate.TrySetResult(); // 在途停机先失败：不得直接关窗跳过释放
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_StopFailsThenForcedDisposeHangs_SharesForcedDeadline()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                BeforeHostStopAsync = async () =>
                {
                    await stopGate.Task;
                    throw new InvalidOperationException("Expected teardown failure.");
                },
                ForceExitTimeout = TimeSpan.FromMilliseconds(2000),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机阻塞在 BeforeHostStopAsync
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：启动 2 秒强制退出计时
            await Task.Delay(1000);
            stopGate.TrySetResult(); // 优雅停机先失败：强制释放只能用剩余窗口，且自身会挂住
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            // 关窗与共享释放任务必须共用同一截止时间：窗口关闭时超时结论应已发布。
            var stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1),
                $"等待超时结论耗时 {stopwatch.Elapsed}。");
            Assert.DoesNotContain("blocking-disposed", events);

            probe.Release.TrySetResult();
        });
    }

    [Fact]
    public async Task RunAsync_HostStopSynchronouslyBlocks_DispatcherStillProcessesSecondClose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    stopGate: stopGate, syncBlockingStop: true),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(300),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 宿主停止在返回任务前同步阻塞
            await Task.Delay(100);
            // 停止已移出 UI 线程：Dispatcher 仍可派发，窗口保持打开。
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：只有 Dispatcher 未被冻结才能进入计时
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.DoesNotContain("stop:module", events);
            stopGate.TrySetResult();
        });
    }

    [Fact]
    public async Task Coordinator_ForcedCloseThenDispatcherShutdown_StillDisposesHostOnce()
    {
        await using var hostThread = new WpfDispatcherTestHost();
        var dispatcher = await hostThread.GetDispatcherAsync();

        var events = new List<string>();
        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await dispatcher.InvokeAsync(() => BuildHost(events, stopGate: stopGate));
        // 生产路径的协调停机只会发生在已启动的宿主上；未启动的宿主 StopAsync 直接抛 HostNotRunning。
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        var options = new WpfApplicationLifecycleOptions
        {
            HostFactory = () => host,
            ShellFactory = _ => Task.FromResult(shell),
            ShowFailureDialogs = false,
            BeforeHostStopAsync = () => stopGate.Task,
            ForceExitTimeout = TimeSpan.FromMilliseconds(200),
        };
        var coordinator = new CoordinatedShutdown(
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, host, shell, options);

        await dispatcher.InvokeAsync(() =>
        {
            var closing = new System.ComponentModel.CancelEventArgs();
            coordinator.OnShellClosing(shell, closing);
            Assert.True(closing.Cancel);
        });
        await dispatcher.InvokeAsync(() =>
        {
            var closing = new System.ComponentModel.CancelEventArgs();
            coordinator.OnShellClosing(shell, closing); // 二次关闭：启动强制计时
            Assert.True(closing.Cancel);
        });

        await Task.Delay(500); // 期限到期：关窗放行，之后 Dispatcher 真正结束
        dispatcher.InvokeShutdown();
        await hostThread.DisposeAsync();

        // Dispatcher 已结束：停止的续体不得再依赖它，停止完成后必须仍然发起宿主释放。
        stopGate.TrySetResult();
        for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
            await Task.Delay(25);

        Assert.Contains("stop:module", events);
        Assert.Equal(1, events.Count(entry => entry == "container-disposed"));
    }

    [Fact]
    public async Task Coordinator_SecondCloseAfterBackgroundCompletion_AllowsCloseWithoutForcedDispose()
    {
        await using var hostThread = new WpfDispatcherTestHost();
        var dispatcher = await hostThread.GetDispatcherAsync();

        var events = new List<string>();
        var host = await dispatcher.InvokeAsync(() => BuildHost(events));
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        var options = new WpfApplicationLifecycleOptions
        {
            HostFactory = () => host,
            ShellFactory = _ => Task.FromResult(shell),
            ShowFailureDialogs = false,
            ForceExitTimeout = TimeSpan.FromSeconds(5),
        };
        var coordinator = new CoordinatedShutdown(
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, host, shell, options);

        await dispatcher.InvokeAsync(() =>
        {
            var closing = new System.ComponentModel.CancelEventArgs();
            coordinator.OnShellClosing(shell, closing);
            Assert.True(closing.Cancel);
        });

        for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
            await Task.Delay(25);
        Assert.Contains("container-disposed", events);

        // 释放已在后台完成（状态 Completed）：迟到的二次关闭直接放行，
        // 既不能启动强制退出计时，也不能重复释放宿主。
        var lateCloseCanceled = await dispatcher.InvokeAsync(() =>
        {
            var closing = new System.ComponentModel.CancelEventArgs();
            coordinator.OnShellClosing(shell, closing);
            return closing.Cancel;
        });
        Assert.False(lateCloseCanceled);
        Assert.Equal(1, events.Count(entry => entry == "container-disposed"));
    }

    [Fact]
    public async Task RunAsync_ReleaseCallbackClosesShell_DoesNotStartForcedExit()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var probe = new DispatcherClosingAsyncDisposalProbe(events, shell);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                // 远大于正常释放耗时：清理回调触发的关窗若被当成用户二次关闭，
                // 窗口会一直挂到期限结束。
                ForceExitTimeout = TimeSpan.FromSeconds(5),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            var closed = WaitForClosed(shell);
            shell.Close();

            // 释放回调经 Dispatcher 请求关窗不应启动强制退出计时：
            // 释放完成后窗口应立即正常关闭，而不是等待 5 秒期限。
            await closed.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("probe-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_LateStopFailureAfterForcedClose_StillDisposesHost()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { }, // 保持 Dispatcher 运行（非 Application.Shutdown 退出）
                BeforeHostStopAsync = async () =>
                {
                    await stopGate.Task;
                    throw new InvalidOperationException("Expected late teardown failure.");
                },
                ForceExitTimeout = TimeSpan.FromMilliseconds(300),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机阻塞在 BeforeHostStopAsync
            await Task.Delay(100);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：期限到期放行关窗（停机仍未返回）
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("container-disposed", events);

            stopGate.TrySetResult(); // 迟到的停机失败：没有其他接管者，仍须尽力释放宿主
            for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Contains("container-disposed", events);

            // 已向关窗等待方发布的超时结论不被后台释放成功改写。
            await Assert.ThrowsAsync<TimeoutException>(
                () => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
        });
    }

    [Fact]
    public async Task RunAsync_StartupFailureWithSyncBlockingDispose_KeepsDispatcherResponsive()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var probe = new SyncBlockingAsyncDisposalProbe(events);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: probe),
                ShellFactory = _ => throw new InvalidOperationException("Expected shell creation failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 启动失败后的释放同步阻塞在线程池上：Dispatcher 必须仍可派发。
            await Application.Current.Dispatcher.InvokeAsync(() => events.Add("ui-ping"))
                .Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("ui-ping", events);
            Assert.False(run.IsCompleted);

            probe.Release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("sync-blocking-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_WhenForcedCloseDeadlineExpires_ReturnsTimeoutWithoutSecondDispose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                BeforeHostStopAsync = () => gate.Task,
                ForceExitTimeout = TimeSpan.FromMilliseconds(200),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机卡在 BeforeHostStopAsync
            await Task.Delay(100);

            // 等待同一停机的调用方不能永远挂起：期限超时必须可观察。
            var pending = WpfApplicationLifecycle.ShutdownAsync(Application.Current);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：计时到期后放行关窗
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<TimeoutException>(() => pending);

            // 在途任务仍持有清理所有权：超时结论不得另起释放。
            Assert.DoesNotContain("container-disposed", events);
            gate.TrySetResult();
        });
    }

    [Fact]
    public async Task RunAsync_ShutdownAsyncCalledInsideBeforeHostStop_ThrowsReentry()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            Exception? reentryFailure = null;
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                BeforeHostStopAsync = async () =>
                {
                    try
                    {
                        await WpfApplicationLifecycle.ShutdownAsync(Application.Current);
                    }
                    catch (Exception exception)
                    {
                        reentryFailure = exception;
                    }
                },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            // 重入不是清理成功：必须显式抛出，不能静默返回后让调用方提前退出。
            var exception = Assert.IsType<InvalidOperationException>(reentryFailure);
            Assert.Contains("自身", exception.Message);
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_DuringStartup_WaitsForCoordinatorThenShutsDown()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shellGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = async _ =>
                {
                    await shellGate.Task;
                    shell.Show();
                    return shell;
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);
            await Task.Delay(100);
            Assert.False(run.IsCompleted);

            // 宿主已启动、协调器尚未注册：退出请求不得把「启动尚未完成」报告成清理完成。
            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);

            shellGate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            await pending.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("stop:module", events);
            Assert.Equal(1, events.Count(entry => entry == "container-disposed"));

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task ShutdownAsync_DuringStartupFailure_ReturnsAfterStartupCleanup()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shellGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = async _ =>
                {
                    await shellGate.Task;
                    throw new InvalidOperationException("Expected shell creation failure.");
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);
            await Task.Delay(100);

            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);

            shellGate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            // 启动失败路径完成停止与释放后才放行：等待方直接返回，不会重复清理。
            await pending.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("stop:module", events);
            Assert.Equal(1, events.Count(entry => entry == "container-disposed"));
        });
    }

    [Fact]
    public async Task ShutdownAsync_InsideStartupCallback_ThrowsStartupIncomplete()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var shell = CreateShell();
            Exception? failure = null;
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events),
                ShellFactory = async _ =>
                {
                    try
                    {
                        await WpfApplicationLifecycle.ShutdownAsync(Application.Current);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                    shell.Show();
                    return shell;
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 启动回调内等待会与 RunAsync 互锁：必须显式拒绝，而不是挂起。
            var exception = Assert.IsType<InvalidOperationException>(failure);
            Assert.Contains("启动尚未完成", exception.Message);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task ShutdownAsync_AlreadyWaitingWhenGracefulFails_ReceivesForcedTimeout()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = async () =>
                {
                    await stopGate.Task;
                    throw new InvalidOperationException("Expected teardown failure.");
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromMilliseconds(400),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机阻塞在 BeforeHostStopAsync
            await Task.Delay(100);

            // 已在等待同一次停机的调用方：优雅阶段失败后必须与关窗路径共享强制释放的超时结论。
            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：启动强制退出计时
            stopGate.TrySetResult(); // 优雅停机失败 → 强制释放接管（probe 挂起）
            await closed.WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<TimeoutException>(() => pending);
            Assert.DoesNotContain("blocking-disposed", events);

            probe.Release.TrySetResult();
        });
    }

    [Fact]
    public async Task ShutdownAsync_AlreadyWaitingWhenGracefulFailsThenReleaseSucceeds_ReturnsSuccess()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                BeforeHostStopAsync = () => throw new InvalidOperationException("Expected teardown failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机立即失败：窗口保持打开
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            // 优雅阶段的原始异常只作诊断：强制释放成功后，等待方按清理结果视为完成。
            await Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current))
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WpfApplicationLifecycle.ShutdownAsync(Application.Current); // 后续调用得到同一结论

            Assert.Contains("container-disposed", events);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task RunAsync_StartupFailureWithSyncBlockingStop_KeepsDispatcherResponsive()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, stopGate: stopGate, syncBlockingStop: true),
                ShellFactory = _ => throw new InvalidOperationException("Expected shell creation failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 启动失败后的模块 StopAsync 同步阻塞在线程池上：Dispatcher 必须仍可派发。
            await Application.Current.Dispatcher.InvokeAsync(() => events.Add("ui-ping"))
                .Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("ui-ping", events);
            Assert.False(run.IsCompleted);

            stopGate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_DuringStartupCleanupFailure_ThrowsDisposeFailure()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var shellGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: loggerProvider,
                    asyncDisposable: new ThrowingAsyncDisposalProbe()),
                ShellFactory = async _ =>
                {
                    await shellGate.Task;
                    throw new InvalidOperationException("Expected shell creation failure.");
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);
            await Task.Delay(100);

            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);

            shellGate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            // 启动路径释放失败不能报告成清理完成：等待方必须收到释放异常。
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        });
    }

    [Fact]
    public async Task RunAsync_StartupFailureWithThrowingLifecycleLogger_StillReleasesGateAndHost()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: new ThrowingLifecycleLoggerProvider()),
                ShellFactory = _ => throw new InvalidOperationException("Expected shell creation failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);
            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            await run.WaitAsync(TimeSpan.FromSeconds(10));

            // 生命周期日志抛异常不得跳过清理或让门闩悬挂：清理成功时等待方按「已释放」返回。
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhileGracefulStopFails_TakesOverHostRelease()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = BuildHost(events, failStop: true, loggerProvider: loggerProvider, stopGate: stopGate);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                });

            // 首次关窗触发优雅停机并停在 StopAsync 上。
            coordinator.OnShellClosing(null, new CancelEventArgs());
            await Task.Delay(100);

            // Exit 兜底与在途停机并行：只做有界等待，不并发释放。
            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());

            stopGate.TrySetResult(); // Stop 失败，且没有 ShutdownAsync 等待方接管
            await exit.WaitAsync(TimeSpan.FromSeconds(10));

            // 在途任务已结束但宿主未被释放：Exit 兜底必须接管一次释放，不能直接退出。
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhileForcedDisposeStarts_ReleasesHostOnce()
    {
        await Sta.RunAsync(async () =>
        {
            var loggerProvider = new RecordingLoggerProvider();
            var host = new CountingBlockingHost();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    BeforeHostStopAsync = () => throw new InvalidOperationException("Expected teardown failure."),
                    ShowFailureDialogs = false,
                });

            // 首次关窗立即失败：优雅阶段结束，但还没有任何释放尝试。
            coordinator.OnShellClosing(null, new CancelEventArgs());

            // Exit 兜底先认领释放（宿主释放阻塞在闸门上）。
            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());
            await host.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 强制停机随后接管：所有入口必须共享同一次释放，不能并发再释放一次。
            var shutdown = coordinator.ShutdownAsync();

            host.Release();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            await exit.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, host.DisposeCount);
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhileTeardownInFlight_PublishesTimeoutWithoutStoppingHost()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var host = BuildHost(events, loggerProvider: loggerProvider);
            await host.StartAsync();
            var teardown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    BeforeHostStopAsync = async () =>
                    {
                        events.Add("teardown-enter");
                        await teardown.Task;
                        events.Add("teardown-done");
                    },
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            coordinator.OnShellClosing(null, new CancelEventArgs());
            await WaitForEventAsync(events, "teardown-enter");

            // Exit 的等待上限只结束等待：仍在访问宿主的收尾不得被当成已交出清理所有权，
            // 停机不得在收尾结束前停止或释放宿主。
            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());
            await exit.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.DoesNotContain("teardown-done", events);
            Assert.DoesNotContain("stop:module", events);
            Assert.DoesNotContain("container-disposed", events);
            // 等待同一停机的调用方拿到可重放的超时结论，而不是原始停机异常。
            var timeout = await Assert.ThrowsAsync<TimeoutException>(
                () => coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("等待在途停机", timeout.Message, StringComparison.Ordinal);

            // 收尾放行后，在途停机继续完成停止与释放。
            teardown.TrySetResult();
            await WaitForEventAsync(events, "container-disposed");
            Assert.Contains("teardown-done", events);
            Assert.Contains("stop:module", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_WhenCompletionLogBlocks_WakesEarlyAndLateCallersTogether()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new BlockingCompletionLoggerProvider();
            var host = BuildHost(events, loggerProvider: loggerProvider);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                });

            try
            {
                var first = coordinator.ShutdownAsync();
                await loggerProvider.CompletionLogEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 终态已提交、共享结论已完成：晚到调用方不得先于先到等待方拿到成功，
                // 否则同一次停机对两个调用方给出不一致的可观察状态。
                var second = coordinator.ShutdownAsync();
                await second.WaitAsync(TimeSpan.FromSeconds(2));
                await first.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Contains("container-disposed", events);
            }
            finally
            {
                loggerProvider.Release();
            }
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhenExitWaitTimesOut_PublishesConclusionBeforeBlockingLog()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new BlockingShutdownFailureLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = BuildHost(events, loggerProvider: loggerProvider, stopGate: stopGate);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    BeforeHostStopAsync = () =>
                    {
                        events.Add("teardown-enter");
                        return Task.CompletedTask;
                    },
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            // 停止在途挂住：Exit 的等待额度内停机不会结束，走超时发布分支。
            var shutdown = coordinator.ShutdownAsync();
            await WaitForEventAsync(events, "teardown-enter");

            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());
            await loggerProvider.FailureLogEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 日志提供程序还卡在写入时，等待方必须已经拿到超时结论：
            // Exit 等待超时的结论先于日志发布，阻塞日志不得推迟等待方。
            var timeout = await Assert.ThrowsAsync<TimeoutException>(
                () => shutdown.WaitAsync(TimeSpan.FromSeconds(2)));
            // 区分「已发布的停机超时」与 WaitAsync 自身的等待超时。
            Assert.Contains("等待在途停机", timeout.Message, StringComparison.Ordinal);

            // 日志仍未解除阻塞：Exit 必须已经返回，退出路径不得同步等待日志写出。
            await exit.WaitAsync(TimeSpan.FromSeconds(2));

            loggerProvider.Release();
            stopGate.TrySetResult();
            await WaitForEventAsync(events, "container-disposed");
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_DirectDisposeTimeout_WakesShutdownWaiterWithSameConclusion()
    {
        await Sta.RunAsync(async () =>
        {
            var host = new CountingBlockingHost();
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());
            await host.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Exit 在额度内等不到直接释放：期间重入的等待方挂在可重放的结论上，
            // 而不是永远等待那个仍在阻塞的释放任务。
            var timeout = await Assert.ThrowsAsync<TimeoutException>(
                () => coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("Application.Exit", timeout.Message, StringComparison.Ordinal);
            await exit.WaitAsync(TimeSpan.FromSeconds(5));

            // 迟到的释放成功不得改写已发布的超时结论。
            host.Release();
            await Assert.ThrowsAsync<TimeoutException>(
                () => coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_CanceledDispose_PublishesFailureInsteadOfSuccess()
    {
        await Sta.RunAsync(async () =>
        {
            var host = new CanceledDisposeHost();
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(5),
                });

            // Exit 直接释放：DisposeAsync 以取消结束。取消不是「清理完成」，
            // Exit 与之后重放结论的调用方都必须得到失败，而不是成功。
            coordinator.DisposeHostOnProcessExit();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [Fact]
    public async Task FirstClose_BlockingStartLog_DoesNotBlockSecondClose()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            using var loggerProvider = new BlockingEventLoggerProvider(WpfHostingEventIds.ApplicationShutdownStarting.Id);
            var logger = new LoggerFactory([loggerProvider]).CreateLogger("test");
            var host = BuildHost(events);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                logger, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(5),
                });

            // 首次关窗的启动日志在提供程序内阻塞：那只是线程池上的诊断，
            // 不能持有协调器锁或占住 UI 线程，否则第二次关窗无法派发、强制退出计时也不会启动。
            var shutdown = Task.Run(() => coordinator.ShutdownAsync());
            await loggerProvider.LogEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var closing = new CancelEventArgs();
            coordinator.OnShellClosing(this, closing);
            // 第二次关窗仍被拒绝（停机在途），但必须能立即进入并启动强制退出计时。
            Assert.True(closing.Cancel);

            loggerProvider.Release();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForEventAsync(events, "container-disposed");
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_DisposeCallbackReentersShutdown_RejectsInsteadOfDeadlock()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var probe = new ReentrantShutdownDisposalProbe(events);
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IAsyncDisposable>(_ => probe);
            builder.AddModularHosting();
            var host = builder.BuildModularHost();
            _ = host.Services.GetRequiredService<IAsyncDisposable>();
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(5),
                });
            probe.Coordinator = coordinator;

            // Exit 直接释放期间，释放实现重入 ShutdownAsync 等待的是「自己」：
            // 必须立即失败并可观察，而不是把退出路径挂死。
            coordinator.DisposeHostOnProcessExit();

            Assert.Contains("reentry-rejected", events);
        });
    }

    /// <summary>指定事件首次写入时阻塞：验证诊断不在锁与 UI 关键路径上。</summary>
    private sealed class BlockingEventLoggerProvider(int eventId) : ILoggerProvider
    {
        private readonly ManualResetEventSlim _release = new(false);

        public TaskCompletionSource LogEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new BlockingLogger(this);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        private sealed class BlockingLogger(BlockingEventLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id != owner.Id)
                    return;

                owner.LogEntered.TrySetResult();
                owner._release.Wait(TimeSpan.FromSeconds(30));
            }
        }

        private int Id => eventId;
    }

    /// <summary>DisposeAsync 以取消结束：取消不得被当作「清理完成」发布成功。</summary>
    private sealed class CanceledDisposeHost : IHost, IAsyncDisposable
    {
        public IServiceProvider Services { get; } = new EmptyServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync()
            => new(Task.FromCanceled(new CancellationToken(canceled: true)));

        private sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }

    private sealed class BlockingCompletionLoggerProvider : ILoggerProvider
    {
        private readonly ManualResetEventSlim _release = new(false);

        public TaskCompletionSource CompletionLogEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new BlockingLogger(this);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        private sealed class BlockingLogger(BlockingCompletionLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id != WpfHostingEventIds.ApplicationShutdownCompleted.Id)
                    return;

                owner.CompletionLogEntered.TrySetResult();
                owner._release.Wait(TimeSpan.FromSeconds(30));
            }
        }
    }

    /// <summary>阻塞在停机失败警告的日志提供程序：验证超时/失败结论先于日志发布。</summary>
    private sealed class BlockingShutdownFailureLoggerProvider : ILoggerProvider
    {
        private readonly ManualResetEventSlim _release = new(false);

        public TaskCompletionSource FailureLogEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new BlockingLogger(this);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        private sealed class BlockingLogger(BlockingShutdownFailureLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel != LogLevel.Warning || eventId.Id != WpfHostingEventIds.ApplicationShutdownFailed.Id)
                    return;
                if (!formatter(state, exception).Contains("等待在途停机", StringComparison.Ordinal))
                    return;

                owner.FailureLogEntered.TrySetResult();
                owner._release.Wait(TimeSpan.FromSeconds(30));
            }
        }
    }

    [Fact]
    public async Task HandleExitDuringStartup_PublishesUnconfirmedCleanupToGate()
    {
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();

        // 宿主尚未创建：没有可清理对象，启动路径负责清理；门闩立即给出未确认结论。
        WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => null, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(1));

        Assert.True(signal.Requested);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.IsType<TimeoutException>(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_LiveDispatcherUnsettled_WaitsPendingStartupWorkBeforeStopping()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 宿主启动不依赖 Dispatcher：它与 UI 启动分区都必须结束，清理才可与启动并发。
        var hostStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrackStartupWork(hostStart.Task);
        signal.TrackUiStartupWork(uiStartup.Task);

        var exit = Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        Assert.DoesNotContain("stop:module", events);
        Assert.DoesNotContain("container-disposed", events);

        // Exit 只结束等待，不宣布启动已交出清理：宿主启动与 UI 启动任务都结束后才停止/释放。
        hostStart.TrySetResult();
        await Task.Delay(200);
        Assert.DoesNotContain("stop:module", events);

        uiStartup.TrySetResult();
        signal.MarkStartupSettled();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task HandleExitDuringStartup_CleansUpHostWithoutDispatcher()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        signal.MarkStartupSettled();

        // Exit 可能在 Dispatcher 已结束后到达：清理不得依赖启动续体或任何消息泵。
        WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_LiveDispatcherUnsettled_WaitsUiStartupBeforeStopping()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // UI 启动任务（Shell 创建）仍在途：Exit 只是阻塞 Dispatcher 线程，
        // 同步等待会泵消息推进 UI 续体，清理必须等它结束后才停止与释放。
        var uiStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrackUiStartupWork(uiStartup.Task);
        signal.MarkStartupSettled();

        var exit = Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        Assert.DoesNotContain("stop:module", events);
        Assert.DoesNotContain("container-disposed", events);

        uiStartup.TrySetResult();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);

        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_DroppedContinuation_StillCleansUpHost()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        // 启动任务在线程池上完成，与 UI 续体是否被丢弃无关。
        var startupWork = host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        signal.TrackStartupWork(startupWork);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        // Dispatcher 已结束：启动续体被丢弃，StartupSettled 永远不会发布。
        await dispatcherHost.DisposeAsync();

        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(10)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 以「tracked 启动任务结束 + Dispatcher 已结束」为证据继续清理，而不是无限等待 UI 信号。
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_OrphanedStartupTask_StillCleansUpHost()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 模拟异步 ShellFactory 的续体被 Dispatcher 丢弃：它等待的任务永远不会完成。
        signal.TrackUiStartupWork(new TaskCompletionSource().Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(10)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 孤儿任务依赖已结束的 Dispatcher，永远不会完成；
        // 宽限期过后清理不得继续悬挂。
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_ShortExitBudget_CapsUiStartupGrace()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 孤儿 UI 启动任务：续体被 Dispatcher 拆除丢弃，永远不会完成。
        signal.TrackUiStartupWork(new TaskCompletionSource().Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        // 退出额度短于默认宽限期：宽限必须按额度收缩，剩余额度留给停止与释放，
        // 否则清理会把仅有的退出时间全部花在等待孤儿任务上。
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromMilliseconds(300)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
        Assert.True(
            elapsed < TimeSpan.FromMilliseconds(800),
            $"短退出额度下的清理等待了 {elapsed}，宽限未按退出额度收缩。");
    }

    [Fact]
    public async Task HandleExitDuringStartup_OneSecondBudget_StillStartsStopAndDispose()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        signal.TrackUiStartupWork(new TaskCompletionSource().Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        // 预算恰好等于默认宽限：宽限必须收缩到预算的一半。否则 ProcessExit 兜底与宽限等长，
        // 加上轮询延迟，停止与释放可能在进程退出前根本没有开始。
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(1)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
        Assert.True(
            elapsed < TimeSpan.FromMilliseconds(900),
            $"1 秒退出预算下的清理等待了 {elapsed}，宽限未收缩到预算的一半。");
    }

    [Fact]
    public async Task HandleExitDuringStartup_UiBackgroundPhaseInFlight_NotDisposedUntilItCompletes()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // Shell 工厂的后台阶段仍在运行：Dispatcher 结束不代表它不再访问宿主，
        // 宽限期内必须等它自然结束，不能并发放置容器。
        var uiPhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrackUiStartupWork(uiPhase.Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        var exit = Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(5)));
        await Task.Delay(200);
        Assert.DoesNotContain("stop:module", events);
        Assert.DoesNotContain("container-disposed", events);

        uiPhase.TrySetResult();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task HandleExitDuringStartup_PendingHostStart_NotStoppedUntilItCompletes()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 宿主启动在线程池执行、不依赖 Dispatcher：Dispatcher 结束后它可能仍有后台阶段在访问服务。
        // 宽限期内清理必须继续等它，不能把「Dispatcher 已结束」当成「启动已结束」。
        var hostStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrackStartupWork(hostStart.Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        var exit = Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        Assert.DoesNotContain("stop:module", events);
        Assert.DoesNotContain("container-disposed", events);

        hostStart.TrySetResult();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task HandleExitDuringStartup_UnfinishableHostStart_AbandonedAfterGraceSoCleanupStillRuns()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 启动服务显式派发到 UI 并等待已丢失的续体：登记为「不依赖 Dispatcher」的任务
        // 实际仍依赖 Dispatcher，永远不会结束。
        signal.TrackStartupWork(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        // 宽限期（预算的一半）过后必须放弃孤儿启动工作并真正停止/释放宿主：
        // 否则 Exit 与 ProcessExit 先后耗尽退出预算，清理一次也不会开始。
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, dispatcher, TimeSpan.FromMilliseconds(800)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
        Assert.True(
            elapsed < TimeSpan.FromMilliseconds(1600),
            $"孤儿宿主启动任务下的清理等待了 {elapsed}，宽限期后仍未放弃启动工作。");
    }

    [Fact]
    public async Task HandleExitDuringStartup_BlockingCancellationCallback_DoesNotDelayCleanup()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        // 启动服务可以在启动令牌上登记同步阻塞的取消回调（例如等待只有 StopAsync
        // 才会发出的信号）。清理不得同步等待这些回调，否则 Stop/Dispose 根本不会开始。
        using var callbackRelease = new ManualResetEventSlim();
        using var callbackEntered = new ManualResetEventSlim();
        signal.StartupCancellationToken.Register(() =>
        {
            callbackEntered.Set();
            callbackRelease.Wait(TimeSpan.FromSeconds(30));
        });
        signal.TrackStartupWork(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);

        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        try
        {
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
                gate, signal, () => host, dispatcher, TimeSpan.FromMilliseconds(800)))
                .WaitAsync(TimeSpan.FromSeconds(10));
            await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)), "取消回调没有被触发。");
            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
            Assert.True(
                elapsed < TimeSpan.FromMilliseconds(1600),
                $"阻塞的取消回调拖住了清理，耗时 {elapsed}。");
        }
        finally
        {
            callbackRelease.Set();
        }
    }

    [Fact]
    public async Task StartupGate_ExitFallbackClaim_RejectsLaterCoordinatorRegistration()
    {
        await Sta.RunAsync(async () =>
        {
            var host = BuildHost([]);
            var gate = new ApplicationStartupGate();
            // 退出兜底先认领清理：启动路径此后不得发布协调器，
            // 否则退出后的 ShutdownAsync 会绕开门闩已发布的结论。
            Assert.True(gate.TryClaimExitFallback());
            Assert.False(gate.TryRegister(CreateCoordinator(host)));

            gate.FailWithoutCoordinator(null);
            var (registered, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(registered);
            Assert.Null(cleanupFailure);
            await ((IAsyncDisposable)host).DisposeAsync();
        });
    }

    [Fact]
    public async Task StartupGate_CoordinatorRegistration_RejectsExitFallbackClaim()
    {
        await Sta.RunAsync(async () =>
        {
            var host = BuildHost([]);
            var gate = new ApplicationStartupGate();
            var coordinator = CreateCoordinator(host);
            Assert.True(gate.TryRegister(coordinator));
            // 协调器已认领：退出兜底不得再启动第二个清理。
            Assert.False(gate.TryClaimExitFallback());

            var (registered, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(coordinator, registered);
            Assert.Null(cleanupFailure);
            await ((IAsyncDisposable)host).DisposeAsync();
        });
    }

    [Fact]
    public async Task StartupGate_PublishedConclusion_RejectsCoordinatorRegistration()
    {
        await Sta.RunAsync(async () =>
        {
            var host = BuildHost([]);
            var gate = new ApplicationStartupGate();
            gate.FailWithoutCoordinator(new TimeoutException("启动尚未完成。"));

            // 结论已发布（例如宿主尚未创建时的退出请求）：注册不得把「已失败」的门闩
            // 改写成「已移交清理」。
            Assert.False(gate.TryRegister(CreateCoordinator(host)));
            var (registered, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(registered);
            Assert.IsType<TimeoutException>(cleanupFailure);
            await ((IAsyncDisposable)host).DisposeAsync();
        });
    }

    [Fact]
    public async Task RunAsyncCore_ExitRequestedWhileCreatingCoordinator_CleansUpOnceWithoutPublishingCoordinator()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var signal = new WpfApplicationLifecycle.StartupExitSignal();
            var exitCodes = new List<int>();
            var fired = 0;
            var provider = new CoordinatorCreationLoggerProvider(category =>
            {
                // 协调器发布前解析日志：自定义日志工厂在这里泵消息并重入退出请求。
                if (!string.Equals(category, typeof(WpfApplicationLifecycle).FullName, StringComparison.Ordinal))
                    return;
                if (Interlocked.Exchange(ref fired, 1) != 0)
                    return;
                signal.MarkRequested();
            });
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: provider),
                ShellFactory = _ => Task.FromResult<Window>(CreateShell()),
                ShowFailureDialogs = false,
                ShutdownAction = exitCodes.Add,
            };

            await WpfApplicationLifecycle.RunAsyncCore(Application.Current, options, signal)
                .WaitAsync(TimeSpan.FromSeconds(10));

            // 退出请求优先于协调器发布：不得发布协调器（否则退出兜底与协调器会并发清理），
            // 宿主只能停止与释放一次，且退出请求不进入启动失败提示通道。
            Assert.True(signal.Requested);
            Assert.Empty(exitCodes);
            Assert.Null(WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current));
            Assert.Equal(1, events.Count(static item => item == "stop:module"));
            Assert.Equal(1, events.Count(static item => item == "container-disposed"));
        });
    }

    [Fact]
    public async Task HandleExitDuringStartup_CapturedStartupContext_WaitsForCleanupInsteadOfReturningEarly()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        var hostStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrackStartupWork(hostStart.Task);
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();

        var exit = Task.Run(() =>
        {
            // WPF 会把 Shutdown() 排入 Dispatcher 并恢复入队时的执行上下文：
            // 排队派发的退出回调带着 StartupActive=true 到达，但它不在启动调用栈上。
            // 不能据此立即返回——必须在额度内等待清理，否则进程会在停止与释放之前退出。
            WpfApplicationLifecycle.StartupActive.Value = true;
            try
            {
                WpfApplicationLifecycle.HandleExitDuringStartup(
                    gate, signal, () => host, dispatcher, TimeSpan.FromSeconds(10));
            }
            finally
            {
                WpfApplicationLifecycle.StartupActive.Value = false;
            }
        });

        await Task.Delay(200);
        // 启动工作未结束前退出不得返回，清理也不得与启动并发。
        Assert.False(exit.IsCompleted);
        Assert.DoesNotContain("container-disposed", events);

        hostStart.TrySetResult();
        signal.MarkStartupSettled();

        await exit.WaitAsync(TimeSpan.FromSeconds(10));
        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
    }

    [Fact]
    public async Task HandleExitDuringStartup_HugeBudget_ClampsSynchronousWait()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        signal.MarkStartupSettled();

        // 配置允许 ForceExitTimeout 超过 Task.Wait(TimeSpan) 的 int.MaxValue 毫秒上限；
        // 启动期退出必须自行截断，不能把配置值直接当同步等待上限抛出越界异常。
        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, Dispatcher.CurrentDispatcher, TimeSpan.FromDays(30)))
            .WaitAsync(TimeSpan.FromSeconds(10));

        var (coordinator, cleanupFailure) = await gate.Registration.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(coordinator);
        Assert.Null(cleanupFailure);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task HandleExitDuringStartup_TrackedStartupFaulted_StillCleansUpHost()
    {
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var gate = new ApplicationStartupGate();
        var signal = new WpfApplicationLifecycle.StartupExitSignal();
        signal.MarkStartupSettled();
        // 启动任务以失败结束：清理不得因等待任务抛错而跳过停止与释放。
        signal.TrackStartupWork(Task.FromException(new InvalidOperationException("startup failed")));

        await Task.Run(() => WpfApplicationLifecycle.HandleExitDuringStartup(
            gate, signal, () => host, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(10)))
            .WaitAsync(TimeSpan.FromSeconds(10));

        await signal.CleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_AfterFailedRetrySucceeds_KeepsOriginalFailure()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var host = new FailOnceThenBlockingHost(events);
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(10),
                });

            // 优雅停机成功但释放第一次抛错：首次失败成为已发布结论（Faulted），
            // 等待方统一以强制重试的结论为准（重试阻塞在探针上）。
            var first = coordinator.ShutdownAsync();
            await host.RetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Exit 在重试期间进入并等到重试成功：`_hostDisposed` 已置位，
            // 但重试返回不代表补齐清理，已发布的失败不得被改写成成功。
            var exit = Task.Run(() => coordinator.DisposeHostOnProcessExit());
            await Task.Delay(50);
            host.Release();
            await exit.WaitAsync(TimeSpan.FromSeconds(10));

            var original = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
            Assert.Contains("first-dispose-failure", original.Message, StringComparison.Ordinal);
            var replay = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ShutdownAsync());
            Assert.Contains("first-dispose-failure", replay.Message, StringComparison.Ordinal);
            Assert.Contains("retry-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownAsync_FirstDisposeFailsThenRetryTimesOut_ReplaysOriginalFailure()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var host = new FailOnceThenBlockingHost(events);
            var coordinator = new CoordinatedShutdown(
                NullLogger.Instance, host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            // 首次释放失败（已提交终态）→ 自动强制重试阻塞在探针上 → 重试超时。
            var first = coordinator.ShutdownAsync();
            var original = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
            Assert.Contains("first-dispose-failure", original.Message, StringComparison.Ordinal);

            // 在途等待方与退出后的重放必须看到同一份首次失败，而不是超时。
            var replay = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ShutdownAsync());
            Assert.Contains("first-dispose-failure", replay.Message, StringComparison.Ordinal);

            host.Release();
        });
    }

    [Fact]
    public async Task RunAsync_SecondClose_WaitsForcedReleaseWithinBudget()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new BlockingAsyncDisposalProbe(events);
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, asyncDisposable: probe),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                BeforeHostStopAsync = async () =>
                {
                    await stopGate.Task;
                    throw new InvalidOperationException("Expected teardown failure.");
                },
                ForceExitTimeout = TimeSpan.FromMilliseconds(3000),
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            shell.Close(); // 优雅停机阻塞在 BeforeHostStopAsync
            await Task.Delay(100);
            Assert.True(shell.IsVisible);

            var closed = WaitForClosed(shell);
            shell.Close(); // 二次关闭：启动强制退出计时
            await Task.Delay(100);

            // 优雅停机失败后接管强制释放：释放阻塞在探针上时窗口不得关闭，
            // 剩余额度充足时必须等释放结论，不能把「优雅工作已结束」当作「清理已完成」。
            stopGate.TrySetResult();
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(400);
            Assert.True(shell.IsVisible);
            Assert.DoesNotContain("blocking-disposed", events);

            // 释放完成即关窗，不再等满整个强制退出窗口。
            probe.Release.TrySetResult();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("blocking-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsyncCore_ExitRequestedDuringShellStartup_CleansUpWithoutDialogOrShutdown()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var signal = new WpfApplicationLifecycle.StartupExitSignal();
            var shell = CreateShell();
            var exitCodes = new List<int>();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events),
                ShellFactory = _ =>
                {
                    // 模拟 Shell 创建期间收到退出请求：续体仍被推进，必须放弃发布协调器
                    // 并转入启动失败清理，而不是带着已退出的应用继续启动。
                    signal.MarkRequested();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = exitCodes.Add,
            };

            await WpfApplicationLifecycle.RunAsyncCore(Application.Current, options, signal)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
            // 退出请求本身已在关闭应用：不得再弹失败提示或重复发起退出。
            Assert.Empty(exitCodes);
            Assert.False(shell.IsVisible);
            Assert.Null(WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current));
        });
    }

    [Fact]
    public async Task RunAsyncCore_ExitRequestedInsideHostFactory_DisposesHostWithoutStartingIt()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var signal = new WpfApplicationLifecycle.StartupExitSignal();
            var exitCodes = new List<int>();
            IHost? created = null;
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () =>
                {
                    // 工厂内的嵌套消息循环（例如模态窗口）可能已收到 Exit：此时退出处理器
                    // 看到的宿主仍为 null，只发布了未确认结论、没有登记清理。
                    created = BuildHost(events);
                    signal.MarkRequested();
                    return created;
                },
                ShellFactory = _ => throw new InvalidOperationException("退出请求后不得创建 Shell。"),
                ShowFailureDialogs = false,
                ShutdownAction = exitCodes.Add,
            };

            await WpfApplicationLifecycle.RunAsyncCore(Application.Current, options, signal)
                .WaitAsync(TimeSpan.FromSeconds(10));

            // 退出后宿主不能再启动（启动续体会随 Dispatcher 结束被丢弃），
            // 但必须由线程池上的共享清理任务停止并释放。
            Assert.NotNull(created);
            Assert.DoesNotContain("start:module", events);
            Assert.Contains("container-disposed", events);
            Assert.Empty(exitCodes);
            Assert.Null(WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current));
        });
    }

    [Fact]
    public async Task DispatcherSynchronousWait_ContinuousNormalPriorityWork_ReturnsAtDeadline()
    {
        // 旧实现用 Background 优先级的 DispatcherTimer 结束嵌套帧：Normal 优先级工作
        // 持续重投递时会饿死计时回调，同步等待只能等到 Dispatcher 拆除才返回。
        var measured = new TaskCompletionSource<(bool Completed, TimeSpan Elapsed)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            var localDispatcher = Dispatcher.CurrentDispatcher;
            dispatcher = localDispatcher;

            void KeepNormalPriorityBusy()
            {
                if (localDispatcher.HasShutdownStarted || localDispatcher.HasShutdownFinished)
                    return;
                localDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(KeepNormalPriorityBusy));
            }

            localDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                var neverCompletes = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously).Task;
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    // 立即返回说明期限生效；旧实现会一直等 Dispatcher 拆除才返回。
                    var completed = DispatcherSynchronousWait.Wait(
                        neverCompletes, TimeSpan.FromMilliseconds(200));
                    measured.TrySetResult((completed, stopwatch.Elapsed));
                }
                catch (Exception exception)
                {
                    measured.TrySetException(exception);
                }
            }));

            KeepNormalPriorityBusy();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            var (completed, elapsed) = await measured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(completed);
            Assert.True(
                elapsed < TimeSpan.FromSeconds(3),
                $"同步等待在 Normal 优先级持续占用下 {elapsed} 才返回，未按期限结束。");
        }
        finally
        {
            dispatcher?.InvokeShutdown();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DispatcherSynchronousWait_BlockingUiCallbackOverrunsDeadline_CooperativeBoundIsDocumented()
    {
        // 嵌套消息泵无法抢占已在执行的 UI 回调：期限到达后的停止回调也要排在该回调之后。
        // 已知契约：同步等待是「协作式期限」——单个 UI 回调跨过期限时返回会推迟，
        // 但不会超过该回调本身的时长（回调永不返回则等待同样永不返回）。
        var measured = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            var localDispatcher = Dispatcher.CurrentDispatcher;
            dispatcher = localDispatcher;

            localDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                var neverCompletes = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously).Task;
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    _ = DispatcherSynchronousWait.Wait(neverCompletes, TimeSpan.FromMilliseconds(100));
                    measured.TrySetResult(stopwatch.Elapsed);
                }
                catch (Exception exception)
                {
                    measured.TrySetException(exception);
                }
            }));
            // 排在整个等待之后执行：等待泵消息时它先运行并阻塞 600ms，
            // 期限到期的停止回调只能等它返回。
            localDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Thread.Sleep(600)));
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            var elapsed = await measured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(
                elapsed >= TimeSpan.FromMilliseconds(400),
                $"等待在阻塞回调结束前就返回了（{elapsed}），与协作式期限契约不符。");
            Assert.True(
                elapsed < TimeSpan.FromSeconds(3),
                $"等待耗时 {elapsed}，超出阻塞回调本身的量级。");
        }
        finally
        {
            dispatcher?.InvokeShutdown();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhileExitWaitsAndStopFails_StartsForcedReleaseDespiteBlockingLog()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new BlockingEventLoggerProvider(WpfHostingEventIds.ApplicationShutdownFailed.Id);
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = BuildHost(events, failStop: true, loggerProvider: loggerProvider, stopGate: stopGate);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromSeconds(10),
                });

            // 优雅停机在途时 Exit 进入：它只等待实际工作，不另起释放。
            coordinator.OnShellClosing(null, new CancelEventArgs());
            await Task.Delay(100);
            var exitWait = Task.Run(coordinator.DisposeHostOnProcessExit);

            // 放行停止：StopAsync 失败，失败日志同步阻塞。
            stopGate.TrySetResult();
            await loggerProvider.LogEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 日志仍阻塞时强制释放必须已经启动：Exit 只等待、没有二次关窗时，
            // 否则工作任务结束也不会有人接管，宿主永不释放。
            for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Contains("container-disposed", events);

            loggerProvider.Release();
            await exitWait.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task DisposeHostOnProcessExit_WhileGracefulStopHangs_PublishesReplayableTimeout()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = BuildHost(events, loggerProvider: loggerProvider, stopGate: stopGate);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            // 首次关窗触发优雅停机并停在 StopAsync 上。
            coordinator.OnShellClosing(null, new CancelEventArgs());
            await Task.Delay(100);

            // 退出前已开始等待的调用方。
            var pending = Task.Run(coordinator.ShutdownAsync);

            // Exit 兜底在额度内等不到在途停机：不得静默返回把等待方永久挂起，
            // 也不能另起释放（清理所有权仍在优雅任务上）。
            await Task.Run(() => coordinator.DisposeHostOnProcessExit()).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));

            // 退出的在途停机随后完成：迟到的成功不得改写已发布的超时结论。
            stopGate.TrySetResult();
            for (var attempt = 0; attempt < 200 && !events.Contains("container-disposed"); attempt++)
                await Task.Delay(25);
            Assert.Contains("container-disposed", events);
            await Assert.ThrowsAsync<TimeoutException>(
                () => Task.Run(coordinator.ShutdownAsync).WaitAsync(TimeSpan.FromSeconds(10)));
        });
    }

    [Fact]
    public async Task ExitDuringForcedClose_StopStillRunning_DoesNotTakeOverRelease()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var loggerProvider = new RecordingLoggerProvider();
            var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = BuildHost(events, loggerProvider: loggerProvider,
                asyncDisposable: new EnteringAsyncDisposalProbe(events), stopGate: stopGate);
            await host.StartAsync();
            var coordinator = new CoordinatedShutdown(
                loggerProvider.CreateLogger("test"), host, CreateShell(),
                new WpfApplicationLifecycleOptions
                {
                    HostFactory = () => throw new InvalidOperationException("未使用。"),
                    ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                    ShowFailureDialogs = false,
                    ForceExitTimeout = TimeSpan.FromMilliseconds(300),
                });

            // 首次关窗触发优雅停机并停在 StopAsync 上；二次关窗启动强制退出计时。
            coordinator.OnShellClosing(null, new CancelEventArgs());
            await Task.Delay(100);
            coordinator.OnShellClosing(null, new CancelEventArgs());

            // Exit 兜底此时只能发布超时结论：停止仍在运行，释放所有权尚未移交。
            coordinator.DisposeHostOnProcessExit();
            await Task.Delay(400);

            // 关键断言：StopAsync 尚未结束时任何路径都不得进入宿主释放。
            // 对外结论任务已按超时结束，但它不等于停止结束。
            Assert.DoesNotContain("async-dispose-entered", events);

            stopGate.TrySetResult();
            for (var attempt = 0; attempt < 200 && !events.Contains("async-dispose-entered"); attempt++)
                await Task.Delay(25);
            Assert.Contains("async-dispose-entered", events);
            Assert.Contains("container-disposed", events);

            // 退出后的调用方重放同一份超时结论，不再推进停机。
            await Assert.ThrowsAsync<TimeoutException>(
                () => Task.Run(coordinator.ShutdownAsync).WaitAsync(TimeSpan.FromSeconds(10)));
        });
    }

    [Fact]
    public async Task RunAsync_NullShellFromFactory_CleansUpHostAndShutsDown()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var exitCodes = new List<int>();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events),
                // 外部实现可能违背非空契约：没有窗口就没有关窗处理器，
                // 不能把「对象已构造」当作清理所有权已移交。
                ShellFactory = _ => Task.FromResult<Window>(null!),
                ShowFailureDialogs = false,
                ShutdownAction = exitCodes.Add,
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
            Assert.Equal([-1], exitCodes);
            Assert.Null(WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current));
        });
    }

    [Fact]
    public async Task RunAsync_StartupFailureWithThrowingServices_StillStopsAndDisposesHost()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => new ThrowingServicesHost(BuildHost(events)),
                ShellFactory = _ => throw new InvalidOperationException("Expected shell creation failure."),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            var run = WpfApplicationLifecycle.RunAsync(Application.Current, options);
            var pending = Task.Run(() => WpfApplicationLifecycle.ShutdownAsync(Application.Current));

            await run.WaitAsync(TimeSpan.FromSeconds(10));

            // 取日志器失败不得跳过清理：宿主仍被停止与释放，等待方按「已释放」返回。
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task RunAsync_PostStartupFailureWithThrowingLogger_LeavesCleanupToCoordinator()
    {
        await Sta.RunAsync(async () =>
        {
            var events = new List<string>();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () => BuildHost(events, loggerProvider: new ThrowingLifecycleLoggerProvider()),
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                AfterShellShownAsync = (_, _) => throw new InvalidOperationException("后置初始化失败。"),
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 协调器已发布：后置初始化（含其日志）失败不得让启动失败分支再清理一次宿主，
            // 否则会与关窗/可控退出路径并发停止、释放同一个宿主。
            Assert.DoesNotContain("stop:module", events);
            Assert.DoesNotContain("container-disposed", events);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("stop:module", events);
            Assert.Contains("container-disposed", events);
        });
    }

    [Fact]
    public async Task ShutdownOnDispatcher_AfterDispatcherShutdown_ReplaysConclusionOffThread()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        await dispatcherHost.DisposeAsync();

        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => WpfApplicationLifecycle.RunOnUiDispatcherOrReplayAsync(dispatcher, () =>
        {
            invoked.TrySetResult();
            return Task.CompletedTask;
        })).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(invoked.Task.IsCompleted);

        // 已发布的结论（例如强制关窗的超时）必须原样到达后台调用方，而不是调度取消。
        await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(() =>
            WpfApplicationLifecycle.RunOnUiDispatcherOrReplayAsync(dispatcher, () =>
                Task.FromException(new TimeoutException("已发布的停机结论")))));
    }

    [Fact]
    public async Task ShutdownOnDispatcher_StartedFromUiThread_DispatcherShutdown_StillCompletes()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();

        var shutdownGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? shutdown = null;
        await dispatcher.InvokeAsync(() =>
        {
            // 从 UI 线程发起：CheckAccess() 为真的分支不得捕获 Dispatcher 上下文。
            shutdown = WpfApplicationLifecycle.RunOnUiDispatcherOrReplayAsync(
                dispatcher, () => shutdownGate.Task);
        });

        // 停机完成前 Dispatcher 结束：后台观察到的返回任务仍必须完成。
        await dispatcherHost.DisposeAsync();
        shutdownGate.TrySetResult();

        await shutdown!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ShutdownOnDispatcher_DispatchedThenDispatcherShutdown_StillPublishesResult()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);

        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gracefulStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new CoordinatedShutdown(
            NullLogger.Instance, host, shell,
            new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("未使用。"),
                ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                BeforeHostStopAsync = async () =>
                {
                    gracefulStarted.TrySetResult();
                    // 故障注入：不让测试委托自身依赖 Dispatcher，只验证协调器内部的等待。
                    await stopGate.Task.ConfigureAwait(false);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
                ForceExitTimeout = TimeSpan.FromSeconds(10),
            });

        // 后台调用方把停机派发到 UI：停机已经开始，但共享任务尚未完成。
        var shutdown = Task.Run(() =>
            WpfApplicationLifecycle.RunOnUiDispatcherOrReplayAsync(dispatcher, coordinator.ShutdownAsync));
        await gracefulStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Dispatcher 在等待期间真正结束：协调器内部的续体不得回到 UI 线程，
        // 否则共享任务已完成、后台调用方却永久挂起。
        await dispatcherHost.DisposeAsync();
        stopGate.TrySetResult();

        await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task ForcedDisposeStartedOnDispatcher_DispatcherShutdown_BackupWaiterStillGetsResult()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        var host = new CountingBlockingHost();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        var coordinator = new CoordinatedShutdown(
            NullLogger.Instance, host, shell,
            new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("未使用。"),
                ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                BeforeHostStopAsync = () => throw new InvalidOperationException("Expected teardown failure."),
                ShowFailureDialogs = false,
                ForceExitTimeout = TimeSpan.FromSeconds(5),
            });

        // 首次关闭：优雅阶段立即失败 → Faulted。
        await dispatcher.InvokeAsync(() => coordinator.OnShellClosing(null, new CancelEventArgs()));
        // 二次关闭：在 UI 线程启动强制释放（宿主 Dispose 阻塞在闸门上）。
        await dispatcher.InvokeAsync(() => coordinator.OnShellClosing(null, new CancelEventArgs()));
        await host.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Dispatcher 在强制释放期间真正结束：释放完成的通知不得再依赖 UI 线程。
        await dispatcherHost.DisposeAsync();
        host.Release();

        await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, host.DisposeCount);
    }

    [Fact]
    public async Task ApplicationExitDuringTeardown_DispatcherShutdown_StillStopsAndDisposesHost()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        var coordinator = new CoordinatedShutdown(
            NullLogger.Instance, host, shell,
            new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("未使用。"),
                ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                BeforeHostStopAsync = async () =>
                {
                    events.Add("teardown-start");
                    // 真实应用退出会忽略窗口取消，并在同步阻塞的 Exit 回调中等待清理：
                    // 若收尾在 UI 线程启动，这个续体永远不会被推进。
                    await Task.Yield();
                    events.Add("teardown-end");
                },
                ShowFailureDialogs = false,
                ForceExitTimeout = TimeSpan.FromSeconds(2),
            });

        // 用户关闭窗口 → 优雅停机；业务收尾挂起在 Task.Yield。
        await dispatcher.InvokeAsync(() => coordinator.OnShellClosing(null, new CancelEventArgs()));
        await WaitForEventAsync(events, "teardown-start");

        // 模拟不可取消的应用退出：Exit 兜底在 Dispatcher 线程上同步等待清理，
        // 随后 Dispatcher 结束，排队的 UI 续体被丢弃。
        await dispatcher.InvokeAsync(() => coordinator.DisposeHostOnProcessExit());
        await dispatcherHost.DisposeAsync();

        // 收尾与释放已在线程池完成，不依赖已结束的 Dispatcher。
        Assert.Contains("teardown-end", events);
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
    }

    [Fact]
    public async Task OnShellClosing_UiAffineTeardownMarshaledToDispatcher_RunsOnUiThreadThenStopsHost()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        await dispatcher.InvokeAsync(() => shell.Show());
        var coordinator = new CoordinatedShutdown(
            NullLogger.Instance, host, shell,
            new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("未使用。"),
                ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                // 消费者形态：业务收尾在线程池执行，UI 亲和的卸载经 Dispatcher 调度
                // （legacy 插件要求在其视图所属 Dispatcher 上卸载）。
                BeforeHostStopAsync = async () =>
                {
                    events.Add("teardown-start");
                    var pluginDispatcher = shell.Dispatcher;
                    if (pluginDispatcher.HasShutdownStarted || pluginDispatcher.HasShutdownFinished)
                        return;

                    await dispatcher.InvokeAsync(() =>
                    {
                        events.Add(dispatcher.CheckAccess() ? "teardown-on-dispatcher" : "teardown-off-dispatcher");
                    }).Task;
                    events.Add("teardown-end");
                },
                ShowFailureDialogs = false,
                ForceExitTimeout = TimeSpan.FromSeconds(5),
            });

        var closed = WaitForClosed(shell);
        await dispatcher.InvokeAsync(() => coordinator.OnShellClosing(null, new CancelEventArgs()));
        await closed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("teardown-on-dispatcher", events);
        Assert.Contains("teardown-end", events);
        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        await dispatcherHost.DisposeAsync();
    }

    [Fact]
    public async Task TeardownStuckOnDroppedDispatcherContinuation_StillStopsAndDisposesHost()
    {
        var dispatcherHost = new WpfDispatcherTestHost();
        var dispatcher = await dispatcherHost.GetDispatcherAsync();
        var events = new List<string>();
        var host = BuildHost(events);
        await host.StartAsync();
        var shell = await dispatcher.InvokeAsync(CreateShell);
        var coordinator = new CoordinatedShutdown(
            NullLogger.Instance, host, shell,
            new WpfApplicationLifecycleOptions
            {
                HostFactory = () => throw new InvalidOperationException("未使用。"),
                ShellFactory = _ => throw new InvalidOperationException("未使用。"),
                BeforeHostStopAsync = async () =>
                {
                    events.Add("teardown-enter");
                    // 模拟收尾挂起在排回已拆除 Dispatcher 的续体上：该任务永远不会结束。
                    await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
                    events.Add("teardown-exit");
                },
                ShowFailureDialogs = false,
                ForceExitTimeout = TimeSpan.FromSeconds(2),
            });

        await dispatcher.InvokeAsync(() => coordinator.OnShellClosing(null, new CancelEventArgs()));
        await WaitForEventAsync(events, "teardown-enter");

        // Dispatcher 拆除后收尾的 UI 续体不会再执行：停机管线不得被永久挂在这里，
        // 必须继续停止并释放宿主；收尾异常仍被观察。
        await dispatcherHost.DisposeAsync();

        for (var attempt = 0; attempt < 400 && !events.Contains("container-disposed"); attempt++)
            await Task.Delay(25);

        Assert.Contains("stop:module", events);
        Assert.Contains("container-disposed", events);
        Assert.DoesNotContain("teardown-exit", events);
    }

    [Fact]
    public async Task RunAsync_HostStart_DoesNotCaptureUiSynchronizationContext()
    {
        await Sta.RunAsync(async () =>
        {
            var capture = new SynchronizationContextCapture();
            var shell = CreateShell();
            var options = new WpfApplicationLifecycleOptions
            {
                HostFactory = () =>
                {
                    var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
                    builder.Logging.ClearProviders();
                    builder.Services.AddSingleton(capture);
                    builder.Services.AddHostedService<SynchronizationContextRecordingService>();
                    builder.AddModularHosting();
                    return builder.BuildModularHost();
                },
                ShellFactory = _ =>
                {
                    shell.Show();
                    return Task.FromResult<Window>(shell);
                },
                ShowFailureDialogs = false,
                ShutdownAction = _ => { },
            };

            await WpfApplicationLifecycle.RunAsync(Application.Current, options);

            // 宿主启动已经在线程池执行：启动续体不得捕获 UI 上下文，
            // 否则真实应用退出会把它永远留在已停止的 Dispatcher 上。
            Assert.Null(capture.Context);

            var closed = WaitForClosed(shell);
            shell.Close();
            await closed.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    private static Window CreateShell() => new()
    {
        Width = 120,
        Height = 80,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -2000,
        Top = -2000,
    };

    private static Task WaitForClosed(Window window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        return closed.Task;
    }

    private static async Task WaitForLogAsync(RecordingLoggerProvider loggerProvider, EventId eventId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (loggerProvider.Entries.Any(entry => entry.EventId.Id == eventId.Id))
                return;
            await Task.Delay(25);
        }

        throw new TimeoutException($"未在超时前观察到日志事件 {eventId.Name}。");
    }

    private static async Task WaitForEventAsync(List<string> events, string name)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (events.Contains(name))
                return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"未在超时前观察到事件 {name}。");
    }

    private static IHost BuildHost(
        List<string> events,
        bool failStop = false,
        ILoggerProvider? loggerProvider = null,
        IAsyncDisposable? asyncDisposable = null,
        TaskCompletionSource? stopGate = null,
        bool syncBlockingStop = false)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        if (loggerProvider is not null)
            builder.Logging.AddProvider(loggerProvider);
        builder.Services.AddSingleton(_ => new ContainerDisposalProbe(events));
        if (asyncDisposable is not null)
            builder.Services.AddSingleton<IAsyncDisposable>(_ => asyncDisposable);
        builder.AddModularHosting().AddModule(new RecorderModule(events, failStop, stopGate, syncBlockingStop));
        var host = builder.BuildModularHost();
        // 立刻实例化探针，让容器 Dispose 时能观察到。
        _ = host.Services.GetRequiredService<ContainerDisposalProbe>();
        if (asyncDisposable is not null)
            _ = host.Services.GetRequiredService<IAsyncDisposable>();
        return host;
    }

    private static CoordinatedShutdown CreateCoordinator(IHost host)
        => new(NullLogger.Instance, host, CreateShell(), new WpfApplicationLifecycleOptions
        {
            HostFactory = () => throw new InvalidOperationException("未使用。"),
            ShellFactory = _ => throw new InvalidOperationException("未使用。"),
            ShowFailureDialogs = false,
        });

    /// <summary>在日志类别创建时运行注入回调：模拟自定义日志工厂泵消息并重入退出请求。</summary>
    private sealed class CoordinatorCreationLoggerProvider(Action<string> onCreateLogger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
        {
            onCreateLogger(categoryName);
            return NullLogger.Instance;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>释放必须投递回 Dispatcher 才能完成：同步阻塞 UI 线程的路径会死锁。</summary>
    private sealed class DispatcherAffineAsyncDisposalProbe(List<string> events) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
            => await Application.Current.Dispatcher.InvokeAsync(() => events.Add("dispatcher-disposed"));
    }

    private sealed class SynchronizationContextCapture
    {
        public SynchronizationContext? Context { get; set; }
    }

    /// <summary>记录宿主启动时所在的同步上下文：UI 线程启动会捕获 DispatcherSynchronizationContext。</summary>
    private sealed class SynchronizationContextRecordingService(SynchronizationContextCapture capture) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            capture.Context = SynchronizationContext.Current;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>释放回调内经 Dispatcher 请求关闭 Shell：保留执行上下文，可被识别为清理重入。</summary>
    private sealed class DispatcherClosingAsyncDisposalProbe(List<string> events, Window shell) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                events.Add("probe-close");
                shell.Close();
            });
            events.Add("probe-disposed");
        }
    }

    private sealed class BlockingAsyncDisposalProbe(List<string> events) : IAsyncDisposable
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Entered.TrySetResult();
            await Release.Task;
            events.Add("blocking-disposed");
        }
    }

    /// <summary>首次释放抛错、重试阻塞后成功：验证首次失败结论不被重试结果改写。</summary>
    private sealed class FailOnceThenBlockingHost(List<string> events) : IHost, IAsyncDisposable
    {
        private int _attempts;

        public TaskCompletionSource RetryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IServiceProvider Services { get; } = new EmptyServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref _attempts) == 1)
                return ValueTask.FromException(new InvalidOperationException("first-dispose-failure"));

            RetryEntered.TrySetResult();
            return new ValueTask(WaitAndRecordAsync());
        }

        public void Release() => _release.TrySetResult();

        private async Task WaitAndRecordAsync()
        {
            await _release.Task;
            events.Add("retry-disposed");
        }

        private sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }

    /// <summary>在进入释放时立即记录：用于断言在途 StopAsync 未结束时不得进入宿主释放。</summary>
    private sealed class EnteringAsyncDisposalProbe(List<string> events) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            events.Add("async-dispose-entered");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>在首次挂起前同步阻塞：模拟 Generic Host 内联执行同步服务 Dispose 的行为。</summary>
    private sealed class SyncBlockingAsyncDisposalProbe(List<string> events) : IAsyncDisposable
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            Release.Task.GetAwaiter().GetResult();
            events.Add("sync-blocking-disposed");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingAsyncDisposalProbe : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
            => ValueTask.FromException(new InvalidOperationException("Expected async dispose failure."));
    }

    /// <summary>释放回调内重入 ShutdownAsync：直接释放路径必须识别为「等待自身」并立即失败。</summary>
    private sealed class ReentrantShutdownDisposalProbe(List<string> events) : IAsyncDisposable
    {
        public CoordinatedShutdown? Coordinator { get; set; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Coordinator!.ShutdownAsync();
                events.Add("reentry-completed");
            }
            catch (InvalidOperationException)
            {
                events.Add("reentry-rejected");
            }
        }
    }

    /// <summary>仅生命周期类别的日志抛异常：验证日志失败不得跳过启动失败清理。</summary>
    private sealed class ThrowingLifecycleLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
            => categoryName.Contains(nameof(WpfApplicationLifecycle), StringComparison.Ordinal)
                ? new ThrowingLogger()
                : NullLogger.Instance;

        public void Dispose() { }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => throw new InvalidOperationException("Expected lifecycle logger failure.");
        }
    }

    /// <summary>同步 Dispose 在首次挂起前阻塞：强制退出必须把它移出 UI 线程。</summary>
    private sealed class BlockingSyncHost : IHost, IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IServiceProvider Services { get; } = new EmptyServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() => _release.Task.GetAwaiter().GetResult();

        public void Release() => _release.TrySetResult();

        private sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }

    /// <summary>同步释放阻塞并可计数：验证多个入口共享同一次宿主释放。</summary>
    private sealed class CountingBlockingHost : IHost, IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;

        public TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IServiceProvider Services { get; } = new EmptyServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            DisposeStarted.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
        }

        public void Release() => _release.TrySetResult();

        private sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }

    /// <summary>获取宿主服务（含日志工厂）即抛异常：验证启动失败清理不依赖日志解析成功。</summary>
    private sealed class ThrowingServicesHost(IHost inner) : IHost, IAsyncDisposable
    {
        public IServiceProvider Services
            => throw new InvalidOperationException("Expected logger resolution failure.");

        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken = default) => inner.StopAsync(cancellationToken);

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync()
            => inner is IAsyncDisposable asyncDisposable ? asyncDisposable.DisposeAsync() : ValueTask.CompletedTask;
    }

    /// <summary>首次异步释放抛错、再次成功：失败不得被当作已释放，强制路径必须重试。</summary>
    private sealed class FlakyAsyncHost : IHost, IAsyncDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IServiceProvider Services { get; } = new EmptyServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync()
            => Interlocked.Increment(ref _disposeCount) == 1
                ? ValueTask.FromException(new InvalidOperationException("Expected first dispose failure."))
                : ValueTask.CompletedTask;

        private sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }

    private sealed class RecorderModule(
        List<string> events, bool failStop, TaskCompletionSource? stopGate = null, bool syncBlockingStop = false)
        : IModule, IAsyncModuleLifecycle
    {
        public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
        }

        public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            events.Add("start:module");
            return Task.CompletedTask;
        }

        public async Task StopAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            if (stopGate is not null)
            {
                // 同步阻塞在返回任务之前：模拟 StopAsync 在调用线程上挂住。
                if (syncBlockingStop)
                    stopGate.Task.GetAwaiter().GetResult();
                else
                    await stopGate.Task;
            }

            if (failStop)
                throw new InvalidOperationException("Expected stop failure.");
            events.Add("stop:module");
        }
    }

    private sealed class ContainerDisposalProbe(List<string> events) : IDisposable
    {
        public void Dispose() => events.Add("container-disposed");
    }
}
