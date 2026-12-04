using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Axinyp.AppFramework.Tests;

/// <summary>
/// 「可成功加载的启动期插件」fixture：插件相关测试会把本测试程序集复制进插件目录
/// 作为入口程序集，本类型即其中唯一公开的 <see cref="IModule"/> 实现。
/// 生命周期行为由插件目录中的标记文件驱动，避免为每种失败场景引入新的模块类型。
/// </summary>
public sealed class SampleStartupPluginModule : IModule, IAsyncModuleLifecycle
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        if (File.Exists(Marker("fail-configure-services.on")))
            throw new InvalidOperationException("插件模块 ConfigureServices 失败（测试注入）。");

        if (File.Exists(Marker("fail-startup-task.on")))
            services.AddSingleton<IStartupTask>(new ThrowingStartupTask());

        if (File.Exists(Marker("register-startup-task.on")))
            services.AddSingleton<IStartupTask>(new FileStartupTask());

        if (File.Exists(Marker("register-dispose-file.on")))
            services.AddSingleton<IDisposable>(_ => new FileDisposeProbe());

        if (File.Exists(Marker("register-throwing-dispose.on")))
            services.AddSingleton<IDisposable>(_ => new ThrowingDisposeProbe());

        if (File.Exists(Marker("register-async-dispose.on")))
            services.AddSingleton<IAsyncDisposable>(_ => new AsyncDisposeProbe());

        if (File.Exists(Marker("register-context-probe.on")))
            services.AddSingleton(_ => new ContextProbe());

        if (File.Exists(Marker("register-lifetime-aware.on")))
            services.AddSingleton<IApplicationLifetimeAware>(new LifetimeProbe());

        if (File.Exists(Marker("register-allowlist-conflict.on")))
        {
            services.AddSingleton<ILoggerFactory>(new ConflictingLoggerFactory());
            services.AddSingleton<ILogger<ConflictingLoggerTarget>>(new ConflictingLogger());
        }

        if (File.Exists(Marker("register-foreign-probe.on")))
            services.AddSingleton<IDisposable>(new PluginForeignProbe());

        if (File.Exists(Marker("register-missing-dependency.on")))
            services.AddSingleton<MissingDependencyProbe>();
    }

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-initialize.on")))
            throw new InvalidOperationException("插件模块 Initialize 失败（测试注入）。");

        // 服务只能在插件容器内解析：把探针实例提前创建，确保容器释放时会执行它们的 Dispose。
        if (File.Exists(Marker("register-dispose-file.on")))
            _ = context.Services.GetService(typeof(IDisposable));
        if (File.Exists(Marker("register-throwing-dispose.on")))
            _ = context.Services.GetService(typeof(IDisposable));
        if (File.Exists(Marker("register-async-dispose.on")))
            _ = context.Services.GetService(typeof(IAsyncDisposable));
        if (File.Exists(Marker("register-context-probe.on")))
            ((ContextProbe)context.Services.GetService(typeof(ContextProbe))!).Verify(context.Services);
        if (File.Exists(Marker("register-allowlist-conflict.on")))
        {
            var factory = context.Services.GetService(typeof(ILoggerFactory));
            var logger = context.Services.GetService(typeof(ILogger<ConflictingLoggerTarget>));
            File.WriteAllText(Marker("allowlist-conflict.txt"),
                $"factory:{DescribeAllowlistResolution(factory, typeof(ConflictingLoggerFactory))};" +
                $"logger:{DescribeAllowlistResolution(logger, typeof(ConflictingLogger))}");
        }
        if (File.Exists(Marker("register-foreign-probe.on")))
        {
            var own = context.Services.GetService(typeof(IDisposable));
            File.WriteAllText(Marker("foreign-owner.txt"), own is null ? "null" : "present");
        }
        if (File.Exists(Marker("verify-foreign-probe.on")))
        {
            // IDisposable 的 Type 身份跨 ALC 共享：若两个插件共用宿主/同一容器，
            // 这里会解析到另一个插件注册的实例；null 才证明容器独立。
            var foreign = context.Services.GetService(typeof(IDisposable));
            File.WriteAllText(Marker("foreign-probe.txt"), foreign is null ? "null" : "visible");
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-start.on")))
            throw new InvalidOperationException("插件模块 Start 失败（测试注入）。");
        return Task.CompletedTask;
    }

    public Task StopAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        if (File.Exists(Marker("fail-stop.on")))
            throw new InvalidOperationException("插件模块 Stop 失败（测试注入）。");
        return Task.CompletedTask;
    }

    internal static string Marker(string name)
        => Path.Combine(Path.GetDirectoryName(typeof(SampleStartupPluginModule).Assembly.Location)!, name);

    private static string DescribeAllowlistResolution(object? resolved, Type pluginImplementation)
        => resolved is null ? "missing" : resolved.GetType() == pluginImplementation ? "plugin" : "host";

    internal static void WriteMarker(string directory, string name)
        => File.WriteAllText(Path.Combine(directory, name), "1");

    internal static void AppendEvent(string line)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.AppendAllText(Marker("services-events.log"), line + Environment.NewLine);
                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException && attempt < 5)
            {
                Thread.Sleep(10);
            }
        }
    }

    private sealed class ThrowingStartupTask : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("插件 StartupTask 失败（测试注入）。");
    }

    private sealed class FileStartupTask : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken)
        {
            AppendEvent("startup-task");
            return Task.CompletedTask;
        }
    }

    private sealed class FileDisposeProbe : IDisposable
    {
        public void Dispose() => AppendEvent("plugin-service-disposed");
    }

    private sealed class ThrowingDisposeProbe : IDisposable
    {
        public void Dispose()
            => throw new InvalidOperationException("插件服务容器释放失败（测试注入）。");
    }

    private sealed class AsyncDisposeProbe : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            AppendEvent("async-service-disposed");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ContextProbe
    {
        public void Verify(IServiceProvider services)
        {
            // IHost 属于宿主根容器且不在白名单：插件侧必须解析不到，证明隔离而非仅转发。
            var ok = services.GetService(typeof(ILoggerFactory)) is not null
                && services.GetService(typeof(ILogger<ContextProbe>)) is not null
                && services.GetService(typeof(IConfiguration)) is not null
                && services.GetService(typeof(IHostEnvironment)) is not null
                && services.GetService(typeof(IHostApplicationLifetime)) is not null
                && services.GetService(typeof(IHost)) is null
                && services.GetService(typeof(ContextProbe)) is not null;
            File.WriteAllText(Marker("context-probe.txt"), ok ? "ok" : "missing");
        }
    }

    private sealed class LifetimeProbe : IApplicationLifetimeAware
    {
        public void OnStateChanged(ApplicationState state) => AppendEvent($"lifetime:{state}");
    }

    private sealed class ConflictingLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new ConflictingLogger();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class ConflictingLogger : ILogger<ConflictingLoggerTarget>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class ConflictingLoggerTarget;

    private sealed class PluginForeignProbe : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class MissingPluginDependency;

    private sealed class MissingDependencyProbe(MissingPluginDependency dependency)
    {
        public MissingPluginDependency Dependency { get; } = dependency;
    }
}
