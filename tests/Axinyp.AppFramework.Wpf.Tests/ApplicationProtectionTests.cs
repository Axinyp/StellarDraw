using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Diagnostics;
using Axinyp.AppFramework.Abstractions.Lifecycle;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Wpf.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Axinyp.AppFramework.Wpf.Tests;

public sealed class ApplicationProtectionTests
{
    [Fact]
    public Task Closing_DeniedOrFailedGuardKeepsHostRunningAndAllowsRetry() => Sta.RunAsync(async () =>
    {
        var logs = new RecordingLoggerProvider();
        var calls = new List<string>();
        var attempts = 0;
        var shell = await StartAsync(services =>
        {
            services.AddLogging(logging => logging.AddProvider(logs));
            services.AddSingleton<IApplicationCloseGuard>(new Guard((reason, _) =>
            {
                calls.Add(reason.ToString());
                return ++attempts switch
                {
                    1 => ValueTask.FromResult(false),
                    2 => throw new InvalidOperationException("save failed"),
                    3 => throw new OperationCanceledException(),
                    _ => ValueTask.FromResult(true),
                };
            }));
            services.AddSingleton<IApplicationCloseGuard>(new Guard((_, _) =>
            {
                calls.Add("second");
                return ValueTask.FromResult(true);
            }));
        }, () => calls.Add("teardown"));

        shell.Close();
        shell.Close();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(ShutdownAsync);
        Assert.True(shell.IsVisible);
        Assert.Equal(["WindowClosing", "WindowClosing", "ShutdownRequested"], calls);
        Assert.Single(logs.Entries, item => item.EventId == WpfHostingEventIds.ApplicationCloseGuardFailed);
        Assert.DoesNotContain(logs.Entries, item => item.EventId == WpfHostingEventIds.ApplicationShutdownStarting);

        var closed = WhenClosed(shell);
        shell.Close();
        await closed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["WindowClosing", "WindowClosing", "ShutdownRequested", "WindowClosing", "second", "teardown"], calls);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PendingGuard_CoalescesShellAndProgrammaticRequests(bool windowFirst) => Sta.RunAsync(async () =>
    {
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reasons = new List<ApplicationCloseReason>();
        var ui = false;
        var stopped = 0;
        var shell = await StartAsync(services => services.AddSingleton<IApplicationCloseGuard>(new Guard(
            async (reason, _) =>
            {
                reasons.Add(reason);
                var result = await approval.Task;
                ui = Application.Current.Dispatcher.CheckAccess();
                return result;
            })), () => Interlocked.Increment(ref stopped));
        var closed = WhenClosed(shell);
        if (windowFirst) shell.Close();
        var first = ShutdownAsync();
        var second = ShutdownAsync();
        shell.Close();
        shell.Close();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, stopped);
        Assert.True(shell.IsVisible);
        approval.SetResult(true);
        await Task.WhenAll(first, second, closed).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(windowFirst ? ApplicationCloseReason.WindowClosing : ApplicationCloseReason.ShutdownRequested,
            Assert.Single(reasons));
        Assert.True(ui);
        Assert.Equal(1, stopped);
    });

    [Fact]
    public Task PendingDenial_CancelsAllWaitersAndNextRequestStartsFresh() => Sta.RunAsync(async () =>
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var shell = await StartAsync(services => services.AddSingleton<IApplicationCloseGuard>(new Guard(
            (_, _) => ++calls == 1 ? new(decision.Task) : ValueTask.FromResult(true))));
        var first = ShutdownAsync();
        var second = ShutdownAsync();
        shell.Close();
        decision.SetResult(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(shell.IsVisible);
        Assert.Equal(1, calls);
        await ShutdownAsync();
        Assert.Equal(2, calls);
        shell.Close();
    });

    [Fact]
    public async Task DispatcherShutdown_DoesNotStrandPendingGuardWaiters()
    {
        await using var thread = new WpfDispatcherTestHost();
        var dispatcher = await thread.GetDispatcherAsync();
        var guard = new Guard((_, token) => new(Task.Delay(Timeout.Infinite, token).ContinueWith(
            _ => true, TaskScheduler.Default)));
        var gate = new ApplicationCloseGate(dispatcher, [guard], NullLogger.Instance);
        var committed = false;
        var pending = await dispatcher.InvokeAsync(() => gate.RequestAsync(
            ApplicationCloseReason.ShutdownRequested, () => { committed = true; return Task.CompletedTask; }));
        dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(committed);
    }

