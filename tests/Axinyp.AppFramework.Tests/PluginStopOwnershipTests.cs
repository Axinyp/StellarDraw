using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Tests;

/// <summary>批次 1 验收：停止入口单一所有权与内部状态快照。</summary>
public sealed class PluginStopOwnershipTests
{
    [Fact]
    public async Task ConcurrentStop_CallsHostStopOnce_AndAllCallersShareConclusion()
    {
        var probe = new StopProbeHost();
        var wrapper = new PluginAwareHost(probe, new StartupPluginState());

        var stops = Enumerable.Range(0, 10).Select(_ => wrapper.StopAsync()).ToArray();
        await probe.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, probe.StopCount);

        probe.Release.TrySetResult();
        await Task.WhenAll(stops).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, probe.StopCount);
    }

    [Fact]
    public async Task CallerCancellation_OnlyStopsWaiting_DoesNotCancelStopOperation()
    {
        var probe = new StopProbeHost();
        var wrapper = new PluginAwareHost(probe, new StartupPluginState());
        using var cts = new CancellationTokenSource();

        var waiting = wrapper.StopAsync(cts.Token);
        await probe.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(probe.StopReleased);
        Assert.Equal(CancellationToken.None, probe.LastStopToken);

        probe.Release.TrySetResult();
        await wrapper.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, probe.StopCount);
    }

    [Fact]
    public async Task StopFailure_IsReplayedToEveryCaller_WithoutReexecution()
    {
        var failure = new InvalidOperationException("停止失败（测试注入）。");
        var probe = new StopProbeHost(_ => throw failure);
        var wrapper = new PluginAwareHost(probe, new StartupPluginState());

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.StopAsync());
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.StopAsync());

        Assert.Same(failure, first);
        Assert.Same(failure, second);
        Assert.Equal(1, probe.StopCount);
    }

    [Fact]
    public async Task StopReenteredFromHostedService_DoesNotDeadlock()
    {
        PluginAwareHost? wrapper = null;
        var probe = new StopProbeHost(async _ =>
        {
            await wrapper!.StopAsync();
        });
        wrapper = new PluginAwareHost(probe, new StartupPluginState());

        await wrapper.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, probe.StopCount);
    }

    [Fact]
    public async Task DisposeAsync_DuringStop_WaitsForStopConclusionBeforeCleanup()
    {
        var order = new List<string>();
        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new StopProbeHost(async _ =>
        {
            lock (order) order.Add("stop-start");
            await stopGate.Task;
            lock (order) order.Add("stop-end");
        }, () =>
        {
            lock (order) order.Add("dispose");
        });
        var wrapper = new PluginAwareHost(probe, new StartupPluginState());

        var stop = wrapper.StopAsync();
        await probe.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var dispose = ((IAsyncDisposable)wrapper).DisposeAsync().AsTask();

        await Task.Delay(200);
        Assert.False(dispose.IsCompleted);
        Assert.DoesNotContain("dispose", order);

        stopGate.TrySetResult();
        await Task.WhenAll(stop, dispose).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["stop-start", "stop-end", "dispose"], order);
        Assert.Equal(1, probe.StopCount);
    }

    [Fact]
    public async Task DisposeInsideStop_DoesNotWaitForItself()
    {
        PluginAwareHost? wrapper = null;
        var probe = new StopProbeHost(async _ =>
        {
            await ((IAsyncDisposable)wrapper!).DisposeAsync();
        });
        wrapper = new PluginAwareHost(probe, new StartupPluginState());

        await wrapper.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, probe.StopCount);
        Assert.Equal(1, probe.DisposeCount);
    }

    [Fact]
    public async Task StopAfterDispose_ThrowsObjectDisposed()
    {
        var probe = new StopProbeHost();
        var wrapper = new PluginAwareHost(probe, new StartupPluginState());
        wrapper.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => wrapper.StopAsync());
    }

    [Fact]
    public void StateSnapshot_ReflectsLifecycleFacts_WithoutExposingInstances()
    {
        // AssemblyDependencyResolver 要求入口程序集真实存在；借用框架程序集建立 ALC 即可。
        var entryAssembly = typeof(PluginAwareHost).Assembly.Location;
        var descriptor = new PluginDescriptor(
            "snapshot.plugin", "1.2.3", Path.GetDirectoryName(entryAssembly)!, entryAssembly, [], []);
        var handle = new StartupPluginLoadHandle(
            descriptor,
            new StartupPluginLoadContext(entryAssembly, []),
            [],
            new PluginLifecycleStateMachine(descriptor.Id));
        var state = new StartupPluginState();
        state.Add(new PluginCatalog([descriptor], []), new StartupPluginRuntime([handle]), []);

        var snapshot = Assert.Single(state.CreateSnapshots());
        Assert.Equal("snapshot.plugin", snapshot.PluginId);
        Assert.Equal("1.2.3", snapshot.Version);
        Assert.True(snapshot.Accepted);
        Assert.Equal(PluginLifecyclePhase.Loaded, snapshot.Phase);
        Assert.Equal(PluginStartupStatus.Pending, snapshot.StartupResult.Status);
        Assert.Equal(PluginStopOutcome.NotStopped, snapshot.StopOutcome);
        Assert.Equal(PluginCleanupOutcome.NotDisposed, snapshot.CleanupOutcome);

        handle.Lifecycle.MarkActive();
        handle.Lifecycle.MarkStopRequested();
        handle.Lifecycle.MarkStopped(PluginStopOutcome.Failed);

        snapshot = Assert.Single(state.CreateSnapshots());
        Assert.Equal(PluginLifecyclePhase.Stopped, snapshot.Phase);
        Assert.Equal(PluginStartupStatus.Succeeded, snapshot.StartupResult.Status);
        Assert.Equal(PluginStopOutcome.Failed, snapshot.StopOutcome);
    }

    private sealed class StopProbeHost : IHost
    {
        private readonly Func<CancellationToken, Task> _stop;
        private readonly Action? _onDispose;
        private int _stopCount;
        private int _disposeCount;

        public StopProbeHost(Func<CancellationToken, Task>? stop = null, Action? onDispose = null)
        {
            _stop = stop ?? (_ => StopReleased ? Task.CompletedTask : Release.Task);
            _onDispose = onDispose;
        }

        public TaskCompletionSource StopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool StopReleased => Release.Task.IsCompleted;

        public CancellationToken LastStopToken { get; private set; }

        public int StopCount => Volatile.Read(ref _stopCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _stopCount);
            LastStopToken = cancellationToken;
            StopStarted.TrySetResult();
            return _stop(cancellationToken);
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            _onDispose?.Invoke();
        }
    }
}
