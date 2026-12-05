using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WhiteBoard.Contracts.Plugin;
using WhiteBoard.Legacy.Compatibility.Internal;
using Xunit;

namespace WhiteBoard.Legacy.Compatibility.Tests;

public sealed class LegacyWhiteboardPluginHostTests
{
    [Theory]
    [InlineData("relative-plugin.dll")]
    [InlineData("C:\\plugins\\not-a-dll.txt")]
    public async Task LoadAsync_WithInvalidAssemblyPath_RejectsInputBeforeLoading(string assemblyPath)
    {
        await Sta.RunAsync(async () =>
        {
            await using var host = new LegacyWhiteboardPluginHost();
            var pluginHost = new ContentControl();

            await Assert.ThrowsAsync<ArgumentException>(() => host.LoadAsync(
                assemblyPath,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance));

            Assert.False(host.IsLoaded);
            Assert.Null(pluginHost.Content);
        });
    }

    [Fact]
    public async Task LoadAsync_WithMissingAssemblyPath_LeavesHostEmpty()
    {
        await Sta.RunAsync(async () =>
        {
            await using var host = new LegacyWhiteboardPluginHost();
            var pluginHost = new ContentControl();
            var missingPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");

            await Assert.ThrowsAsync<FileNotFoundException>(() => host.LoadAsync(
                missingPath,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance));

            Assert.False(host.IsLoaded);
            Assert.Null(pluginHost.Content);
        });
    }

