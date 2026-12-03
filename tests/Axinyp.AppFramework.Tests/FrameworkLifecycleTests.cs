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
