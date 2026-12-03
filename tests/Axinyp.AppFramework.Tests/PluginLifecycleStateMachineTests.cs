using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Tests;

public sealed class PluginLifecycleStateMachineTests
{
    private const string InvalidTransitionCode = "plugin.runtime.invalid-transition";
    private const string HostStartFailureCode = "plugin.runtime.host-start-failed";

    [Fact]
    public void FullChain_AdvancesThroughAllPhasesWithOutcomes()
    {
        var machine = Create(out var diagnostics);

        Assert.Equal(PluginLifecyclePhase.Loaded, machine.Phase);
        Assert.Equal(PluginStartupStatus.Pending, machine.StartupResult.Status);

        machine.MarkActive();
        Assert.Equal(PluginLifecyclePhase.Active, machine.Phase);
        Assert.Equal(PluginStartupStatus.Succeeded, machine.StartupResult.Status);

        machine.MarkStopRequested();
        Assert.Equal(PluginLifecyclePhase.StopRequested, machine.Phase);

        machine.MarkStopped(PluginStopOutcome.Completed);
        Assert.Equal(PluginLifecyclePhase.Stopped, machine.Phase);
        Assert.Equal(PluginStopOutcome.Completed, machine.StopOutcome);

        Assert.True(machine.TryMarkDisposed(PluginCleanupOutcome.Success));
        Assert.Equal(PluginLifecyclePhase.Disposed, machine.Phase);
        Assert.Equal(PluginCleanupOutcome.Success, machine.CleanupOutcome);

        Assert.True(machine.TryMarkUnloaded());
        Assert.Equal(PluginLifecyclePhase.Unloaded, machine.Phase);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void EntryTransition_FromIllegalPhase_ThrowsAndKeepsPhase()
    {
        var machine = Create(out var diagnostics);

        Assert.Throws<InvalidOperationException>(() => machine.MarkStopped(PluginStopOutcome.Completed));

        Assert.Equal(PluginLifecyclePhase.Loaded, machine.Phase);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(InvalidTransitionCode, diagnostic.Code);
        Assert.Equal(PluginLifecyclePhase.Loaded, diagnostic.From);
        Assert.Equal(PluginLifecyclePhase.Stopped, diagnostic.To);
    }

    [Fact]
    public void CleanupTransition_FromIllegalPhase_DoesNotThrowAndRecordsDiagnostic()
    {
        var machine = Create(out var diagnostics);

        Assert.False(machine.TryMarkUnloaded());

        Assert.Equal(PluginLifecyclePhase.Loaded, machine.Phase);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(InvalidTransitionCode, diagnostic.Code);
        Assert.Equal(PluginLifecyclePhase.Unloaded, diagnostic.To);
    }

    [Fact]
    public void RepeatedCleanup_OnlyFirstCallWins()
    {
        var machine = Create(out _);

        Assert.True(machine.TryMarkDisposed(PluginCleanupOutcome.Success));
        Assert.False(machine.TryMarkDisposed(PluginCleanupOutcome.Success));
        Assert.True(machine.TryMarkUnloaded());
        Assert.False(machine.TryMarkUnloaded());
        Assert.Equal(PluginLifecyclePhase.Unloaded, machine.Phase);
    }

    [Fact]
    public void ConcurrentDispose_OnlyOneCallWins()
    {
        var machine = Create(out _);
        var winners = 0;

        Parallel.For(0, 32, _ =>
        {
            if (machine.TryMarkDisposed(PluginCleanupOutcome.Success))
                Interlocked.Increment(ref winners);
        });

        Assert.Equal(1, winners);
        Assert.Equal(PluginLifecyclePhase.Disposed, machine.Phase);
    }

    [Fact]
    public void ConcurrentDisposeAndUnload_NeverUnloadTwice()
    {
        var machine = Create(out _);
        var unloadWinners = 0;

        Parallel.For(0, 32, index =>
        {
            if (index % 2 == 0)
                machine.TryMarkDisposed(PluginCleanupOutcome.Success);
            else if (machine.TryMarkUnloaded())
                Interlocked.Increment(ref unloadWinners);
        });

        machine.TryMarkDisposed(PluginCleanupOutcome.Success);
        Assert.InRange(unloadWinners, 0, 1);
        if (unloadWinners == 0)
            Assert.True(machine.TryMarkUnloaded());

        Assert.Equal(PluginLifecyclePhase.Unloaded, machine.Phase);
        Assert.False(machine.TryMarkUnloaded());
    }

    [Fact]
    public void FrameworkStartupFailure_RecordsStageThenCleansUp()
    {
        var machine = Create(out _);

        machine.MarkFrameworkStartupFailed("Start", "System.InvalidOperationException");

        Assert.Equal(PluginLifecyclePhase.Faulted, machine.Phase);
        Assert.Equal(PluginStartupStatus.Failed, machine.StartupResult.Status);
        Assert.Equal("Start", machine.StartupResult.Stage);
        Assert.Equal("System.InvalidOperationException", machine.StartupResult.ExceptionType);

        Assert.True(machine.TryMarkDisposed(PluginCleanupOutcome.Failed));
        Assert.True(machine.TryMarkUnloaded());
    }

    [Fact]
    public void HostStartFailure_DoesNotChangePhaseOrStartupResult()
    {
        var machine = Create(out var diagnostics);

        machine.MarkHostStartupFailed("System.InvalidOperationException");

        Assert.Equal(PluginLifecyclePhase.Loaded, machine.Phase);
        Assert.Equal(PluginStartupStatus.Pending, machine.StartupResult.Status);
        Assert.Equal("System.InvalidOperationException", machine.HostStartFailure);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(HostStartFailureCode, diagnostic.Code);

        Assert.True(machine.TryMarkDisposed(PluginCleanupOutcome.Success));
        Assert.True(machine.TryMarkUnloaded());
    }

    [Fact]
    public void HostStartFailure_AfterActive_KeepsSucceededResult()
    {
        var machine = Create(out _);
        machine.MarkActive();

        machine.MarkHostStartupFailed("System.TimeoutException");

        Assert.Equal(PluginLifecyclePhase.Active, machine.Phase);
        Assert.Equal(PluginStartupStatus.Succeeded, machine.StartupResult.Status);
        Assert.Equal("System.TimeoutException", machine.HostStartFailure);
    }

    [Fact]
    public void StoppedWithFailure_KeepsOutcomeUntilDisposed()
    {
        var machine = Create(out _);
        machine.MarkActive();
        machine.MarkStopRequested();

        machine.MarkStopped(PluginStopOutcome.Failed);

        Assert.Equal(PluginStopOutcome.Failed, machine.StopOutcome);
        Assert.True(machine.TryMarkDisposed(PluginCleanupOutcome.Failed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MarkTransitions_RejectMissingOutcome(bool stop)
    {
        var machine = Create(out _);
        machine.MarkActive();
        if (stop) machine.MarkStopRequested();

        if (stop)
            Assert.Throws<ArgumentOutOfRangeException>(() => machine.MarkStopped(PluginStopOutcome.NotStopped));
        else
            Assert.Throws<ArgumentOutOfRangeException>(() => machine.TryMarkDisposed(PluginCleanupOutcome.NotDisposed));
    }

    private static PluginLifecycleStateMachine Create(out List<PluginLifecycleDiagnostic> diagnostics)
    {
        var captured = new List<PluginLifecycleDiagnostic>();
        diagnostics = captured;
        return new PluginLifecycleStateMachine("test.plugin", captured.Add);
    }
}
