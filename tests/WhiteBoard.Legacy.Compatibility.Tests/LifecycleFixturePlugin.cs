using System.IO;
using System.Windows;
using System.Windows.Controls;
using WhiteBoard.Contracts.Plugin;
using WhiteBoard.Contracts.Wpf;

namespace WhiteBoard.Legacy.Compatibility.Tests;

/// <summary>
/// 由 Compatibility test assembly 作为 collectible artifact 加载的受控 plugin。
/// 它通过进程级测试环境仅记录生命周期事件和注入单一失败点，绝不模拟 legacy 领域行为。
/// </summary>
public sealed class LifecycleFixturePlugin : IWhiteboardWpfPlugin
{
    internal const string FailureStageEnvironmentVariable = "STELLARDRAW_COMPATIBILITY_FIXTURE_FAILURE";
    internal const string EventLogEnvironmentVariable = "STELLARDRAW_COMPATIBILITY_FIXTURE_EVENTS";

    public string PluginId => "test.compatibility.lifecycle-fixture";

    public string Version => "1.0.0";

    public Task InitializeAsync(IPluginMessageBus bus, IHostCapabilities host, CancellationToken ct)
    {
        Record("initialize");
        ThrowIfConfigured("Initialize");
        return Task.CompletedTask;
    }

    public IPluginViewHandle CreateView()
    {
        Record("create");
        ThrowIfConfigured("Create");
        return new LifecycleFixtureViewHandle();
    }

    public Task StartAsync(CancellationToken ct)
    {
        Record("start");
        ThrowIfConfigured("Start");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        Record("stop");
        ThrowIfConfigured("Stop");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Record("plugin-dispose");
        ThrowIfConfigured("PluginDispose");
        return ValueTask.CompletedTask;
    }

    private static void Record(string lifecycleEvent)
    {
        var eventLogPath = Environment.GetEnvironmentVariable(EventLogEnvironmentVariable)
            ?? throw new InvalidOperationException("Lifecycle fixture event log has not been configured.");
        File.AppendAllText(eventLogPath, $"{lifecycleEvent}{Environment.NewLine}");
    }

    private static void ThrowIfConfigured(string stage)
    {
        if (string.Equals(
            Environment.GetEnvironmentVariable(FailureStageEnvironmentVariable),
            stage,
            StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Lifecycle fixture failed at {stage}.");
        }
    }

    private sealed class LifecycleFixtureViewHandle : IPluginViewHandle
    {
        public string PluginId => "test.compatibility.lifecycle-fixture";

        public FrameworkElement View { get; } = new Border();

        public Task DetachAsync(CancellationToken ct)
        {
            Record("detach");
            ThrowIfConfigured("Detach");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Record("view-dispose");
            ThrowIfConfigured("ViewDispose");
            return ValueTask.CompletedTask;
        }
    }
}
