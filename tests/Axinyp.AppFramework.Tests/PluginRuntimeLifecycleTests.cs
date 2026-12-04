using Axinyp.AppFramework.Abstractions.Startup;
using Axinyp.AppFramework.Internal;
using Axinyp.AppFramework.Internal.Plugins;
using Microsoft.Extensions.Configuration;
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
    public async Task PluginServices_AreIsolatedAndShareAllowlistedHostServices()
    {
        var (builder, state) = CreateBuilderWithPlugin("isolation",
            "register-startup-task.on", "register-context-probe.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "isolation");

        var host = builder.BuildModularHost();

        Assert.NotNull(handle.PluginServices);
        Assert.NotSame(host.Services, handle.PluginServices);
        // 插件服务不会进入宿主根容器；宿主根容器也看不到插件注册的启动任务。
        Assert.Null(host.Services.GetService(typeof(IDisposable)));
        Assert.Empty(host.Services.GetServices<IStartupTask>());
        // 白名单服务转发的是宿主单例本身，而不是新实例。
        Assert.Same(host.Services.GetRequiredService<ILoggerFactory>(), handle.PluginServices!.GetService(typeof(ILoggerFactory)));
        Assert.Same(host.Services.GetRequiredService<IConfiguration>(), handle.PluginServices.GetService(typeof(IConfiguration)));
        Assert.Same(host.Services.GetRequiredService<IHostEnvironment>(), handle.PluginServices.GetService(typeof(IHostEnvironment)));
        Assert.Same(host.Services.GetRequiredService<IHostApplicationLifetime>(), handle.PluginServices.GetService(typeof(IHostApplicationLifetime)));

        await host.StartAsync();

        // 插件启动任务在插件容器内执行；ContextProbe 证明插件侧能解析白名单与自身服务。
        Assert.Equal(["startup-task"], ReadEvents(directory));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(directory, "context-probe.txt")));

        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task PluginLifetimeAwareServices_ReceiveHostStateChanges()
    {
        var (builder, state) = CreateBuilderWithPlugin("lifetime-aware", "register-lifetime-aware.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "lifetime-aware");

        var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();

        // 插件容器的生命周期感知组件必须与宿主组件一样收到状态变更。
        Assert.Equal(
            ["lifetime:Starting", "lifetime:Started", "lifetime:Stopping", "lifetime:Stopped"],
            ReadEvents(directory));
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task PluginLifetimeAwareServices_AreDetachedBeforePluginServicesAreReleased()
    {
        var (builder, state) = CreateBuilderWithPlugin("lifetime-detach", "register-lifetime-aware.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "lifetime-detach");

        var host = builder.BuildModularHost();
        await host.StartAsync();
        // 外部调用方保留 lifetime 引用：清理后它不能再把状态变更转发给插件对象。
        var lifetime = host.Services.GetRequiredService<ApplicationLifetime>();
        Assert.Equal(["lifetime:Starting", "lifetime:Started"], ReadEvents(directory));

        // 未走 Stop 的释放路径也必须在容器释放前退订。
        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Null(handle.PluginServices);

        lifetime.MoveTo(ApplicationState.Stopping);
        lifetime.MoveTo(ApplicationState.Stopped);
        Assert.Equal(["lifetime:Starting", "lifetime:Started"], ReadEvents(directory));
    }

    [Fact]
    public async Task PluginRegistrationsForHostOwnedContracts_AreDiscarded()
    {
        var (builder, state) = CreateBuilderWithPlugin("allowlist-conflict", "register-allowlist-conflict.on");
        var directory = Path.Combine(_root, "allowlist-conflict");

        var host = builder.BuildModularHost();
        await host.StartAsync();

        // 白名单契约由宿主独占：插件注册的 ILoggerFactory 与封闭 ILogger<T> 都必须被剔除。
        Assert.Equal("factory:host;logger:host",
            File.ReadAllText(Path.Combine(directory, "allowlist-conflict.txt")));

        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task PluginServices_AreInvisibleToOtherPlugins()
    {
        var provider = CreateLoadablePluginDirectory("plugin-foreign", "sample.plugin-foreign");
        var verifier = CreateLoadablePluginDirectory("plugin-verifier", "sample.plugin-verifier");
        SampleStartupPluginModule.WriteMarker(provider, "register-foreign-probe.on");
        SampleStartupPluginModule.WriteMarker(verifier, "verify-foreign-probe.on");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        Assert.Equal(2, state.AcceptedHandles.Count);

        var host = builder.BuildModularHost();
        // 每个被接受插件各持一个独立容器。
        Assert.NotSame(state.AcceptedHandles[0].PluginServices, state.AcceptedHandles[1].PluginServices);
        await host.StartAsync();

        // 正向对照：提供方自己必须能解析到自己注册的探针。
        Assert.Equal("present", File.ReadAllText(Path.Combine(provider, "foreign-owner.txt")));
        // 每个插件只解析到自己容器内的服务，看不到其他插件注册的探针。
        Assert.Equal("null", File.ReadAllText(Path.Combine(verifier, "foreign-probe.txt")));

        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task PluginServices_DisposedBeforeHostRootDisposal()
    {
        var (builder, state) = CreateBuilderWithPlugin("services-order", "register-dispose-file.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "services-order");
        builder.Services.AddSingleton(_ => new FileOrderProbe(Path.Combine(directory, "services-events.log")));

        var host = builder.BuildModularHost();
        _ = host.Services.GetRequiredService<FileOrderProbe>();
        await host.StartAsync();
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();

        // 插件服务容器必须先于宿主根 DI 释放。
        Assert.Equal(["plugin-service-disposed", "root"], ReadEvents(directory));
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, handle.Lifecycle.CleanupOutcome);
    }

    [Fact]
    public async Task DuplicateIdCopy_HasNoPluginServices()
    {
        CreateLoadablePluginDirectory("services-duplicate", "sample.services-duplicate");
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
    public async Task BuiltButNeverStarted_ReleasesPluginServices()
    {
        var (builder, state) = CreateBuilderWithPlugin("services-never-started", "register-dispose-file.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "services-never-started");

        var host = builder.BuildModularHost();
        // 未启动时模块 Initialize 不会解析探针；显式解析一次保证容器持有实例。
        _ = handle.PluginServices!.GetService(typeof(IDisposable));

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.Equal(["plugin-service-disposed"], ReadEvents(directory));
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task PluginServiceDisposeFailure_DoesNotBlockUnloadAndMarksCleanupFailed()
    {
        var (builder, state) = CreateBuilderWithPlugin("services-dispose-failure", "register-throwing-dispose.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var provider = new RecordingLoggerProvider();
        builder.Logging.AddProvider(provider);

        var host = builder.BuildModularHost();
        await host.StartAsync();

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            async () => await ((IAsyncDisposable)host).DisposeAsync());

        Assert.Contains("插件服务容器释放失败", exception.Message);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        Assert.Equal(PluginCleanupOutcome.Failed, handle.Lifecycle.CleanupOutcome);
        Assert.Throws<ObjectDisposedException>(() => host.Services);
        var failureLog = Assert.Single(provider.Entries, entry =>
            entry.Properties.TryGetValue("DiagnosticCode", out var code) && Equals(code, "plugin.runtime.services-dispose-failed"));
        Assert.Equal("sample.services-dispose-failure", failureLog.Properties["PluginId"]);
        Assert.Equal("System.InvalidOperationException", failureLog.Properties["ExceptionType"]);
    }

    [Fact]
    public async Task DisposeAsync_ReleasesAsyncOnlyPluginServices()
    {
        var (builder, state) = CreateBuilderWithPlugin("services-async-only", "register-async-dispose.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "services-async-only");

        var host = builder.BuildModularHost();
        _ = handle.PluginServices!.GetService(typeof(IAsyncDisposable));

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.Equal(["async-service-disposed"], ReadEvents(directory));
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForPendingPluginServiceReleaseBeforeRootDisposal()
    {
        var directory = CreateLoadablePluginDirectory("services-async-pending", "sample.services-async-pending");
        PluginDescriptor descriptor = new("sample.services-async-pending", "1.0.0", directory, "sample.dll", [], []);

        var order = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(_ => new RootProbe(order));
        using var host = builder.Build();

        var handle = new StartupPluginLoadHandle(
            descriptor, new StartupPluginLoadContext(Path.Combine(directory, "sample.dll"), []), [],
            new PluginLifecycleStateMachine(descriptor.Id));
        var probe = new SuspendedAsyncContainer(order);
        handle.AttachPluginServices(probe);
        var state = new StartupPluginState();
        state.Add(new PluginCatalog([descriptor], []), new StartupPluginRuntime([handle]), []);

        var wrapper = new PluginAwareHost(host, state);
        _ = host.Services.GetRequiredService<RootProbe>();

        var first = Task.Run(async () => await ((IAsyncDisposable)wrapper).DisposeAsync());
        Task? second = null;
        try
        {
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 插件容器释放仍未完成：根 DI 不得先释放，句柄也不得提前迁移。
            Assert.Empty(order);
            Assert.Equal(PluginLifecyclePhase.Loaded, handle.Lifecycle.Phase);

            // 专用线程上的第二个清理调用必须等待同一次清理结束，而不是提前返回。
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            second = Task.Factory.StartNew(() =>
            {
                secondStarted.TrySetResult();
                ((IDisposable)wrapper).Dispose();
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
    public void PluginServiceContainerBuildFailure_RollsBackBuiltContainersAndKeepsAllHandlesUnloaded()
    {
        // 目录按名称排序发现：两个可建容器排在前，失败容器排在最后，回滚循环必须真正进入。
        _ = CreateLoadablePluginDirectory("container-a-ok", "sample.container-a-ok");
        _ = CreateLoadablePluginDirectory("container-b-ok", "sample.container-b-ok");
        var bad = CreateLoadablePluginDirectory("container-z-bad", "sample.container-z-bad");
        SampleStartupPluginModule.WriteMarker(bad, "register-missing-dependency.on");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        Assert.Equal(3, state.AcceptedHandles.Count);

        // ValidateOnBuild 在宿主构建阶段暴露插件缺失依赖，而不是推迟到首次解析。
        var exception = Assert.ThrowsAny<Exception>(() => builder.BuildModularHost());
        Assert.Contains("MissingPluginDependency", exception.ToString());

        // 构建失败后宿主与已建容器全部回滚：句柄不得残留服务入口，且全部完成卸载。
        Assert.All(state.AllHandles, handle =>
        {
            Assert.Null(handle.PluginServices);
            Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        });
    }

    [Fact]
    public void BuildServiceContainers_RollsBackBuiltContainersInReverseOrderBeforeRethrowing()
    {
        var directory = CreateLoadablePluginDirectory("services-rollback", "sample.services-rollback");
        var order = new List<string>();
        var first = CreateHandleWithContainer("first", new RecordingModuleContainer(order, "first"));
        var second = CreateHandleWithContainer("second", new RecordingModuleContainer(order, "second"));
        var failing = CreateHandleWithContainer("failing", new FailingModuleContainer());
        using var host = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder().Build();

        PluginDescriptor descriptor = new("sample.services-rollback", "1.0.0", directory, "sample.dll", [], []);
        var state = new StartupPluginState();
        state.Add(new PluginCatalog([descriptor], []), new StartupPluginRuntime([first, second, failing]), []);
        var registry = new PluginServiceRegistry();

        try
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => state.BuildServiceContainers(host.Services, registry));

            Assert.Contains("插件服务容器构建失败", exception.Message);
            // 逆序释放：后建先释放；失败容器从未构建，不应出现在释放序列中。
            Assert.Equal(["release:second", "release:first"], order);
            // 未完成登记：注册表不得残留半成品映射（模块映射与容器列表都为空）。
            Assert.Empty(registry.Containers);
            Assert.Null(registry.ProviderFor(first.Modules[0]));
            Assert.All([first, second, failing], handle => Assert.Null(handle.PluginServices));
        }
        finally
        {
            state.Dispose();
        }

        Assert.All([first, second, failing], handle =>
            Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase));

        StartupPluginLoadHandle CreateHandleWithContainer(string id, IPluginModuleContainer container)
        {
            var handle = new StartupPluginLoadHandle(
                new PluginDescriptor($"sample.{id}", "1.0.0", directory, "sample.dll", [], []),
                new StartupPluginLoadContext(Path.Combine(directory, "sample.dll"), []),
                [new SampleStartupPluginModule()],
                new PluginLifecycleStateMachine(id));
            handle.AttachModuleContainer(container);
            return handle;
        }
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
    public async Task ConcurrentCleanupFailure_BothCallersObserveSameFailedOutcome()
    {
        using var gate = new ManualResetEventSlim(false);
        var blocking = new FailingBlockingDisposable(gate);
        var (builder, state) = CreateBuilderWithPlugin("concurrent-failure", "register-dispose-file.on");
        var handle = Assert.Single(state.AcceptedHandles);
        var directory = Path.Combine(_root, "concurrent-failure");
        builder.Services.AddSingleton<IDisposable>(_ => blocking);
        var host = builder.BuildModularHost();
        await host.StartAsync();
        _ = host.Services.GetRequiredService<IDisposable>();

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
        Assert.Equal(["plugin-service-disposed"], ReadEvents(directory));
        Assert.Equal(PluginCleanupOutcome.Failed, handle.Lifecycle.CleanupOutcome);
        Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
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

        // 句柄同时持有释放会抛异常的插件服务容器：容器与 ALC 两处失败都必须保留。
        throwing.AttachPluginServices(new ThrowingServiceContainer());

        // 反向遍历：throwing 先执行并失败，normal 必须继续完成卸载。
        var runtime = new StartupPluginRuntime([normal, throwing]);

        var exception = Assert.Throws<AggregateException>(() => runtime.Dispose());

        var handleFailure = Assert.IsType<AggregateException>(Assert.Single(exception.InnerExceptions));
        Assert.Collection(
            handleFailure.InnerExceptions,
            inner => Assert.Contains("插件服务容器释放失败", inner.ToString()),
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

    private sealed class FileOrderProbe(string path) : IDisposable
    {
        public void Dispose()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.AppendAllText(path, "root" + Environment.NewLine);
                    return;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException && attempt < 5)
                {
                    Thread.Sleep(10);
                }
            }
        }
    }

    private sealed class ThrowingServiceContainer : IPluginServiceContainer
    {
        public object? GetService(Type serviceType) => null;

        public void Dispose()
            => throw new InvalidOperationException("插件服务容器释放失败（测试注入）。");

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SuspendedAsyncContainer(List<string> order) : IPluginServiceContainer
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? GetService(Type serviceType) => null;

        public void Dispose()
            => throw new InvalidOperationException("挂起场景不应执行同步释放。");

        public async ValueTask DisposeAsync()
        {
            Entered.TrySetResult();
            await Gate.Task.ConfigureAwait(false);
            order.Add("plugin");
        }
    }

    private sealed class RecordingModuleContainer(List<string> order, string name) : IPluginModuleContainer
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public IPluginServiceContainer Build(IServiceProvider hostServices)
            => new RecordingServiceContainer(order, name);
    }

    private sealed class FailingModuleContainer : IPluginModuleContainer
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public IPluginServiceContainer Build(IServiceProvider hostServices)
            => throw new InvalidOperationException("插件服务容器构建失败（测试注入）。");
    }

    private sealed class RecordingServiceContainer(List<string> order, string name) : IPluginServiceContainer
    {
        public object? GetService(Type serviceType) => null;

        public void Dispose() => order.Add($"release:{name}");

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static string[] ReadEvents(string directory)
    {
        var path = Path.Combine(directory, "services-events.log");
        return File.Exists(path)
            ? File.ReadAllLines(path).Where(line => line.Length > 0).ToArray()
            : [];
    }
}
