using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Tests;

public sealed class CollaborationTests
{
    private static IHost Build() => Host.CreateApplicationBuilder().AddModularHosting().BuildModularHost();

    [Fact]
    public async Task Command_RejectsOwnHostStopBeforeShutdownButAllowsAnotherHost()
    {
        using var host = Build();
        using var other = Build();
        await host.StartAsync();
        await other.StartAsync();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        using var command = commands.Register(new("stop", "Stop"), async _ =>
        {
            await Task.Yield();
            await other.StopAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(3)));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await ((IAsyncDisposable)host).DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await host.StopModularHostAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        });
        Assert.True(await commands.ExecuteAsync("stop"));
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        Assert.True(other.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.IsCancellationRequested);
        Assert.True(commands.CanExecute("stop"));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BackgroundTask_FinishedLeaseDoesNotBlockLaterStopInCapturedContext()
    {
        using var host = Build();
        await host.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? later = null;
        await host.Services.GetRequiredService<IBackgroundTasks>().RunAsync("queue", async _ =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            later = Task.Run(async () =>
            {
                await release.Task;
                await host.StopAsync();
            });
        });
        release.SetResult();
        await later!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.IsCancellationRequested);
    }

    [Fact]
    public async Task BareServiceCollection_ResolvesSharedServicesWithoutLogging()
    {
        using var services = new ServiceCollection().AddModularHosting().BuildServiceProvider();
        var bus = services.GetRequiredService<IMessageBus>();
        var notices = new List<AppNotification>();
        using var subscription = bus.Subscribe<AppNotification>((notice, _) =>
        {
            notices.Add(notice);
            return Task.CompletedTask;
        });
        var notice = new AppNotification("ready");
        await services.GetRequiredService<IInteractionService>().NotifyAsync(notice);
        Assert.Same(notice, Assert.Single(notices));
    }

    [Fact]
    public async Task Publish_IsOrderedIsolatedAndSkipsDetachedSubscriptions()
    {
        using var host = Build();
        var bus = host.Services.GetRequiredService<IMessageBus>();
        var calls = new List<string>();
        IDisposable? next = null;
        using var first = bus.Subscribe<int>(async (value, _) =>
        {
            await Task.Yield();
            calls.Add(value.ToString());
            next!.Dispose();
        });
        next = bus.Subscribe<int>((_, _) => { calls.Add("removed"); return Task.CompletedTask; });
        using var wrong = bus.Subscribe<object>((_, _) => { calls.Add("object"); return Task.CompletedTask; });
        using var bad = bus.Subscribe<int>((_, _) => throw new InvalidOperationException());
        using var last = bus.Subscribe<int>((_, _) => { calls.Add("last"); return Task.CompletedTask; });
        await bus.PublishAsync(42);
        first.Dispose();
        await bus.PublishAsync(43);
        Assert.Equal(["42", "last", "last"], calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.PublishAsync(44, new(true)));
    }

    [Fact]
    public async Task Command_DisallowsReentryAndReleasesBusyStateAfterFailureAndCancellation()
    {
        using var host = Build();
        var registry = host.Services.GetRequiredService<ICommandRegistry>();
        var ready = false;
        using var entry = registry.Register(new("file.save", "Save"),
            token => Task.Delay(Timeout.Infinite, token), () => ready);
        Assert.False(await registry.ExecuteAsync("FILE.SAVE"));
        ready = true;
        using var cancellation = new CancellationTokenSource();
        var executing = registry.ExecuteAsync("file.save", cancellation.Token);
        Assert.False(registry.CanExecute("file.save"));
        Assert.False(await registry.ExecuteAsync("file.save"));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executing);
        Assert.True(registry.CanExecute("file.save"));
        entry.Dispose();
        using var replacement = registry.Register(new("file.save", "Save"), _ => throw new InvalidOperationException());
        entry.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.ExecuteAsync("file.save"));
        Assert.True(registry.CanExecute("file.save"));
    }

    [Fact]
    public void Command_MetadataAndShortcutUpdatesAreAtomic()
    {
        using var host = Build();
        var registry = host.Services.GetRequiredService<ICommandRegistry>();
        var changes = 0;
        using var observer = registry.Observe(() => changes++);
        using var second = registry.Register(new("b", "B", Order: 5, Shortcut: new("b")), _ => Task.CompletedTask);
        using var first = registry.Register(new("a", "A", Shortcut: new("a")), _ => Task.CompletedTask);
        var snapshot = registry.GetContributions();
        Assert.Equal(["a", "b"], snapshot.Select(c => c.Descriptor.Id));
        Assert.Throws<InvalidOperationException>(() => registry.Register(new("A", "A"), _ => Task.CompletedTask));
        Assert.Throws<InvalidOperationException>(() => registry.SetShortcut("a", new("B")));
        Assert.Throws<ArgumentException>(() => registry.SetShortcut("a", new("A", ShortcutModifiers.None)));
        Assert.Equal("a", registry.FindCommand(new("A")));
        registry.SetShortcut("a", new("F12", ShortcutModifiers.None));
        Assert.Null(registry.FindCommand(new("a")));
        Assert.Equal("a", registry.FindCommand(new("f12", ShortcutModifiers.None)));
        Assert.Equal("A", snapshot[0].Descriptor.Shortcut!.Key);
        first.Dispose();
        Assert.Null(registry.FindCommand(new("F12", ShortcutModifiers.None)));
        Assert.Equal(4, changes);
    }

    [Fact]
    public async Task Interaction_DeniesByDefaultAndSupportsScopedHostAdapter()
    {
        using var host = Build();
        var interactions = host.Services.GetRequiredService<IInteractionService>();
        var question = new ConfirmationRequest("Quit", "Continue?");
        Assert.False(await interactions.ConfirmAsync(question));
        using var binding = interactions.RegisterConfirmation((request, _) => Task.FromResult(request == question));
        Assert.True(await interactions.ConfirmAsync(question));
        Assert.Throws<InvalidOperationException>(() => interactions.RegisterConfirmation((_, _) => Task.FromResult(false)));
        binding.Dispose();
        Assert.False(await interactions.ConfirmAsync(question));
        AppNotification? seen = null;
        using var notice = host.Services.GetRequiredService<IMessageBus>().Subscribe<AppNotification>((n, _) =>
        { seen = n; return Task.CompletedTask; });
        await interactions.NotifyAsync(new("Done"));
        Assert.Equal("Done", seen?.Message);
    }

    [Fact]
    public async Task Background_CancelsByIdAndDrainsBeforeHostStopCompletes()
    {
        using var host = Build();
        await host.StartAsync();
        var work = host.Services.GetRequiredService<IBackgroundTasks>();
        var first = work.RunAsync("render", ct => Task.Delay(Timeout.Infinite, ct));
        Assert.Equal("render", Assert.Single(work.Running));
        await Assert.ThrowsAsync<InvalidOperationException>(() => work.RunAsync("RENDER", _ => Task.CompletedTask));
        Assert.True(work.Cancel("render"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(work.Cancel("render"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var second = work.RunAsync("render", async ct =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await Task.Yield(); finished = true; }
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(finished);
        Assert.Empty(work.Running);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => work.RunAsync("late", _ => Task.CompletedTask));
    }
}
