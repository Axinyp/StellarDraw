using Axinyp.AppFramework.Abstractions.Diagnostics;
namespace Axinyp.AppFramework.Tests;

public sealed class FrameworkLifecycleTests
{
    [Fact]
    public async Task StartAndStop_RunsModulesStartupTasksAndLifetimeAwareServicesInDefinedOrder()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new SecondModule(events));

        using var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();

        Assert.Equal(
        [
            "state:Starting",
            "initialize:first",
            "initialize:second",
            "task:first",
            "task:second",
            "start:first",
            "start:second",
            "state:Started",
            "state:Stopping",
            "stop:second",
            "stop:first",
            "state:Stopped"
        ], events);
    }

    [Fact]
    public async Task StartAndStop_LogsStateModuleAndStartupTaskTypes()
    {
        var events = new List<string>();
        var loggerProvider = new RecordingLoggerProvider();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(loggerProvider);
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new SecondModule(events));

        using var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();

        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "FrameworkStarting" &&
            entry.LogLevel == LogLevel.Information &&
            Equals(entry.Properties["ApplicationState"], ApplicationState.Starting));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "ModuleInitializing" &&
            Equals(entry.Properties["ModuleType"], typeof(FirstModule).FullName));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "StartupTaskExecuting" &&
            Equals(entry.Properties["StartupTaskType"], typeof(RecordingStartupTask).FullName));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "ModuleStopping" &&
            Equals(entry.Properties["ModuleType"], typeof(SecondModule).FullName));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "FrameworkStopped" &&
            Equals(entry.Properties["ApplicationState"], ApplicationState.Stopped));
    }

    [Fact]
    public async Task Start_FailureStopsInitializedModulesInReverseOrder()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new FailingStartModule(events));

        using var host = builder.BuildModularHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Equal(
        [
            "state:Starting",
            "initialize:first",
            "initialize:failing",
            "task:first",
            "start:first",
            "start:failing",
            "stop:failing",
            "stop:first"
        ], events);
    }

    [Fact]
    public async Task Start_FailureLogsModuleTypeAndOriginalExceptionBeforeRollback()
    {
        var events = new List<string>();
        var loggerProvider = new RecordingLoggerProvider();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(loggerProvider);
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new FailingStartModule(events));

        using var host = builder.BuildModularHost();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        var failure = Assert.Single(loggerProvider.Entries, entry => entry.EventId.Name == "StartupFailed");
        Assert.Equal(LogLevel.Error, failure.LogLevel);
        Assert.Same(exception, failure.Exception);
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.EventId.Name == "ModuleStopping" &&
            entry.Properties.TryGetValue("ModuleType", out var moduleType) &&
            Equals(moduleType, typeof(FailingStartModule).FullName));
    }

    [Fact]
    public async Task Stop_WhenLifetimeAwareSubscriberThrows_StillStopsModulesAndNotifiesRemainingSubscribers()
    {
        var events = new List<string>();
        var loggerProvider = new RecordingLoggerProvider();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(loggerProvider);
        builder.AddModularHosting()
            .AddModule(new ThrowingLifetimeAwareModule(events))
            .AddModule(new SecondObserverModule(events));

        using var host = builder.BuildModularHost();
        await host.StartAsync();
        await host.StopAsync();

        // 订阅者在 Stopping 上抛异常：模块仍必须被停止，后续订阅者仍要收到通知。
        Assert.Contains("stop:throwing-aware", events);
        Assert.Contains("stop:second-observer", events);
        Assert.Contains("observer:Stopping", events);
        Assert.Contains("observer:Stopped", events);

        var isolation = Assert.Single(loggerProvider.Entries, entry =>
            entry.EventId.Name == "StateSubscriberFailed" &&
            Equals(entry.Properties.TryGetValue("ApplicationState", out var state) ? state : null,
                ApplicationState.Stopping));
        Assert.Equal(LogLevel.Error, isolation.LogLevel);
        Assert.IsType<InvalidOperationException>(isolation.Exception);
    }

    [Fact]
    public async Task Start_InitializeFailure_StopsOnlyModulesInitializedBeforeFailure()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new FailingInitializeModule(events));

        using var host = builder.BuildModularHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        // 失败模块未被加入回滚列表：只有先前初始化成功的模块被停止。
        Assert.Equal(
        [
            "state:Starting",
            "initialize:first",
            "initialize:failing-init",
            "stop:first"
        ], events);
    }

    [Fact]
    public async Task Start_StartupTaskFailure_RollsBackInitializedModulesThatNeverStarted()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new ThrowingTaskModule(events));

        using var host = builder.BuildModularHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Equal(
        [
            "state:Starting",
            "initialize:first",
            "initialize:throwing-task",
            "task:first",
            "task:throwing-task",
            "stop:throwing-task",
            "stop:first"
        ], events);
    }

    [Fact]
    public async Task Start_StartFailure_RollsBackInitializedModulesIncludingUnstartedOnes()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new FailingSecondModule(events))
            .AddModule(new MiddleModule(events));

        using var host = builder.BuildModularHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        // middle 从未执行 StartAsync，但已初始化，必须参与回滚。
        Assert.Equal(
        [
            "state:Starting",
            "initialize:first",
            "initialize:failing-second",
            "initialize:middle",
            "task:first",
            "start:first",
            "start:failing-second",
            "stop:middle",
            "stop:failing-second",
            "stop:first"
        ], events);
    }

    [Fact]
    public async Task Start_FailureLoggingThrows_StillRollsBackAndPreservesOriginalException()
    {
        var events = new List<string>();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ThrowingOnEventLoggerProvider(1030));
        builder.AddModularHosting()
            .AddModule(new FirstModule(events))
            .AddModule(new FailingStartModule(events));

        using var host = builder.BuildModularHost();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Equal("Expected startup failure.", exception.Message);
        Assert.Contains("stop:first", events);
    }

    [Fact]
    public async Task Diagnostics_CapturesOrderedReadOnlyValuesWithoutStartingModules()
    {
        var events = new List<string>();
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddModularHosting()
            .AddModule(new SecondModule(events)).AddModule(new FirstModule(events));
        using var host = builder.BuildModularHost();
        var diagnostics = Assert.Single(host.Services.GetServices<IFrameworkDiagnostics>());
        var before = diagnostics.Capture();
        Assert.Empty(events);
        Assert.Equal(ApplicationState.Created, before.State);
        Assert.Equal(new FrameworkStartupSnapshot("Pending", 0, null), before.Startup);
        Assert.Equal(TimeSpan.Zero, before.CapturedAtUtc.Offset);
        Assert.Empty(before.Plugins);
        Assert.Empty(before.DiscoveryFailures);
        Assert.Equal([typeof(FirstModule).FullName, typeof(SecondModule).FullName],
            before.Modules.Select(module => module.ModuleType));
        var second = before.Modules[1];
        Assert.Equal(nameof(SecondModule), second.Id);
        Assert.Equal(typeof(FirstModule).FullName, Assert.Single(second.Dependencies));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)second.Dependencies).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<ModuleDiagnosticsSnapshot>)before.Modules).Clear());

        await host.StartAsync();
        var running = diagnostics.Capture();
        await host.StopAsync();
        var stopped = diagnostics.Capture();
        Assert.Equal(ApplicationState.Started, running.State);
        Assert.Equal(new FrameworkStartupSnapshot("Completed", 2, null), running.Startup);
        Assert.Equal(ApplicationState.Stopped, stopped.State);
        Assert.Equal(running.Startup, stopped.Startup);
        Assert.Equal("Pending", before.Startup.Stage);
    }

    [Theory]
    [InlineData("Initialize", 0)]
    [InlineData("StartupTask", 1)]
    [InlineData("Start", 1)]
    public async Task Diagnostics_PreservesFailureStageAndCompletedTasksAfterRollback(string stage, int completed)
    {
        var events = new List<string>();
        var builder = Host.CreateApplicationBuilder();
        IModule failing = stage switch
        {
            "Initialize" => new FailingInitializeModule(events),
            "StartupTask" => new ThrowingTaskModule(events),
            _ => new FailingStartModule(events),
        };
        builder.AddModularHosting().AddModule(new FirstModule(events)).AddModule(failing);
        using var host = builder.BuildModularHost();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        var report = host.Services.GetRequiredService<IFrameworkDiagnostics>().Capture();
        Assert.Equal(new FrameworkStartupSnapshot(stage, completed, exception.GetType().FullName), report.Startup);
        Assert.DoesNotContain(exception.Message, System.Text.Json.JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task Diagnostics_RecordsPreflightFailureBeforeLifecycleStarts()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddModule(new FirstModule([]));
        using var host = builder.Build(); // 刻意绕过 BuildModularHost，触发暂存模块校验。
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        var snapshot = host.Services.GetRequiredService<IFrameworkDiagnostics>().Capture();
        Assert.Equal(ApplicationState.Created, snapshot.State);
        Assert.Equal(new FrameworkStartupSnapshot("Initialize", 0, typeof(InvalidOperationException).FullName),
            snapshot.Startup);
        Assert.Empty(snapshot.Modules);
    }

    [Fact]
    public async Task Diagnostics_WhileTaskIsPending_DoesNotBlockOrReexecuteIt()
    {
        var builder = Host.CreateApplicationBuilder().AddModularHosting();
        var pending = new PendingStartupTask();
        builder.Services.AddSingleton<IStartupTask>(pending);
        using var host = builder.BuildModularHost();
        var diagnostics = host.Services.GetRequiredService<IFrameworkDiagnostics>();
        var start = host.StartAsync();
        try
        {
            await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var report = await Task.Run(diagnostics.Capture).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ApplicationState.Starting, report.State);
            Assert.Equal(new FrameworkStartupSnapshot("StartupTask", 0, null), report.Startup);
        }
        finally
        {
            pending.Resume.TrySetResult();
            await start;
        }
        Assert.Equal(1, pending.Calls);
        Assert.Equal(1, diagnostics.Capture().Startup.CompletedTaskCount);
        await host.StopAsync();
    }

    private sealed class PendingStartupTask : IStartupTask
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }

        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            Calls++;
            Entered.TrySetResult();
            return Resume.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class FirstModule(List<string> events) : TestModule(events, "first")
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            services.AddSingleton<IStartupTask>(new RecordingStartupTask(Events, "first"));
            services.AddSingleton<IApplicationLifetimeAware>(new RecordingLifetimeAware(Events));
        }
    }

    private sealed class SecondModule(List<string> events) : TestModule(events, "second"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(SecondModule), [typeof(FirstModule)]);

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
            => services.AddSingleton<IStartupTask>(new RecordingStartupTask(Events, "second"));
    }

    private sealed class FailingStartModule(List<string> events) : TestModule(events, "failing"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(FailingStartModule), [typeof(FirstModule)]);

        public override Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add("start:failing");
            throw new InvalidOperationException("Expected startup failure.");
        }
    }

    private sealed class FailingInitializeModule(List<string> events) : TestModule(events, "failing-init")
    {
        public override Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add("initialize:failing-init");
            throw new InvalidOperationException("Expected initialize failure.");
        }
    }

    private sealed class ThrowingTaskModule(List<string> events) : TestModule(events, "throwing-task"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(ThrowingTaskModule), [typeof(FirstModule)]);

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
            => services.AddSingleton<IStartupTask>(new ThrowingStartupTask(Events));
    }

    private sealed class FailingSecondModule(List<string> events) : TestModule(events, "failing-second"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(FailingSecondModule), [typeof(FirstModule)]);

        public override Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add("start:failing-second");
            throw new InvalidOperationException("Expected startup failure.");
        }
    }

    private sealed class MiddleModule(List<string> events) : TestModule(events, "middle"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(MiddleModule), [typeof(FailingSecondModule)]);
    }

    private abstract class TestModule(List<string> events, string name) : IModule, IAsyncModuleLifecycle
    {
        protected List<string> Events { get; } = events;

        public virtual void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }

        public virtual Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add($"initialize:{name}");
            return Task.CompletedTask;
        }

        public virtual Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add($"start:{name}");
            return Task.CompletedTask;
        }

        public Task StopAsync(ModuleContext context, CancellationToken cancellationToken)
        {
            Events.Add($"stop:{name}");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingStartupTask(List<string> events, string name) : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            events.Add($"task:{name}");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingStartupTask(List<string> events) : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            events.Add("task:throwing-task");
            throw new InvalidOperationException("Expected startup task failure.");
        }
    }

    private sealed class ThrowingOnEventLoggerProvider(int throwingEventId) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger(throwingEventId);

        public void Dispose() { }

        private sealed class ThrowingLogger(int throwingEventId) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id == throwingEventId)
                    throw new InvalidOperationException("日志写入失败（测试注入）。");
            }
        }
    }

    private sealed class RecordingLifetimeAware(List<string> events) : IApplicationLifetimeAware
    {
        public void OnStateChanged(ApplicationState state) => events.Add($"state:{state}");
    }

    private sealed class ThrowingLifetimeAwareModule(List<string> events) : TestModule(events, "throwing-aware")
    {
        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
            => services.AddSingleton<IApplicationLifetimeAware>(new ThrowingOnStoppingAware());
    }

    private sealed class SecondObserverModule(List<string> events)
        : TestModule(events, "second-observer"), IModuleDescriptorProvider
    {
        public ModuleDescriptor GetDescriptor()
            => new(nameof(SecondObserverModule), [typeof(ThrowingLifetimeAwareModule)]);

        public override void ConfigureServices(IServiceCollection services, IConfiguration configuration)
            => services.AddSingleton<IApplicationLifetimeAware>(new PrefixedLifetimeAware(Events));
    }

    private sealed class ThrowingOnStoppingAware : IApplicationLifetimeAware
    {
        public void OnStateChanged(ApplicationState state)
        {
            if (state == ApplicationState.Stopping)
                throw new InvalidOperationException("Expected lifetime subscriber failure.");
        }
    }

    private sealed class PrefixedLifetimeAware(List<string> events) : IApplicationLifetimeAware
    {
        public void OnStateChanged(ApplicationState state) => events.Add($"observer:{state}");
    }
}