    [Fact]
    public async Task LoadAsync_WithAssemblyWithoutPluginType_CleansUpAndAllowsRetry()
    {
        await Sta.RunAsync(async () =>
        {
            await using var host = new LegacyWhiteboardPluginHost();
            var pluginHost = new ContentControl();
            var assemblyWithoutPlugin = typeof(LegacyWhiteboardPluginHost).Assembly.Location;

            await Assert.ThrowsAsync<InvalidOperationException>(() => host.LoadAsync(
                assemblyWithoutPlugin,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance));
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.LoadAsync(
                assemblyWithoutPlugin,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance));

            Assert.False(host.IsLoaded);
            Assert.Null(pluginHost.Content);
        });
    }

    [Fact]
    public async Task LoadAsync_WithOccupiedPluginHost_RejectsWithoutReplacingExistingContent()
    {
        await Sta.RunAsync(async () =>
        {
            await using var host = new LegacyWhiteboardPluginHost();
            var existingContent = new Border();
            var pluginHost = new ContentControl { Content = existingContent };
            var assemblyWithoutPlugin = typeof(LegacyWhiteboardPluginHost).Assembly.Location;

            await Assert.ThrowsAsync<InvalidOperationException>(() => host.LoadAsync(
                assemblyWithoutPlugin,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance));

            Assert.False(host.IsLoaded);
            Assert.Same(existingContent, pluginHost.Content);
        });
    }

    [Fact]
    public async Task LoadAsync_FromNonOwningDispatcher_RejectsVisualLifecycleWork()
    {
        await Sta.RunAsync(async () =>
        {
            await using var host = new LegacyWhiteboardPluginHost();
            var pluginHost = new ContentControl();
            var assemblyWithoutPlugin = typeof(LegacyWhiteboardPluginHost).Assembly.Location;

            var exception = await Record.ExceptionAsync(() => Task.Run(() => host.LoadAsync(
                assemblyWithoutPlugin,
                pluginHost,
                NoopPluginMessageBus.Instance,
                NoopHostCapabilities.Instance)));

            Assert.IsType<InvalidOperationException>(exception);
            Assert.False(host.IsLoaded);
            Assert.Null(pluginHost.Content);
        });
    }
    [Theory]
    [InlineData("Initialize")]
    [InlineData("Create")]
    [InlineData("Start")]
    public async Task LoadAsync_WhenLifecycleStageFails_CleansUpAndReturnsASafeError(string failureStage)
    {
        await UseLifecycleFixtureAsync(failureStage, async eventLogPath =>
        {
            await Sta.RunAsync(async () =>
            {
                await using var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance));

                Assert.DoesNotContain(failureStage, exception.Message);
                Assert.False(host.IsLoaded);
                Assert.Null(pluginHost.Content);
                Assert.Equal(GetExpectedLoadFailureEvents(failureStage), ReadLifecycleEvents(eventLogPath));
            });
        });
    }

    [Theory]
    [InlineData(LifecycleFixturePlugin.CreateFailureSyncStopStage)]
    [InlineData(LifecycleFixturePlugin.CreateFailureFaultedStopStage)]
    public async Task LoadAsync_WhenRollbackStopFails_StillReleasesPlugin(string failureStage)
    {
        await UseLifecycleFixtureAsync(failureStage, async eventLogPath =>
        {
            await Sta.RunAsync(async () =>
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance));

                Assert.DoesNotContain(failureStage, exception.Message);
                Assert.False(host.IsLoaded);
                Assert.Null(pluginHost.Content);
                // 停止失败已经结束（没有在途任务），回滚必须继续释放插件；
                // 只有「已派发但无法确认完成」才允许跳过释放。
                Assert.Equal(
                    ["initialize", "create", "stop", "plugin-dispose"],
                    ReadLifecycleEvents(eventLogPath));

                // 回滚发现的清理失败会作为结论重放；具体失败（这里是停止异常）
                // 只作为内部异常附加，对外消息保持通用。
                var replay = await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await host.DisposeAsync());
                var aggregate = Assert.IsType<AggregateException>(replay.InnerException);
                Assert.Contains(
                    aggregate.Flatten().InnerExceptions,
                    static error => error.Message.Contains("at Stop", StringComparison.Ordinal));
            });
        });
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("Detach")]
    [InlineData("ViewDispose")]
    [InlineData("PluginDispose")]
    public async Task UnloadAsync_WhenCleanupStageFails_ContinuesCleanupAndAllowsRetry(string failureStage)
    {
        await UseLifecycleFixtureAsync(null, async eventLogPath =>
        {
            await Sta.RunAsync(async () =>
            {
                await using var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();
                await host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance);

                Environment.SetEnvironmentVariable(
                    LifecycleFixturePlugin.FailureStageEnvironmentVariable,
                    failureStage);
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(host.UnloadAsync);

                Assert.DoesNotContain(failureStage, exception.Message);
                Assert.False(host.IsLoaded);
                Assert.Null(pluginHost.Content);
                Assert.Equal(
                    GetExpectedUnloadFailureEvents(failureStage),
                    ReadLifecycleEvents(eventLogPath).Skip(3));

                Environment.SetEnvironmentVariable(
                    LifecycleFixturePlugin.FailureStageEnvironmentVariable,
                    null);
                await host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance);
                await host.UnloadAsync();
            });
        });
    }

    [Fact]
    public async Task DisposeAsync_WhileLoadedOnLiveDispatcher_RequiresUnloadFirst()
    {
        await UseLifecycleFixtureAsync(null, async _ =>
        {
            await Sta.RunAsync(async () =>
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();
                await host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance);

                // 所属 Dispatcher 可派发且当前就在该线程上时仍要求先卸载：
                // 尽力卸载只覆盖其它线程与已无法派发的退出路径。
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.DisposeAsync());
                Assert.True(host.IsLoaded);

                await host.UnloadAsync();
                await host.DisposeAsync();
                Assert.False(host.IsLoaded);
            });
        });
    }

    [Fact]
    public async Task DisposeAsync_FromNonOwningThread_MarshalsViewCleanupToDispatcher()
    {
        await UseLifecycleFixtureAsync(null, async eventLogPath =>
        {
            await Sta.RunAsync(async () =>
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();
                await host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance);

                // 退出兜底可能来自后台线程：Content 的读取与修改、以及视图句柄的
                // Detach/Dispose（真实 legacy 句柄会修改 WPF 控件）都必须派发回控件所属 Dispatcher，
                // 非 UI 清理不得因无法直接访问控件而被跳过。
                await Task.Run(async () => await host.DisposeAsync());

                Assert.False(host.IsLoaded);
                Assert.Null(pluginHost.Content);
                Assert.Equal(
                    ["stop", "detach", "view-dispose", "plugin-dispose"],
                    ReadLifecycleEvents(eventLogPath).Skip(3));
            });
        });
    }

    [Fact]
    public async Task UnloadAsync_WhenDispatcherTornDownWhileStopPending_ReleasesGateAndReplaysCleanupFailure()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.PendingStopStage, async eventLogPath =>
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                // WPF 控件必须在自身 Dispatcher 线程上创建。
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());
                await dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(10));

                // 卸载在 UI 线程开始并停在不完成的停止阶段，随后 Dispatcher 拆除：
                // 旧实现里清理续体随拆除被丢弃，门闩永不释放，后续释放与 DI 服务会一起挂死。
                var unload = dispatcher.InvokeAsync(() => host.UnloadAsync()).Task.Unwrap();
                await WaitForLifecycleEventAsync(eventLogPath, "stop");
                dispatcher.InvokeShutdown();

                var unloadFailure = await Record.ExceptionAsync(
                    () => unload.WaitAsync(TimeSpan.FromSeconds(10)));
                var cleanupFailure = Assert.IsType<InvalidOperationException>(unloadFailure);
                Assert.Contains("卸载失败", cleanupFailure.Message);
                Assert.False(host.IsLoaded);

                // 门闩已释放、状态已清空：释放路径不得再挂起；但清理未确认不能报告成功，
                // 必须重放同一结论。
                var disposeFailure = await Record.ExceptionAsync(
                    () => Task.Run(async () => await host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Same(cleanupFailure, disposeFailure);
            }
            finally
            {
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_WhileQueuedUnloadHoldsGate_WaitsForRunningCleanup()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.GatedStopStage, async eventLogPath =>
        {
            ResetGatedStop(eventLogPath);
            try
            {
                await Sta.RunAsync(async () =>
                {
                    await using var host = new LegacyWhiteboardPluginHost();
                    var pluginHost = new ContentControl();

                    await host.LoadAsync(
                        typeof(LifecycleFixturePlugin).Assembly.Location,
                        pluginHost,
                        NoopPluginMessageBus.Instance,
                        NoopHostCapabilities.Instance);

                    // 卸载持有门闩且停止被挂在可控门闩上；排队的释放必须等待卸载完成，
                    // 不能因为「没有进行中的加载」以外的任何信号放弃并绕过仍在运行的清理。
                    var unload = host.UnloadAsync();
                    await WaitForLifecycleEventAsync(eventLogPath, "stop");
                    var dispose = Task.Run(async () => await host.DisposeAsync());
                    await Task.Delay(TimeSpan.FromMilliseconds(300));
                    Assert.False(dispose.IsCompleted);

                    ReleaseGatedStop(eventLogPath);
                    await unload;
                    await dispose.WaitAsync(TimeSpan.FromSeconds(10));

                    var events = ReadLifecycleEvents(eventLogPath);
                    Assert.Equal(1, events.Count(static item => item == "stop"));
                    Assert.Equal(1, events.Count(static item => item == "plugin-dispose"));
                });
            }
            finally
            {
                ReleaseGatedStop(eventLogPath);
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_WhenDispatcherTornDownWhileStopBlocksSynchronously_BoundsCleanupWait()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.BlockingStopStage, async eventLogPath =>
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());
                await dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(10));
                dispatcher.InvokeShutdown();

                // 停止在返回 Task 前同步阻塞超过有界等待上限：上限必须覆盖同步阶段，
                // 超时后记为清理失败并跳过插件释放，而不是等插件自己返回后才收尾。
                var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                var failure = await Record.ExceptionAsync(
                    () => Task.Run(async () => await host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);

                Assert.IsType<InvalidOperationException>(failure);
                Assert.True(
                    elapsed < LifecycleFixturePlugin.BlockingStopDelay - TimeSpan.FromSeconds(1),
                    $"清理等待 {elapsed} 未被有界上限截断。");
                Assert.DoesNotContain("plugin-dispose", ReadLifecycleEvents(eventLogPath));
            }
            finally
            {
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Fact]
    public async Task UnloadAsync_DuringPendingLoad_CompletesCleanupOnOwningDispatcher()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.PendingStartStage, async eventLogPath =>
        {
            await Sta.RunAsync(async () =>
            {
                await using var host = new LegacyWhiteboardPluginHost();
                var pluginHost = new ContentControl();

                // 加载在异步启动阶段挂起并持有门闩；卸载的等待续体随即被 ConfigureAwait(false)
                // 移出 UI 线程——卸载不得因此被判为跨线程访问，清理中的 UI 工作单独派发。
                var load = host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance);
                await WaitForLifecycleEventAsync(eventLogPath, "start");

                await host.UnloadAsync();
                await load;

                Assert.False(host.IsLoaded);
                Assert.Null(pluginHost.Content);
                Assert.Equal(
                    ["initialize", "create", "start", "stop", "detach", "view-dispose", "plugin-dispose"],
                    ReadLifecycleEvents(eventLogPath));
            });
        });
    }

    [Fact]
    public async Task LoadAsync_AfterWaitingForLifecycleGate_ContinuesOnOwningDispatcher()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.GatedStopStage, async eventLogPath =>
        {
            ResetGatedStop(eventLogPath);
            try
            {
                await Sta.RunAsync(async () =>
                {
                    await using var host = new LegacyWhiteboardPluginHost();
                    var pluginHost = new ContentControl();

                    await host.LoadAsync(
                        typeof(LifecycleFixturePlugin).Assembly.Location,
                        pluginHost,
                        NoopPluginMessageBus.Instance,
                        NoopHostCapabilities.Instance);

                    // 卸载在 UI 线程开始并持有门闩（停止挂在可控门闩上）；第二次加载从同一
                    // UI 线程发起，门闩等待会把它的续体移出 Dispatcher——加载阶段必须显式
                    // 派发回所属 Dispatcher，否则会被误判为跨线程调用。
                    var unload = host.UnloadAsync();
                    await WaitForLifecycleEventAsync(eventLogPath, "stop");
                    ReleaseGatedStop(eventLogPath);

                    await host.LoadAsync(
                        typeof(LifecycleFixturePlugin).Assembly.Location,
                        pluginHost,
                        NoopPluginMessageBus.Instance,
                        NoopHostCapabilities.Instance);
                    await unload;

                    Assert.True(host.IsLoaded);
                    var events = ReadLifecycleEvents(eventLogPath);
                    Assert.Equal(2, events.Count(static item => item == "initialize"));
                    Assert.Equal(2, events.Count(static item => item == "start"));

                    await host.UnloadAsync();
                });
            }
            finally
            {
                // 用例中途失败时也要放行门闩，避免插件副本的停止等待拖到夹具超时。
                ReleaseGatedStop(eventLogPath);
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_WhenDispatcherTornDownDuringLoad_ReportsUnconfirmedCleanup()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.PendingInitializeStage, async eventLogPath =>
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());

                // 加载停在永不完成的初始化上并持有门闩；拆除后其续体不会再被推进，
                // 门闩也不会释放——释放路径必须接管已创建的加载资源（取消令牌、请求卸载 ALC），
                // 并如实报告无法执行的 UI 清理，而不是静默当作成功。
                _ = dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap();
                await WaitForLifecycleEventAsync(eventLogPath, "initialize");
                dispatcher.InvokeShutdown();

                var failure = await Record.ExceptionAsync(
                    () => Task.Run(async () => await host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
                var cleanupFailure = Assert.IsType<InvalidOperationException>(failure);
                Assert.Contains("未确认清理", cleanupFailure.Message);
                Assert.False(host.IsLoaded);
                Assert.Contains("initialize-cancelled", ReadLifecycleEvents(eventLogPath));
            }
            finally
            {
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentTakeovers_ObserveSameCleanupConclusion()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.PendingInitializeStage, async eventLogPath =>
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());
                _ = dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap();
                await WaitForLifecycleEventAsync(eventLogPath, "initialize");
                dispatcher.InvokeShutdown();

                // 接管清理在线程池上推进、取消回调会停留片刻：并发释放必须等同一次清理、
                // 观察同一结论，不能在「已认领、结论未出」的窗口里提前返回成功。
                var first = Task.Run(async () => await host.DisposeAsync());
                var second = Task.Run(async () => await host.DisposeAsync());
                await Task.Delay(TimeSpan.FromMilliseconds(150));
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);

                var failures = await Task.WhenAll(
                    Record.ExceptionAsync(() => first).WaitAsync(TimeSpan.FromSeconds(10)),
                    Record.ExceptionAsync(() => second).WaitAsync(TimeSpan.FromSeconds(10)));

                var left = Assert.IsType<InvalidOperationException>(failures[0]);
                var right = Assert.IsType<InvalidOperationException>(failures[1]);
                Assert.Same(left, right);
                Assert.Contains("未确认清理", left.Message);
                Assert.Equal(
                    1,
                    ReadLifecycleEvents(eventLogPath).Count(static item => item == "initialize-cancelled"));
            }
            finally
            {
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_WhileRollbackInFlightAfterDispatcherTeardown_DoesNotDuplicateCleanup()
    {
        await UseLifecycleFixtureAsync(LifecycleFixturePlugin.StartFailureGatedStopStage, async eventLogPath =>
        {
            ResetGatedStop(eventLogPath);
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());
                // 启动阶段失败后回滚接管清理并停在可控门闩的停止上，随后 Dispatcher 拆除：
                // 回滚已把待定资源收走，并发释放不得再取消/卸载同一批资源。
                _ = dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap();
                await WaitForLifecycleEventAsync(eventLogPath, "stop");
                dispatcher.InvokeShutdown();

                var failure = await Record.ExceptionAsync(
                    () => Task.Run(async () => await host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));

                var cleanupFailure = Assert.IsType<InvalidOperationException>(failure);
                Assert.Contains("清理未确认完成", cleanupFailure.Message);
                Assert.False(host.IsLoaded);
                var events = ReadLifecycleEvents(eventLogPath);
                Assert.Equal(1, events.Count(static item => item == "start"));
                Assert.Equal(1, events.Count(static item => item == "stop"));
                Assert.DoesNotContain("plugin-dispose", events);
            }
            finally
            {
                // 回滚放弃了门闩上的停止等待，但插件副本仍在轮询信号：必须放行以免拖到夹具超时。
                ReleaseGatedStop(eventLogPath);
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Fact]
    public async Task DisposeAsync_WhenRetriedLoadAbandonedAfterSuccessfulRollback_StillReportsUnconfirmedCleanup()
    {
        await UseLifecycleFixtureAsync("Start", async eventLogPath =>
        {
            var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.TrySetResult(dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var host = new LegacyWhiteboardPluginHost();
                var pluginHost = await dispatcher.InvokeAsync(() => new ContentControl());

                // 首次加载在启动阶段失败、回滚完整成功：回滚信号必须随本次加载结束而失效，
                // 否则下一次加载被中断时接管会误以为「仍有回滚在推进」而直接报告成功。
                var firstFailure = await Record.ExceptionAsync(
                    () => dispatcher.InvokeAsync(() => host.LoadAsync(
                        typeof(LifecycleFixturePlugin).Assembly.Location,
                        pluginHost,
                        NoopPluginMessageBus.Instance,
                        NoopHostCapabilities.Instance)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.IsType<InvalidOperationException>(firstFailure);
                Assert.False(host.IsLoaded);

                Environment.SetEnvironmentVariable(
                    LifecycleFixturePlugin.FailureStageEnvironmentVariable,
                    LifecycleFixturePlugin.PendingInitializeStage);
                _ = dispatcher.InvokeAsync(() => host.LoadAsync(
                    typeof(LifecycleFixturePlugin).Assembly.Location,
                    pluginHost,
                    NoopPluginMessageBus.Instance,
                    NoopHostCapabilities.Instance)).Task.Unwrap();
                await WaitForLifecycleEventCountAsync(eventLogPath, "initialize", 2);
                dispatcher.InvokeShutdown();

                // 第二次加载的取消源与 ALC 必须由接管清理；资源未清理时不得报告成功。
                var failure = await Record.ExceptionAsync(
                    () => Task.Run(async () => await host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
                var cleanupFailure = Assert.IsType<InvalidOperationException>(failure);
                Assert.Contains("未确认清理", cleanupFailure.Message);
                Assert.False(host.IsLoaded);
                Assert.Equal(
                    1,
                    ReadLifecycleEvents(eventLogPath).Count(static item => item == "initialize-cancelled"));
            }
            finally
            {
                dispatcher.InvokeShutdown();
                thread.Join(TimeSpan.FromSeconds(5));
            }
        });
    }

    private static readonly SemaphoreSlim LifecycleFixtureEnvironmentGate = new(1, 1);

    // 门闩信号必须是文件而不是进程内静态：host 会把测试程序集作为 collectible 副本重新加载，
    // 插件实例看不到测试程序集默认加载上下文里的静态字段。
    private static string GetGatedStopSignalPath(string eventLogPath)
        => eventLogPath + LifecycleFixturePlugin.GatedStopSignalSuffix;

    private static void ResetGatedStop(string eventLogPath)
    {
        var signalPath = GetGatedStopSignalPath(eventLogPath);
        if (File.Exists(signalPath))
            File.Delete(signalPath);
    }

    private static void ReleaseGatedStop(string eventLogPath)
        => File.WriteAllText(GetGatedStopSignalPath(eventLogPath), string.Empty);

    private static async Task UseLifecycleFixtureAsync(string? failureStage, Func<string, Task> action)
    {
        await LifecycleFixtureEnvironmentGate.WaitAsync();
        var eventLogPath = Path.GetTempFileName();
        var originalFailureStage = Environment.GetEnvironmentVariable(
            LifecycleFixturePlugin.FailureStageEnvironmentVariable);
        var originalEventLogPath = Environment.GetEnvironmentVariable(
            LifecycleFixturePlugin.EventLogEnvironmentVariable);

        try
        {
            Environment.SetEnvironmentVariable(
                LifecycleFixturePlugin.FailureStageEnvironmentVariable,
                failureStage);
            Environment.SetEnvironmentVariable(
                LifecycleFixturePlugin.EventLogEnvironmentVariable,
                eventLogPath);
            await action(eventLogPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                LifecycleFixturePlugin.FailureStageEnvironmentVariable,
                originalFailureStage);
            Environment.SetEnvironmentVariable(
                LifecycleFixturePlugin.EventLogEnvironmentVariable,
                originalEventLogPath);
            var signalPath = GetGatedStopSignalPath(eventLogPath);
            if (File.Exists(signalPath))
                File.Delete(signalPath);
            File.Delete(eventLogPath);
            LifecycleFixtureEnvironmentGate.Release();
        }
    }

    private static IReadOnlyList<string> ReadLifecycleEvents(string eventLogPath) =>
        File.ReadAllLines(eventLogPath, System.Text.Encoding.UTF8)
            .Where(static lifecycleEvent => !string.IsNullOrWhiteSpace(lifecycleEvent))
            .ToArray();

    private static async Task WaitForLifecycleEventAsync(string eventLogPath, string lifecycleEvent)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                if (ReadLifecycleEvents(eventLogPath).Contains(lifecycleEvent))
                    return;
            }
            catch (IOException)
            {
                // 夹具正在追加写入：下一轮随文件关闭后重试。
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"未在超时前观察到生命周期事件 {lifecycleEvent}。");
    }

    private static async Task WaitForLifecycleEventCountAsync(
        string eventLogPath, string lifecycleEvent, int expectedCount)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                if (ReadLifecycleEvents(eventLogPath).Count(item => item == lifecycleEvent) >= expectedCount)
                    return;
            }
            catch (IOException)
            {
                // 夹具正在追加写入：下一轮随文件关闭后重试。
            }

            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"未在超时前观察到生命周期事件 {lifecycleEvent} 的第 {expectedCount} 次。");
    }

    private static IReadOnlyList<string> GetExpectedLoadFailureEvents(string failureStage) => failureStage switch
    {
        "Initialize" => ["initialize", "stop", "plugin-dispose"],
        "Create" => ["initialize", "create", "stop", "plugin-dispose"],
        "Start" => ["initialize", "create", "start", "stop", "detach", "view-dispose", "plugin-dispose"],
        _ => throw new ArgumentOutOfRangeException(nameof(failureStage)),
    };

    private static IReadOnlyList<string> GetExpectedUnloadFailureEvents(string failureStage) => failureStage switch
    {
        "Stop" => ["stop", "detach", "view-dispose", "plugin-dispose"],
        "Detach" => ["stop", "detach", "view-dispose", "plugin-dispose"],
        "ViewDispose" => ["stop", "detach", "view-dispose", "plugin-dispose"],
        "PluginDispose" => ["stop", "detach", "view-dispose", "plugin-dispose"],
        _ => throw new ArgumentOutOfRangeException(nameof(failureStage)),
    };
}

