using Axinyp.AppFramework.Internal;
using Axinyp.AppFramework.Internal.Plugins;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Axinyp.AppFramework.Tests;

/// <summary>PR2 集成验收：PluginAwareHost 的状态机接线、清理顺序与并发幂等。</summary>
public sealed class PluginRuntimeLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Axinyp-PluginRuntime-{Guid.NewGuid():N}");

    [Fact]
    public async Task StartStopDispose_ActivatesObservesStopThenUnloadsAfterDispose()
    {
        var (builder, state) = CreateBuilderWithPlugin("real");
        var handle = Assert.Single(state.AcceptedHandles);
        var observer = new PhaseObserver(handle.Lifecycle);
        builder.Services.AddSingleton<PhaseObserver>(_ => observer);

        var host = builder.BuildModularHost();
        await host.StartAsync();
        // 单例按需创建；先解析一次，确保容器在释放时会 Dispose 它。
        Assert.Same(observer, host.Services.GetRequiredService<PhaseObserver>());
        Assert.Equal(PluginLifecyclePhase.Active, handle.Lifecycle.Phase);
        Assert.Equal(PluginStartupStatus.Succeeded, handle.Lifecycle.StartupResult.Status);

        await host.StopAsync();
        Assert.Equal(PluginLifecyclePhase.Stopped, handle.Lifecycle.Phase);
        Assert.Equal(PluginStopOutcome.Completed, handle.Lifecycle.StopOutcome);

        Assert.Null(observer.ObservedPhase);
        await ((IAsyncDisposable)host).DisposeAsync();

        // DI 释放期间句柄尚未进入 Disposed：证明「先释放 DI，后卸载插件」。
        Assert.True(observer.ObservedPhase.HasValue);
        Assert.Equal(PluginLifecyclePhase.Stopped, observer.ObservedPhase.Value);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
        Assert.Throws<ObjectDisposedException>(() => host.Services);
    }

    [Fact]
    public async Task StartStopDispose_LogsRuntimeEventsInLifecycleOrder()
    {
        var (builder, _) = CreateBuilderWithPlugin("logging");
        var provider = new RecordingLoggerProvider();
        builder.Logging.AddProvider(provider);

        var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();

        var ids = provider.Entries
            .Where(entry => entry.EventId.Id is >= 1041 and <= 1048)
            .Select(entry => entry.EventId.Id)
            .ToList();

        Assert.Equal([1041, 1042, 1043, 1044, 1045, 1046], ids);
    }

    [Fact]
    public async Task FrameworkStartupFailure_LogsFaultedEvent()
    {
        var (builder, _) = CreateBuilderWithPlugin("faulted-log", "fail-initialize.on");
        var provider = new RecordingLoggerProvider();
        builder.Logging.AddProvider(provider);

        var host = builder.BuildModularHost();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync();
        }

        var faulted = Assert.Single(provider.Entries, entry => entry.EventId.Id == 1047);
        Assert.Equal("PluginFaulted", faulted.EventId.Name);
    }

    [Fact]
    public async Task RuntimeLoggerCreationFailure_DoesNotChangeBuildOrLifecycle()
    {
        var (builder, state) = CreateBuilderWithPlugin("logger-create-failure");
        var handle = Assert.Single(state.AcceptedHandles);
        var factory = new CategoryThrowingLoggerFactory("Axinyp.AppFramework.PluginRuntime");
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(_ => factory));

        var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.True(factory.RuntimeCategoryRequested);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupLogsAfterLoggerDisposal_AreBestEffortWithoutChangingCleanup(bool useAsyncDispose)
    {
        var (builder, state) = CreateBuilderWithPlugin($"logger-closed-{useAsyncDispose}");
        var provider = new ClosingLoggerProvider();
        // 用工厂注册，确保由容器创建并在 Host 释放时销毁（实例注册不会被容器释放）。
        builder.Services.AddSingleton<ILoggerProvider>(_ => provider);
        var handle = Assert.Single(state.AcceptedHandles);

        var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();

        if (useAsyncDispose)
            await ((IAsyncDisposable)host).DisposeAsync();
        else
            host.Dispose();

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
        Assert.True(provider.IsDisposed);
        // DI 先于插件释放，清理日志写入已关闭的 provider：只允许 best-effort。
        Assert.Contains(1045, provider.AttemptedAfterDispose);
        Assert.Contains(1046, provider.AttemptedAfterDispose);
    }

    [Fact]
    public async Task AcceptedPlugin_HasDedicatedScopeReleasedBeforeHostRootDisposal()
    {
        var (builder, state) = CreateBuilderWithPlugin("plugin-scope");
        var handle = Assert.Single(state.AcceptedHandles);
        var order = new List<string>();
        builder.Services.AddSingleton(_ => new RootProbe(order));
        builder.Services.AddScoped(_ => new ScopedProbe(order));

        var host = builder.BuildModularHost();
        _ = host.Services.GetRequiredService<RootProbe>();
        Assert.NotNull(handle.PluginServices);
        Assert.NotSame(host.Services, handle.PluginServices);
        _ = handle.PluginServices!.GetRequiredService<ScopedProbe>();

        await host.StartAsync();
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();

        // 插件 scope 依赖宿主容器：必须先释放 scope，再释放根 DI。
        Assert.Equal(["plugin", "root"], order);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public async Task DuplicateIdCopy_HasNoPluginScope()
    {
        CreateLoadablePluginDirectory("scope-duplicate", "sample.scope-duplicate");
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddStartupPluginsFromDirectory(_root)
            .AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);

        var host = builder.BuildModularHost();
        var accepted = Assert.Single(state.AcceptedHandles);
        var copy = state.AllHandles.Single(handle => !ReferenceEquals(handle, accepted));

        Assert.NotNull(accepted.PluginServices);
        Assert.Null(copy.PluginServices);

        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, copy.Lifecycle.Phase);
    }

    [Fact]
    public async Task BuiltButNeverStarted_ReleasesPluginScope()
    {
        var (builder, state) = CreateBuilderWithPlugin("scope-never-started");
        var handle = Assert.Single(state.AcceptedHandles);
        var probe = new CountingDisposable();
        builder.Services.AddScoped(_ => probe);

        var host = builder.BuildModularHost();
        _ = handle.PluginServices!.GetRequiredService<CountingDisposable>();

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.Equal(1, probe.DisposeCount);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task PluginScopeDisposeFailure_DoesNotBlockUnloadAndMarksCleanupFailed()
    {
        var (builder, state) = CreateBuilderWithPlugin("scope-dispose-failure");
        var handle = Assert.Single(state.AcceptedHandles);
        var provider = new RecordingLoggerProvider();
        builder.Logging.AddProvider(provider);
        builder.Services.AddScoped(_ => new ThrowingScopedProbe());

        var host = builder.BuildModularHost();
        _ = handle.PluginServices!.GetRequiredService<ThrowingScopedProbe>();

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            async () => await ((IAsyncDisposable)host).DisposeAsync());

        Assert.Contains("插件 scope 释放失败", exception.Message);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Failed, handle.Lifecycle.CleanupOutcome);
        Assert.Throws<ObjectDisposedException>(() => host.Services);
        var failureLog = Assert.Single(provider.Entries, entry =>
            entry.Properties.TryGetValue("DiagnosticCode", out var code) && Equals(code, "plugin.runtime.scope-dispose-failed"));
        Assert.Equal("sample.scope-dispose-failure", failureLog.Properties["PluginId"]);
        Assert.Equal("System.InvalidOperationException", failureLog.Properties["ExceptionType"]);
    }

    [Fact]
    public async Task DisposeAsync_ReleasesAsyncOnlyScopedServices()
    {
        var (builder, state) = CreateBuilderWithPlugin("scope-async-only");
        var handle = Assert.Single(state.AcceptedHandles);
        var probe = new AsyncOnlyScopedProbe();
        builder.Services.AddScoped(_ => probe);

        var host = builder.BuildModularHost();
        _ = handle.PluginServices!.GetRequiredService<AsyncOnlyScopedProbe>();

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.True(probe.Disposed);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForPendingPluginScopeReleaseBeforeRootDisposal()
    {
        var (builder, state) = CreateBuilderWithPlugin("scope-async-pending");
        var handle = Assert.Single(state.AcceptedHandles);
        var order = new List<string>();
        var probe = new SuspendedAsyncScopedProbe(order);
        builder.Services.AddSingleton(_ => new RootProbe(order));
        builder.Services.AddScoped(_ => probe);

        var host = builder.BuildModularHost();
        _ = host.Services.GetRequiredService<RootProbe>();
        _ = handle.PluginServices!.GetRequiredService<SuspendedAsyncScopedProbe>();

        var first = Task.Run(async () => await ((IAsyncDisposable)host).DisposeAsync());
        Task? second = null;
        try
        {
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // scope 释放仍未完成：根 DI 不得先释放，句柄也不得提前迁移。
            Assert.Empty(order);
            Assert.Equal(PluginLifecyclePhase.Loaded, handle.Lifecycle.Phase);

            // 专用线程上的第二个清理调用必须等待同一次清理结束，而不是提前返回。
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            second = Task.Factory.StartNew(() =>
            {
                secondStarted.TrySetResult();
                host.Dispose();
            }, TaskCreationOptions.LongRunning);
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(200);
            Assert.False(second.IsCompleted);
            Assert.Empty(order);
        }
        finally
        {
            probe.Gate.TrySetResult();
        }

        await first.WaitAsync(TimeSpan.FromSeconds(30));
        if (second is not null) await second.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["plugin", "root"], order);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public void PluginScopeCreationFailure_RollsBackScopesInReverseAndKeepsFailureOutcome()
    {
        CreateLoadablePluginDirectory("scope-create-a", "sample.scope-create-a");
        CreateLoadablePluginDirectory("scope-create-b", "sample.scope-create-b");
        CreateLoadablePluginDirectory("scope-create-c", "sample.scope-create-c");
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        var order = new List<string>();
        builder.Services.AddSingleton(_ => new RootProbe(order));
        builder.Services.AddScoped(_ => new ScopedProbeA(order));
        builder.Services.AddScoped(_ => new ScopedProbeB(order));
        builder.Services.AddScoped(_ => new ThrowingScopedProbe());
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        Assert.Equal(3, state.AcceptedHandles.Count);
        var firstHandle = state.AcceptedHandles[0];

        var host = builder.Build();
        _ = host.Services.GetRequiredService<RootProbe>();

        var calls = 0;
        IServiceScope CreatePluginScope()
        {
            var index = Interlocked.Increment(ref calls);
            if (index > 2)
                throw new InvalidOperationException("插件 scope 创建失败（测试注入）。");

            var scope = host.Services.CreateAsyncScope();
            if (index == 1)
            {
                // 容器按解析逆序释放：先解析抛异常者，确保 ScopedProbeA 仍会被释放。
                _ = scope.ServiceProvider.GetRequiredService<ThrowingScopedProbe>();
                _ = scope.ServiceProvider.GetRequiredService<ScopedProbeA>();
            }
            else
            {
                _ = scope.ServiceProvider.GetRequiredService<ScopedProbeB>();
            }
            return scope;
        }

        var exception = Assert.Throws<AggregateException>(() => new PluginAwareHost(host, state, CreatePluginScope));

        // 创建异常与回滚中的 scope 释放异常都保留，根 DI 仍存活。
        Assert.Contains(exception.InnerExceptions, inner => inner.Message.Contains("插件 scope 创建失败", StringComparison.Ordinal));
        Assert.Contains(exception.InnerExceptions, inner => inner.Message.Contains("插件 scope 释放失败", StringComparison.Ordinal));

        // 部分创建失败：已创建的两个 scope 必须逆序释放，且都先于根 DI。
        Assert.Equal(["plugin-b", "plugin-a"], order);
        Assert.All(state.AllHandles, handle => Assert.Null(handle.PluginServices));

        host.Dispose();
        state.Dispose();
        Assert.Equal(["plugin-b", "plugin-a", "root"], order);

        // 释放失败留在首个 scope 的句柄上，清理结果记为 Failed；全部句柄正常卸载。
        Assert.Equal(PluginCleanupOutcome.Failed, firstHandle.Lifecycle.CleanupOutcome);
        Assert.All(state.AllHandles, handle =>
            Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase));
    }

    [Fact]
    public async Task BuiltButNeverStarted_TakesLoadedDisposedUnloadedShortcut()
    {
        var (builder, state) = CreateBuilderWithPlugin("never-started");
        var handle = Assert.Single(state.AcceptedHandles);

        var host = builder.BuildModularHost();
        Assert.Equal(PluginLifecyclePhase.Loaded, handle.Lifecycle.Phase);

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginStopOutcome.NotStopped, handle.Lifecycle.StopOutcome);
    }

    [Fact]
    public async Task DuplicateIdCopy_IsNeverActivatedAndOnlyTakesLoadedShortcut()
    {
        CreateLoadablePluginDirectory("real", "sample.real");
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddStartupPluginsFromDirectory(_root)
            .AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);

        var host = builder.BuildModularHost();
        Assert.Equal(2, state.AllHandles.Count);
        var accepted = Assert.Single(state.AcceptedHandles);
        var copy = state.AllHandles.Single(handle => !ReferenceEquals(handle, accepted));

        await host.StartAsync();
        Assert.Equal(PluginLifecyclePhase.Active, accepted.Lifecycle.Phase);
        Assert.Equal(PluginLifecyclePhase.Loaded, copy.Lifecycle.Phase);

        await host.StopAsync();
        Assert.Equal(PluginLifecyclePhase.Stopped, accepted.Lifecycle.Phase);
        Assert.Equal(PluginLifecyclePhase.Loaded, copy.Lifecycle.Phase);

        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, accepted.Lifecycle.Phase);
        Assert.Equal(PluginLifecyclePhase.Unloaded, copy.Lifecycle.Phase);
        Assert.Equal(PluginStopOutcome.NotStopped, copy.Lifecycle.StopOutcome);
    }

    [Fact]
    public async Task ModuleInitializeFailure_MarksFaultedWithInitializeStage()
    {
        var (builder, state) = CreateBuilderWithPlugin("init-failure", "fail-initialize.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var host = builder.BuildModularHost();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.StartsWith("插件模块 Initialize 失败", exception.Message);
        Assert.Equal(PluginLifecyclePhase.Faulted, handle.Lifecycle.Phase);
        Assert.Equal(PluginStartupStatus.Failed, handle.Lifecycle.StartupResult.Status);
        Assert.Equal("Initialize", handle.Lifecycle.StartupResult.Stage);
        Assert.Null(handle.Lifecycle.HostStartFailure);

        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task StartupTaskFailure_MarksFaultedWithStartupTaskStage()
    {
        var (builder, state) = CreateBuilderWithPlugin("task-failure", "fail-startup-task.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var host = builder.BuildModularHost();

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

            Assert.Equal(PluginLifecyclePhase.Faulted, handle.Lifecycle.Phase);
            Assert.Equal("StartupTask", handle.Lifecycle.StartupResult.Stage);
            Assert.EndsWith(nameof(InvalidOperationException), handle.Lifecycle.StartupResult.ExceptionType);
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync();
        }

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task ModuleStartFailure_MarksFaultedWithStartStage()
    {
        var (builder, state) = CreateBuilderWithPlugin("start-failure", "fail-start.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var host = builder.BuildModularHost();

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
            Assert.Equal(PluginLifecyclePhase.Faulted, handle.Lifecycle.Phase);
            Assert.Equal("Start", handle.Lifecycle.StartupResult.Stage);
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync();
        }

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task RollbackStopFailure_KeepsOriginalStartupException()
    {
        var directory = CreateLoadablePluginDirectory("rollback-stop-failure", "sample.rollback");
        SampleStartupPluginModule.WriteMarker(directory, "fail-start.on");
        SampleStartupPluginModule.WriteMarker(directory, "fail-stop.on");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var host = builder.BuildModularHost();

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

            Assert.StartsWith("插件模块 Start 失败", exception.Message);
            Assert.Equal("Start", Assert.Single(state.AcceptedHandles).Lifecycle.StartupResult.Stage);
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync();
        }
    }

    [Fact]
    public async Task ModuleStopFailure_AggregatesAndMarksStoppedFailed()
    {
        var (builder, state) = CreateBuilderWithPlugin("stop-failure", "fail-stop.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var host = builder.BuildModularHost();
        await host.StartAsync();

        await Assert.ThrowsAsync<AggregateException>(() => host.StopAsync());

        Assert.Equal(PluginLifecyclePhase.Stopped, handle.Lifecycle.Phase);
        Assert.Equal(PluginStopOutcome.Failed, handle.Lifecycle.StopOutcome);

        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task OtherHostedServiceFailure_RecordsHostStartFailureWithoutFaulting()
    {
        var (builder, state) = CreateBuilderWithPlugin("hosted-service-failure");
        var handle = Assert.Single(state.AcceptedHandles);
        builder.Services.AddSingleton<IHostedService, FailingHostedService>();
        var host = builder.BuildModularHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Equal(PluginLifecyclePhase.Loaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginStartupStatus.Pending, handle.Lifecycle.StartupResult.Status);
        Assert.EndsWith(nameof(InvalidOperationException), handle.Lifecycle.HostStartFailure);

        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task HostCleanupFailure_RethrowsAndStillUnloadsWithFailedOutcome()
    {
        var (builder, state) = CreateBuilderWithPlugin("cleanup-failure");
        var handle = Assert.Single(state.AcceptedHandles);
        builder.Services.AddSingleton<IDisposable>(_ => new ThrowingDisposable());
        var host = builder.BuildModularHost();
        // 单例按需创建；先解析一次，确保容器在释放时会 Dispose 它。
        _ = host.Services.GetRequiredService<IDisposable>();

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            async () => await ((IAsyncDisposable)host).DisposeAsync());

        Assert.Contains("宿主 DI 释放失败", exception.ToString());
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Failed, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public async Task ConcurrentDisposeAndDisposeAsync_FinishAfterSingleCleanupAndUnloadOnce()
    {
        using var gate = new ManualResetEventSlim(false);
        var blocking = new BlockingDisposable(gate);
        var (builder, state) = CreateBuilderWithPlugin("concurrent");
        var handle = Assert.Single(state.AcceptedHandles);
        builder.Services.AddSingleton<IDisposable>(_ => blocking);
        var host = builder.BuildModularHost();
        await host.StartAsync();
        _ = host.Services.GetRequiredService<IDisposable>();

        var asyncDispose = Task.Run(async () => await ((IAsyncDisposable)host).DisposeAsync());
        Assert.True(blocking.Entered.Wait(TimeSpan.FromSeconds(10)));
        var syncDispose = Task.Run(host.Dispose);

        // 清理尚未完成时，两个调用都不得提前返回，也不得提前卸载。
        var winner = await Task.WhenAny(syncDispose, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(syncDispose, winner);
        Assert.False(asyncDispose.IsCompleted);
        Assert.True(handle.Lifecycle.Phase is PluginLifecyclePhase.Active or PluginLifecyclePhase.Stopped);

        gate.Set();
        await Task.WhenAll(syncDispose, asyncDispose).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(1, blocking.DisposeCount);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public void ConfigureServicesFailure_DisposesLoadedHandlesBeforeRethrow()
    {
        var directory = CreateLoadablePluginDirectory("configure-failure", "sample.configure");
        SampleStartupPluginModule.WriteMarker(directory, "fail-configure-services.on");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);

        var exception = Assert.Throws<InvalidOperationException>(() => builder.BuildModularHost());

        Assert.StartsWith("插件模块 ConfigureServices 失败", exception.Message);
        var handle = Assert.Single(state.AllHandles);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public void DiscoveryLogWriteFailure_DisposesHostBeforeUnloadingAlc()
    {
        var invalid = Path.Combine(_root, "invalid");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "plugin.json"), "{ invalid json");
        var loadable = CreateLoadablePluginDirectory("real", "sample.real");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        PluginLifecycleStateMachine? lifecycle = null;
        var factory = new ThrowingLoggerFactory(() => lifecycle?.Phase);
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(_ => factory));
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var handle = Assert.Single(state.AllHandles);
        lifecycle = handle.Lifecycle;

        // Microsoft.Extensions.Logging 会把 provider 异常包成 AggregateException。
        var exception = Assert.ThrowsAny<Exception>(() => builder.BuildModularHost());
        Assert.Contains("失败日志写入异常", exception.ToString());

        // 失败日志写入抛异常时：先释放已创建 Host（DI 释放 logger 工厂时句柄尚未 Disposed），再卸载插件资源。
        Assert.True(factory.DisposedPhase.HasValue);
        Assert.NotEqual(PluginLifecyclePhase.Disposed, factory.DisposedPhase.Value);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.True(Directory.Exists(loadable));
    }

    private void CreateBuilderWithPlugin(string name, out HostApplicationBuilder builder, out StartupPluginState state)
        => (builder, state) = CreateBuilderWithPlugin(name);

    private (HostApplicationBuilder Builder, StartupPluginState State) CreateBuilderWithPlugin(
        string name, params string[] markers)
    {
        var directory = CreateLoadablePluginDirectory(name, $"sample.{name}");
        foreach (var marker in markers)
            SampleStartupPluginModule.WriteMarker(directory, marker);

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        return (builder, state);
    }

    private string CreateLoadablePluginDirectory(string name, string id)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        File.Copy(typeof(PluginRuntimeLifecycleTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
        { "Id": "{{id}}", "Version": "1.0.0", "EntryAssembly": "sample.dll" }
        """);
        return directory;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    [Fact]
    public void RuntimeDispose_ContinuesAfterOneHandleThrows()
    {
        var directory = CreateLoadablePluginDirectory("aggregate", "sample.aggregate");
        var entry = Path.Combine(directory, "sample.dll");
        PluginDescriptor descriptor = new("sample.aggregate", "1.0.0", directory, "sample.dll", [], []);

        var throwing = new ThrowingLoadHandle(
            descriptor, new StartupPluginLoadContext(entry, []), [], new PluginLifecycleStateMachine("throwing"));
        var normal = new StartupPluginLoadHandle(
            descriptor, new StartupPluginLoadContext(entry, []), [], new PluginLifecycleStateMachine("normal"));

        // 句柄同时持有释放会抛异常的 scope：scope 与 ALC 两处失败都必须保留。
        var scopeServices = new ServiceCollection();
        scopeServices.AddScoped(_ => new ThrowingScopedProbe());
        using var scopeProvider = scopeServices.BuildServiceProvider();
        var throwingScope = scopeProvider.CreateScope();
        _ = throwingScope.ServiceProvider.GetRequiredService<ThrowingScopedProbe>();
        throwing.AttachPluginScope(throwingScope);

        // 反向遍历：throwing 先执行并失败，normal 必须继续完成卸载。
        var runtime = new StartupPluginRuntime([normal, throwing]);

        var exception = Assert.Throws<AggregateException>(() => runtime.Dispose());

        var handleFailure = Assert.IsType<AggregateException>(Assert.Single(exception.InnerExceptions));
        Assert.Collection(
            handleFailure.InnerExceptions,
            inner => Assert.Contains("插件 scope 释放失败", inner.ToString()),
            inner => Assert.Contains("插件卸载失败", inner.Message));
        // ALC 卸载失败时不得误标记为 Unloaded。
        Assert.Equal(PluginLifecyclePhase.Disposed, throwing.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Failed, throwing.Lifecycle.CleanupOutcome);
        Assert.Equal(PluginLifecyclePhase.Unloaded, normal.Lifecycle.Phase);
    }

    [Fact]
    public void StateDispose_ContinuesAcrossFailingRuntimes()
    {
        var directory = CreateLoadablePluginDirectory("state-aggregate", "sample.state");
        var entry = Path.Combine(directory, "sample.dll");
        PluginDescriptor okDescriptor = new("sample.state.ok", "1.0.0", directory, "sample.dll", [], []);
        PluginDescriptor badDescriptor = new("sample.state.bad", "1.0.0", directory, "sample.dll", [], []);
        var ok = new StartupPluginLoadHandle(
            okDescriptor, new StartupPluginLoadContext(entry, []), [], new PluginLifecycleStateMachine("ok"));
        var bad = new ThrowingLoadHandle(
            badDescriptor, new StartupPluginLoadContext(entry, []), [], new PluginLifecycleStateMachine("bad"));

        var state = new StartupPluginState();
        state.Add(new PluginCatalog([okDescriptor], []), new StartupPluginRuntime([ok]), []);
        state.Add(new PluginCatalog([badDescriptor], []), new StartupPluginRuntime([bad]), []);

        var exception = Assert.Throws<AggregateException>(() => state.Dispose());

        // 反向遍历：bad 先失败，ok 仍需完成卸载。
        Assert.NotEmpty(exception.InnerExceptions);
        Assert.Equal(PluginLifecyclePhase.Disposed, bad.Lifecycle.Phase);
        Assert.Equal(PluginLifecyclePhase.Unloaded, ok.Lifecycle.Phase);
    }

    [Fact]
    public async Task ReentrantDisposeDuringCleanup_DoesNotDeadlock()
    {
        CreateBuilderWithPlugin("reentrant-sync", out var builder, out var state);
        var handle = Assert.Single(state.AcceptedHandles);
        IHost? wrapper = null;
        builder.Services.AddSingleton<IDisposable>(_ => new ReentrantDisposable(() => ((IDisposable)wrapper!).Dispose()));
        var host = builder.BuildModularHost();
        wrapper = host;
        await host.StartAsync();
        _ = host.Services.GetRequiredService<IDisposable>();

        await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task ReentrantDisposeAsyncDuringCleanup_DoesNotDeadlock()
    {
        CreateBuilderWithPlugin("reentrant-async", out var builder, out var state);
        var handle = Assert.Single(state.AcceptedHandles);
        IHost? wrapper = null;
        builder.Services.AddSingleton<IAsyncDisposable>(_ =>
            new ReentrantAsyncDisposable(async () => await ((IAsyncDisposable)wrapper!).DisposeAsync()));
        var host = builder.BuildModularHost();
        wrapper = host;
        await host.StartAsync();
        _ = host.Services.GetRequiredService<IAsyncDisposable>();

        await Task.Run(async () => await ((IAsyncDisposable)host).DisposeAsync())
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task ConcurrentCleanupFailure_BothCallersObserveSameFailedOutcome()
    {
        using var gate = new ManualResetEventSlim(false);
        var blocking = new FailingBlockingDisposable(gate);
        var scopedProbe = new CountingDisposable();
        var (builder, state) = CreateBuilderWithPlugin("concurrent-failure");
        var handle = Assert.Single(state.AcceptedHandles);
        builder.Services.AddSingleton<IDisposable>(_ => blocking);
        builder.Services.AddScoped(_ => scopedProbe);
        var host = builder.BuildModularHost();
        await host.StartAsync();
        _ = host.Services.GetRequiredService<IDisposable>();
        _ = handle.PluginServices!.GetRequiredService<CountingDisposable>();

        var asyncDispose = Task.Run(async () => await ((IAsyncDisposable)host).DisposeAsync());
        Assert.True(blocking.Entered.Wait(TimeSpan.FromSeconds(10)));
        var syncDispose = Task.Run(host.Dispose);
        var winner = await Task.WhenAny(syncDispose, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(syncDispose, winner);

        gate.Set();
        var failures = await Task.WhenAll(CaptureFailure(syncDispose), CaptureFailure(asyncDispose));

        Assert.All(failures, failure => Assert.NotNull(failure));
        // 等待者与发起方必须拿到同一个清理结果，而不是各自伪造异常。
        Assert.Same(failures[0], failures[1]);
        Assert.Equal(1, blocking.DisposeCount);
        Assert.Equal(1, scopedProbe.DisposeCount);
        Assert.Equal(PluginCleanupOutcome.Failed, handle.Lifecycle.CleanupOutcome);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    private static async Task<Exception?> CaptureFailure(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private sealed class ThrowingLoadHandle : StartupPluginLoadHandle
    {
        public ThrowingLoadHandle(
            PluginDescriptor descriptor,
            StartupPluginLoadContext loadContext,
            IReadOnlyList<IModule> modules,
            PluginLifecycleStateMachine lifecycle)
            : base(descriptor, loadContext, modules, lifecycle)
        {
        }

        internal override void ReleasePluginResources(StartupPluginLoadContext context)
            => throw new InvalidOperationException("插件卸载失败（测试注入）。");
    }

    private sealed class FailingBlockingDisposable(ManualResetEventSlim gate) : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new(false);

        public int DisposeCount;

        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
            Entered.Set();
            gate.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("宿主 DI 释放失败（测试注入）。");
        }
    }

    private sealed class ReentrantDisposable(Action reenter) : IDisposable
    {
        public void Dispose() => reenter();
    }

    private sealed class ReentrantAsyncDisposable(Func<Task> reenter) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await reenter();
    }

    private sealed class PhaseObserver(PluginLifecycleStateMachine lifecycle) : IDisposable
    {
        public PluginLifecyclePhase? ObservedPhase { get; private set; }

        public void Dispose() => ObservedPhase = lifecycle.Phase;
    }

    private sealed class FailingHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("其他 IHostedService 启动失败（测试注入）。");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("宿主 DI 释放失败（测试注入）。");
    }

    private sealed class BlockingDisposable(ManualResetEventSlim gate) : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new(false);

        public int DisposeCount;

        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
            Entered.Set();
            gate.Wait(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class ThrowingLoggerFactory(Func<PluginLifecyclePhase?> phaseProvider) : ILoggerFactory
    {
        public PluginLifecyclePhase? DisposedPhase { get; private set; }

        public ILogger CreateLogger(string categoryName) => new ThrowingLogger();

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() => DisposedPhase = phaseProvider();

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id == 1040)
                    throw new InvalidOperationException("失败日志写入异常（测试注入）。");
            }
        }
    }

    private sealed class CategoryThrowingLoggerFactory(string throwingCategory) : ILoggerFactory
    {
        public bool RuntimeCategoryRequested { get; private set; }

        public ILogger CreateLogger(string categoryName)
        {
            if (!string.Equals(categoryName, throwingCategory, StringComparison.Ordinal))
                return NullLogger.Instance;

            RuntimeCategoryRequested = true;
            throw new InvalidOperationException("运行时 logger 创建失败（测试注入）。");
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    private sealed class ClosingLoggerProvider : ILoggerProvider
    {
        private volatile bool _disposed;

        public bool IsDisposed => _disposed;

        public List<int> AttemptedAfterDispose { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ClosingLogger(this);

        public void Dispose() => _disposed = true;

        private sealed class ClosingLogger(ClosingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!owner._disposed || eventId.Id is not (1045 or 1046)) return;

                lock (owner.AttemptedAfterDispose) owner.AttemptedAfterDispose.Add(eventId.Id);
                throw new InvalidOperationException("日志设施已释放（测试注入）。");
            }
        }
    }

    private sealed class RootProbe(List<string> order) : IDisposable
    {
        public void Dispose() => order.Add("root");
    }

    private sealed class ScopedProbe(List<string> order) : IDisposable
    {
        public void Dispose() => order.Add("plugin");
    }

    private sealed class ScopedProbeA(List<string> order) : IDisposable
    {
        public void Dispose() => order.Add("plugin-a");
    }

    private sealed class ScopedProbeB(List<string> order) : IDisposable
    {
        public void Dispose() => order.Add("plugin-b");
    }

    private sealed class CountingDisposable : IDisposable
    {
        public int DisposeCount;

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private sealed class ThrowingScopedProbe : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("插件 scope 释放失败（测试注入）。");
    }

    private sealed class AsyncOnlyScopedProbe : IAsyncDisposable
    {
        public bool Disposed;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SuspendedAsyncScopedProbe(List<string> order) : IAsyncDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Entered.TrySetResult();
            await Gate.Task.ConfigureAwait(false);
            order.Add("plugin");
        }
    }
}