    [Fact]
    public Task GuardReentry_CannotWaitOnItself() => Sta.RunAsync(async () =>
    {
        Exception? nested = null;
        var shell = await StartAsync(services => services.AddSingleton<IApplicationCloseGuard>(new Guard(
            async (_, _) =>
            {
                await Task.Yield();
                nested = await Record.ExceptionAsync(ShutdownAsync);
                return true;
            })));
        await Task.Run(ShutdownAsync).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<InvalidOperationException>(nested);
        shell.Close();
    });

    [Fact]
    public Task Exit_CancelsPendingGuardAndIgnoresLateApproval() => Sta.RunAsync(async () =>
    {
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var stopped = 0;
        var shell = await StartAsync(services => services.AddSingleton<IApplicationCloseGuard>(new Guard(
            (_, cancellation) =>
            {
                token = cancellation;
                return new(approval.Task);
            })), () => Interlocked.Increment(ref stopped));
        var shutdown = ShutdownAsync();
        WpfApplicationLifecycle.TryGetActiveCoordinator(Application.Current)!.DisposeHostOnProcessExit();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shutdown.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(token.IsCancellationRequested);
        approval.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await ShutdownAsync();
        Assert.Equal(0, stopped);
        shell.Close();
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DispatcherHook_OptInOnly_SurvivesDenialAndDetachesOnShutdown(bool enabled) => Sta.RunAsync(async () =>
    {
        var handler = new Handler();
        var allow = false;
        var shell = await StartAsync(services =>
        {
            services.AddSingleton<IApplicationExceptionHandler>(handler);
            services.AddSingleton<IApplicationCloseGuard>(new Guard((_, _) => ValueTask.FromResult(allow)));
        }, monitor: enabled);
        try
        {
            shell.Close();
            Assert.Equal(enabled, await RaiseDispatcherExceptionAsync());
            Assert.Equal(enabled ? 1 : 0, handler.Calls);
        }
        finally
        {
            allow = true;
            await ShutdownAsync();
            shell.Close();
        }
        Assert.False(await RaiseDispatcherExceptionAsync());
        Assert.Equal(enabled ? 1 : 0, handler.Calls);
    });

    private static async Task<bool> RaiseDispatcherExceptionAsync()
    {
        var dispatcher = Application.Current.Dispatcher;
        var error = new InvalidOperationException("dispatcher probe");
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Fallback(object sender, DispatcherUnhandledExceptionEventArgs args)
        {
            if (!ReferenceEquals(args.Exception, error)) return;
            result.TrySetResult(args.Handled);
            args.Handled = true; // 无论框架是否启用，都不让测试异常逃出消息循环。
        }
        dispatcher.UnhandledException += Fallback;
        try
        {
            _ = dispatcher.BeginInvoke(new Action(() => throw error));
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { dispatcher.UnhandledException -= Fallback; }
    }

    private static Task ShutdownAsync() => WpfApplicationLifecycle.ShutdownAsync(Application.Current);

    private static Task WhenClosed(Window shell)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.Closed += (_, _) => closed.TrySetResult();
        return closed.Task;
    }

    private static async Task<Window> StartAsync(Action<IServiceCollection> configure, Action? teardown = null,
        bool monitor = false)
    {
        var shell = new Window { Width = 100, Height = 80, ShowInTaskbar = false, Left = -2000, Top = -2000 };
        var builder = Host.CreateApplicationBuilder().AddModularHosting();
        builder.Logging.ClearProviders();
        configure(builder.Services);
        await WpfApplicationLifecycle.RunAsync(Application.Current, new()
        {
            HostFactory = () => builder.BuildModularHost(),
            ShellFactory = _ => { shell.Show(); return Task.FromResult(shell); },
            BeforeHostStopAsync = () => { teardown?.Invoke(); return Task.CompletedTask; },
            ShowFailureDialogs = false,
            EnableGlobalExceptionHandling = monitor,
            ShutdownAction = _ => throw new InvalidOperationException("测试宿主启动失败。"),
        });
        return shell;
    }

    private sealed class Guard(Func<ApplicationCloseReason, CancellationToken, ValueTask<bool>> check) : IApplicationCloseGuard
    {
        public ValueTask<bool> CanCloseAsync(ApplicationCloseReason reason, CancellationToken cancellationToken)
            => check(reason, cancellationToken);
    }

    private sealed class Handler : IApplicationExceptionHandler
    {
        internal int Calls { get; private set; }
        public bool TryHandle(ApplicationExceptionContext context)
        {
            if (context.Source != ApplicationExceptionSource.Dispatcher) return false;
            Calls++;
            return true;
        }
    }
}