internal sealed class NoopPluginMessageBus : IPluginMessageBus
{
    internal static readonly NoopPluginMessageBus Instance = new();

    public ValueTask PublishAsync(PluginMessage message, CancellationToken ct = default) => ValueTask.CompletedTask;

    public IPluginSubscription Subscribe(string pluginId, Func<PluginMessage, bool>? filter = null) =>
        throw new NotSupportedException("No plugin should subscribe in a validation-only test.");
}

internal sealed class NoopHostCapabilities : IHostCapabilities
{
    internal static readonly NoopHostCapabilities Instance = new();

    public IHostDialogService Dialog => throw new NotSupportedException();
    public IHostFilePicker Files => throw new NotSupportedException();
    public IHostTelemetry Metrics => throw new NotSupportedException();
    public IHostAuthContext Auth => throw new NotSupportedException();
    public IHostLogger Logger => throw new NotSupportedException();
    public IHostSettings Settings => throw new NotSupportedException();
    public IHostShortcuts Shortcuts => throw new NotSupportedException();
    public CultureInfo CurrentCulture => CultureInfo.InvariantCulture;
}

internal static class Sta
{
    private static readonly Lazy<StaDispatcher> SharedDispatcher = new(() => new StaDispatcher());

    internal static Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return SharedDispatcher.Value.RunAsync(action);
    }

    private sealed class StaDispatcher
    {
        private readonly TaskCompletionSource<System.Windows.Threading.Dispatcher> _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal StaDispatcher()
        {
            var thread = new Thread(() =>
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                _ready.TrySetResult(application.Dispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal async Task RunAsync(Func<Task> action)
        {
            var dispatcher = await _ready.Task.ConfigureAwait(false);
            await dispatcher.InvokeAsync(action).Task.Unwrap().ConfigureAwait(false);
        }
    }
}
