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

    private static readonly SemaphoreSlim LifecycleFixtureEnvironmentGate = new(1, 1);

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
            File.Delete(eventLogPath);
            LifecycleFixtureEnvironmentGate.Release();
        }
    }

    private static IReadOnlyList<string> ReadLifecycleEvents(string eventLogPath) =>
        File.ReadAllLines(eventLogPath, System.Text.Encoding.UTF8)
            .Where(static lifecycleEvent => !string.IsNullOrWhiteSpace(lifecycleEvent))
            .ToArray();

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
