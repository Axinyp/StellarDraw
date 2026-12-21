using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Diagnostics;
using IApplicationLifetime = Axinyp.AppFramework.Abstractions.Lifecycle.IApplicationLifetime;
using Axinyp.AppFramework.TestSupport;

namespace Axinyp.AppFramework.Tests;

/// <summary>运行期插件管理验收：装载、卸载、重装、失败回滚与受控回收证明。</summary>
public sealed class PluginLifecycleServiceTests : IDisposable
{
    private const string RetainedPluginKey = "Axinyp.Tests.RetainedPlugin";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Axinyp-PluginService-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UnloadAsync_CancelledWaitLeavesOneOwnerUntilWorkAndCallbacksFinish(
        bool blockCancellation, bool failDispose)
    {
        const string id = "sample.slow";
        var builder = CreateBuilder(out var logger);
        var directory = CreatePluginDirectory("slow", id, "collaboration.on", "nested-command.on",
            "register-dispose-file.on", "record-stop.on");
        if (failDispose) SampleStartupPluginModule.WriteMarker(directory, "register-throwing-dispose.on");
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var plugins = host.Services.GetRequiredService<IPluginLifecycleService>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        Assert.True((await plugins.LoadAsync(directory)).Succeeded);
        var timeout = TimeSpan.FromSeconds(10);
        using var caller = new CancellationTokenSource();
        using var resumeCallback = new ManualResetEventSlim();
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = Path.Combine(_root, "stop-order.log");
        var events = Path.Combine(directory, "services-events.log");
        using var command = commands.Register(new("host.unload", "Hold"), async token =>
        {
            using var registration = token.Register(() =>
            {
                cancelStarted.TrySetResult();
                if (blockCancellation) resumeCallback.Wait(TimeSpan.FromSeconds(30));
            });
            await resumeWork.Task; // 故意忽略取消，模拟仍在使用插件服务的命令。
        });
        var work = commands.ExecuteAsync("sample.run");
        Task<PluginUnloadResult>? observer = null;
        Task? stopping = null;
        Task? disposing = null;
        try
        {
            var first = plugins.UnloadAsync(id, caller.Token);
            await cancelStarted.Task.WaitAsync(timeout);
            caller.Cancel();
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(timeout));
            Assert.Equal(caller.Token, cancelled.CancellationToken);
            Assert.Equal(PluginRuntimeState.StopRequested, Assert.Single(plugins.GetPlugins()).State);
            Assert.DoesNotContain(commands.GetContributions(), c => c.PluginId == id);
            if (!blockCancellation)
            {
                observer = plugins.UnloadAsync("SAMPLE.SLOW");
                Assert.False(observer.IsCompleted);
            }
            using var queued = new CancellationTokenSource();
            var reload = plugins.ReloadAsync(id, queued.Token);
            var load = plugins.LoadAsync(directory, queued.Token);
            queued.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reload.WaitAsync(timeout));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(timeout));
            if (!failDispose)
            {
                stopping = host.StopAsync();
                Assert.False(stopping.IsCompleted);
                Assert.Equal("host-state", (await plugins.UnloadAsync(id).WaitAsync(timeout)).FailureStage);
            }
            if (blockCancellation)
            {
                // 无人在等卸载结果，宿主停止与释放仍须排在同一笔清理之后。
                disposing = ((IAsyncDisposable)host).DisposeAsync().AsTask();
                Assert.False(disposing.IsCompleted);
            }
            Assert.False(File.Exists(stopped));
            Assert.False(File.Exists(events) && File.ReadAllLines(events).Contains("plugin-service-disposed"));
        }
        finally
        {
            resumeCallback.Set();
            resumeWork.TrySetResult();
        }
        Assert.True(await work.WaitAsync(timeout));
        var result = observer is null ? null : await observer.WaitAsync(timeout);
        if (failDispose)
        {
            Assert.Equal(PluginUnloadConclusion.Failed, result!.Conclusion);
            Assert.Equal("services-dispose", result.FailureStage);
            Assert.Equal("restart-required", (await plugins.ReloadAsync(id)).FailureStage);
            Assert.Equal("restart-required", (await plugins.LoadAsync(directory)).FailureStage);
        }
        else if (result is not null) Assert.Equal(PluginUnloadConclusion.Released, result.Conclusion);
        await (stopping ?? host.StopAsync()).WaitAsync(timeout);
        if (disposing is not null) await disposing.WaitAsync(timeout);
        Assert.Equal(["slow"], File.ReadAllLines(stopped));
        if (!failDispose) Assert.Single(File.ReadAllLines(events), line => line == "plugin-service-disposed");
        var completed = Assert.Single(logger.Entries, e => e.EventId.Id == 1049);
        Assert.Equal(id, completed.Properties["PluginId"]);
        Assert.Equal(result?.Conclusion ?? PluginUnloadConclusion.Released, completed.Properties["Conclusion"]);
        Assert.Equal(result?.FailureStage, completed.Properties["FailureStage"]);
        Assert.True(Assert.IsType<double>(completed.Properties["ElapsedMs"]) > 0);
        Assert.Null(completed.Exception);
    }

    [Fact]
    public async Task Collaboration_CancellationCallbackRejectsSelfUnloadBeforeBusyWriterGate()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("cancel", "sample.cancel", "collaboration.on", "nested-command.on");
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var plugins = host.Services.GetRequiredService<IPluginLifecycleService>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        Assert.True((await plugins.LoadAsync(directory)).Succeeded);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = new TaskCompletionSource<Task<PluginUnloadResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var command = commands.Register(new("host.unload", "Unload"), async token =>
        {
            using var registration = token.Register(() => attempt.TrySetResult(plugins.UnloadAsync("sample.cancel")));
            started.SetResult();
            await release.Task;
        });
        var execution = commands.ExecuteAsync("sample.run");
        Task<PluginUnloadResult> unloading;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            unloading = plugins.UnloadAsync("sample.cancel");
            var result = await attempt.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("self-wait", result.FailureStage);
            Assert.False(unloading.IsCompleted);
            Assert.False(commands.CanExecute("sample.run"));
        }
        finally { release.TrySetResult(); }
        Assert.True(await execution.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(PluginUnloadConclusion.Released, (await unloading.WaitAsync(TimeSpan.FromSeconds(10))).Conclusion);
        await host.StopAsync();
    }

    [Fact]
    public async Task Collaboration_NestedCommandCannotUnloadItsCallingPluginOrStopItsHost()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("nested", "sample.nested", "collaboration.on", "nested-command.on");
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var plugins = host.Services.GetRequiredService<IPluginLifecycleService>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        Assert.True((await plugins.LoadAsync(directory)).Succeeded);
        PluginUnloadResult? rejected = null;
        using var command = commands.Register(new("host.unload", "Unload"), async _ =>
        {
            await Task.Yield();
            rejected = await plugins.UnloadAsync("SAMPLE.NESTED").WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        });
        Assert.True(await commands.ExecuteAsync("sample.run"));
        Assert.Equal(PluginUnloadConclusion.Failed, rejected!.Conclusion);
        Assert.Equal("self-wait", rejected.FailureStage);
        Assert.True(commands.CanExecute("sample.run"));
        Assert.Equal(PluginRuntimeState.Active, Assert.Single(plugins.GetPlugins()).State);
        Assert.Equal(PluginUnloadConclusion.Released, (await plugins.UnloadAsync("sample.nested")).Conclusion);
        await host.StopAsync();
    }

    [Fact]
    public async Task LoadAsync_ActivatesPlugin_AndRefreshesCatalogs()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("runtime", "sample.runtime", "register-startup-task.on");
        var host = builder.BuildModularHost();
        await host.StartAsync();

        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var result = await service.LoadAsync(directory);

        Assert.True(result.Succeeded);
        Assert.Equal("sample.runtime", result.PluginId);
        Assert.Equal(PluginRuntimeState.Active, result.State);
        var snapshot = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.runtime");
        Assert.True(snapshot.RuntimeLoaded);
        Assert.Equal(PluginRuntimeState.Active, snapshot.State);
        // 运行期插件与启动期插件共用模块生命周期：IStartupTask 必须执行。
        Assert.Contains(File.ReadAllLines(Path.Combine(directory, "services-events.log")), line => line == "startup-task");
        Assert.Contains(host.Services.GetRequiredService<IPluginCatalog>().Plugins, plugin => plugin.Id == "sample.runtime");
        Assert.Contains(host.Services.GetRequiredService<IModuleCatalog>().Modules,
            registration => registration.ModuleType.Name == nameof(SampleStartupPluginModule));

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task Diagnostics_RetainingSnapshotDoesNotPreventRuntimePluginCollection()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("diagnostics", "sample.diagnostics");
        using var host = builder.BuildModularHost();
        var diagnostics = host.Services.GetRequiredService<IFrameworkDiagnostics>();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);
        var loaded = diagnostics.Capture();
        var outcome = await service.UnloadAsync("sample.diagnostics");
        Assert.Equal(PluginUnloadConclusion.Released, outcome.Conclusion);
        var after = diagnostics.Capture();
        Assert.Empty(after.Plugins);
        Assert.Empty(after.Modules);
        Assert.EndsWith(nameof(SampleStartupPluginModule), Assert.Single(loaded.Modules).ModuleType);
        var plugin = Assert.Single(loaded.Plugins);
        Assert.True(plugin.RuntimeLoaded);
        Assert.Equal("sample.diagnostics", plugin.PluginId);
        Assert.Equal(PluginRuntimeState.Active, plugin.State);
        GC.KeepAlive(loaded);
    }

    [Fact]
    [Trait("Suite", "PortableFileSystem")]
    public async Task UnloadAsync_ReleasesPlugin_AndRemovesCatalogEntries()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("unload", "sample.unload");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);

        var result = await service.UnloadAsync("sample.unload");

        Assert.Equal(PluginUnloadConclusion.Released, result.Conclusion);
        Assert.DoesNotContain(service.GetPlugins(), plugin => plugin.PluginId == "sample.unload");
        Assert.DoesNotContain(host.Services.GetRequiredService<IPluginCatalog>().Plugins, plugin => plugin.Id == "sample.unload");
        Assert.DoesNotContain(host.Services.GetRequiredService<IModuleCatalog>().Modules,
            registration => registration.ModuleType.Name == nameof(SampleStartupPluginModule));
        // 回收确认意味着文件映射已释放：目录必须可以被删除。
        Directory.Delete(directory, recursive: true);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task ReloadAsync_AfterReleasedUnload_ActivatesFreshInstance()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("reload", "sample.reload");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.reload")).Conclusion);

        var reloaded = await service.ReloadAsync("sample.reload");

        Assert.True(reloaded.Succeeded);
        Assert.Equal(PluginRuntimeState.Active, reloaded.State);
        Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.reload" && plugin.RuntimeLoaded);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task LoadAsync_RejectsDuplicateId_FromSameOrDifferentDirectory()
    {
        var builder = CreateBuilder(out _);
        var first = CreatePluginDirectory("duplicate-a", "sample.duplicate");
        var second = CreatePluginDirectory("duplicate-b", "sample.duplicate");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(first)).Succeeded);

        var sameDirectory = await service.LoadAsync(first);
        var otherDirectory = await service.LoadAsync(second);

        Assert.False(sameDirectory.Succeeded);
        Assert.Equal("duplicate-id", sameDirectory.FailureStage);
        Assert.False(otherDirectory.Succeeded);
        Assert.Equal("duplicate-id", otherDirectory.FailureStage);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task LoadAsync_RejectsPathOutsideConfiguredRoots()
    {
        var builder = CreateBuilder(out _);
        var outside = Path.Combine(Path.GetTempPath(), $"Axinyp-Outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            var host = builder.BuildModularHost();
            await host.StartAsync();
            var service = host.Services.GetRequiredService<IPluginLifecycleService>();

            var result = await service.LoadAsync(outside);
            var missing = await service.LoadAsync(Path.Combine(_root, "does-not-exist"));

            Assert.False(result.Succeeded);
            Assert.Equal("path", result.FailureStage);
            Assert.False(missing.Succeeded);
            Assert.Equal("path", missing.FailureStage);

            await ((IAsyncDisposable)host).DisposeAsync();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_ReportsManifestAndDependencyFailures_WithoutChangingHost()
    {
        var builder = CreateBuilder(out _);
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        var dependent = Path.Combine(_root, "dependent");
        Directory.CreateDirectory(dependent);
        File.Copy(typeof(PluginLifecycleServiceTests).Assembly.Location, Path.Combine(dependent, "sample.dll"));
        File.WriteAllText(Path.Combine(dependent, "plugin.json"), $$"""
        { "Id": "sample.dependent", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Dependencies": ["sample.absent"] }
        """);

        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();

        var manifestFailure = await service.LoadAsync(empty);
        var dependencyFailure = await service.LoadAsync(dependent);

        Assert.False(manifestFailure.Succeeded);
        Assert.Equal("manifest", manifestFailure.FailureStage);
        Assert.False(dependencyFailure.Succeeded);
        Assert.Equal("dependency", dependencyFailure.FailureStage);
        Assert.DoesNotContain(service.GetPlugins(), plugin => plugin.RuntimeLoaded);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task LoadAsync_WhenActivationFails_RollsBackAndAllowsRetry()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("activation-failure", "sample.activation", "fail-start.on");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();

        var failed = await service.LoadAsync(directory);

        Assert.False(failed.Succeeded);
        Assert.Equal("start", failed.FailureStage);
        Assert.DoesNotContain(service.GetPlugins(), plugin => plugin.PluginId == "sample.activation");
        Assert.DoesNotContain(host.Services.GetRequiredService<IPluginCatalog>().Plugins, plugin => plugin.Id == "sample.activation");
        Assert.DoesNotContain(host.Services.GetRequiredService<IModuleCatalog>().Modules,
            registration => registration.ModuleType.Name == nameof(SampleStartupPluginModule));

        // 回滚必须释放 ALC 与模块注册，修正部署后可立即重试同一 ID。
        File.Delete(Path.Combine(directory, "fail-start.on"));
        var retried = await service.LoadAsync(directory);
        Assert.True(retried.Succeeded);
        Assert.Equal(PluginRuntimeState.Active, retried.State);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task LoadUnload_TwentyTimes_ConfirmsReclaimEachRound()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("churn", "sample.churn");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();

        for (var round = 0; round < 20; round++)
        {
            var loaded = await service.LoadAsync(directory);
            Assert.True(loaded.Succeeded, $"第 {round} 次装载失败：{loaded.FailureStage} {loaded.Message}");
            var unloaded = await service.UnloadAsync("sample.churn");
            Assert.Equal(PluginUnloadConclusion.Released, unloaded.Conclusion);
        }

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    [Trait("Suite", "PortableFileSystem")]
    public async Task UnloadAsync_WhenReferenceRetained_ReportsUnconfirmed_AndEmits1048()
    {
        var builder = CreateBuilder(out var logger);
        var directory = CreatePluginDirectory("retained", "sample.retained", "retain-in-appcontext.on");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);

        try
        {
            var result = await service.UnloadAsync("sample.retained");

            Assert.Equal(PluginUnloadConclusion.Unconfirmed, result.Conclusion);
            Assert.Contains(logger.Entries, entry => entry.EventId.Id == 1048);
            Assert.False((await service.ReloadAsync("sample.retained")).Succeeded);
            Assert.Equal("restart-required", (await service.LoadAsync(directory)).FailureStage);
            if (!Directory.Exists(Path.Combine(_root, "RETAINED")))
            {
                var distinct = CreatePluginDirectory("RETAINED", "sample.distinct");
                Assert.True((await service.LoadAsync(distinct)).Succeeded);
            }
            var alternate = CreatePluginDirectory("alternate", "SAMPLE.RETAINED", "record-construct.on");
            Assert.Equal("restart-required", (await service.LoadAsync(alternate)).FailureStage);
            Assert.False(File.Exists(Path.Combine(alternate, "constructed.txt")));
        }
        finally
        {
            AppContext.SetData(RetainedPluginKey, null);
        }

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task Reload_RejectsChangedManifestIdentity()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("changed", "sample.original");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.original")).Conclusion);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), """
        { "Id": "sample.changed", "Version": "1.0.0", "EntryAssembly": "sample.dll" }
        """);

        Assert.Equal("manifest", (await service.ReloadAsync("sample.original")).FailureStage);
        Assert.Empty(service.GetPlugins());
    }

    [Fact]
    public async Task FailedUnload_BlocksReloadAndDirectLoad()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("failed-stop", "sample.failed", "fail-stop.on");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(directory)).Succeeded);

        Assert.Equal(PluginUnloadConclusion.Failed, (await service.UnloadAsync("sample.failed")).Conclusion);
        Assert.False((await service.ReloadAsync("sample.failed")).Succeeded);
        Assert.Equal("restart-required", (await service.LoadAsync(directory)).FailureStage);
    }

    [Fact]
    public async Task RuntimeWrites_RequireStartedHost_AndStopRemovesRuntimePlugins()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("host-state", "sample.host", "register-dispose-file.on");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.Equal("host-state", (await service.LoadAsync(directory)).FailureStage);
        await host.StartAsync();
        Assert.True((await service.LoadAsync(directory)).Succeeded);

        await host.StopAsync();
        Assert.DoesNotContain(service.GetPlugins(), plugin => plugin.RuntimeLoaded);
        Assert.Empty(host.Services.GetRequiredService<IPluginCatalog>().Plugins);
        Assert.Single(File.ReadAllLines(Path.Combine(directory, "services-events.log")));
        Assert.Equal("host-state", (await service.LoadAsync(directory)).FailureStage);
        Assert.Equal("host-state", (await service.ReloadAsync("sample.host")).FailureStage);
        Assert.Equal("host-state", (await service.UnloadAsync("sample.host")).FailureStage);
    }

    [Fact]
    public async Task StopApplication_RejectsNewWritesBeforeHostStopAsync()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("requested", "sample.requested");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.Equal("host-state", (await service.LoadAsync(directory)).FailureStage);
        await host.StopAsync();
    }

    [Fact]
    public async Task Unload_RefusesActiveDependents_UntilTheyAreRemoved()
    {
        var builder = CreateBuilder(out _);
        var provider = CreatePluginDirectory("provider", "sample.provider");
        var consumer = CreateDependentPlugin();
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(provider)).Succeeded);
        Assert.True((await service.LoadAsync(consumer)).Succeeded);

        var refused = await service.UnloadAsync("SAMPLE.PROVIDER");
        Assert.Equal(PluginUnloadConclusion.Failed, refused.Conclusion);
        Assert.Equal("dependency", refused.FailureStage);
        Assert.Contains("sample.consumer", refused.Message);
        Assert.Equal(2, service.GetPlugins().Count(plugin => plugin.State == PluginRuntimeState.Active));
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.consumer")).Conclusion);
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.provider")).Conclusion);
    }

    [Fact]
    public async Task Load_RejectsDependencyOnFaultedOptionalStartupPlugin()
    {
        var provider = CreatePluginDirectory("provider", "sample.provider", "fail-configure-services.on");
        File.WriteAllText(Path.Combine(provider, "plugin.json"), """
        { "Id": "sample.provider", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false }
        """);
        var builder = CreateBuilder(out _);
        var consumer = CreateDependentPlugin();
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.Equal("dependency", (await service.LoadAsync(consumer)).FailureStage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostCleanup_StopsDependentsFirst_EvenAfterSlotReuse(bool explicitStop)
    {
        var builder = CreateBuilder(out _);
        var first = CreatePluginDirectory("first", "sample.first");
        var provider = CreatePluginDirectory("provider", "sample.provider", "record-stop.on");
        var consumer = CreateDependentPlugin("record-stop.on");
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        try
        {
            Assert.True((await service.LoadAsync(first)).Succeeded);
            Assert.True((await service.LoadAsync(provider)).Succeeded);
            Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.first")).Conclusion);
            Assert.True((await service.LoadAsync(consumer)).Succeeded);
            if (explicitStop) await host.StopAsync();
        }
        finally { await ((IAsyncDisposable)host).DisposeAsync(); }

        Assert.Equal(["consumer", "provider"], File.ReadAllLines(Path.Combine(_root, "stop-order.log")));
    }

    [Fact]
    public async Task HostStop_RuntimeFailureStillStopsRemainingPluginsAndHost_AndReplaysFailure()
    {
        var builder = CreateBuilder(out _);
        var provider = CreatePluginDirectory("provider", "sample.provider", "record-stop.on");
        var consumer = CreateDependentPlugin("record-stop.on", "fail-stop.on");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(provider)).Succeeded);
        Assert.True((await service.LoadAsync(consumer)).Succeeded);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StopAsync());
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => host.StopAsync()));
        Assert.Equal(ApplicationState.Stopped, host.Services.GetRequiredService<IApplicationLifetime>().State);
        Assert.Equal(["consumer", "provider"], File.ReadAllLines(Path.Combine(_root, "stop-order.log")));
        Assert.Empty(service.GetPlugins());
    }

    [Fact]
    public async Task RuntimeCatalogs_PublishOnlyAfterSuccessfulStart_AndRemoveOnUnload()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("pending", "sample.pending", "pause-start.on");
        File.WriteAllText(Path.Combine(directory, "plugin.json"), """
        { "Id": "sample.pending", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Resources": { "marker": "pause-start.on" } }
        """);
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var plugins = host.Services.GetRequiredService<IPluginCatalog>();
        var modules = host.Services.GetRequiredService<IModuleCatalog>();
        var resources = host.Services.GetRequiredService<IPluginResourceCatalog>();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AppContext.SetData(directory, (Func<Task>)(() => resume.Task));
        try
        {
            var loading = service.LoadAsync(directory);
            Assert.False(loading.IsCompleted);
            Assert.Empty(plugins.Plugins);
            Assert.Empty(modules.Modules);
            Assert.Empty(resources.PluginIds);
            Assert.Null(resources.GetProvider("sample.pending"));
            resume.TrySetResult();
            Assert.True((await loading.WaitAsync(TimeSpan.FromSeconds(10))).Succeeded);
        }
        finally
        {
            resume.TrySetResult();
            AppContext.SetData(directory, null);
        }

        Assert.Single(plugins.Plugins);
        Assert.Single(modules.Modules);
        Assert.NotNull(resources.GetProvider("sample.pending"));
        await service.UnloadAsync("sample.pending");
        Assert.Empty(plugins.Plugins);
        Assert.Empty(modules.Modules);
        Assert.Empty(resources.PluginIds);
        Assert.Null(resources.GetProvider("sample.pending"));
    }

    [Fact]
    public async Task HostStop_DrainsInFlightLoad_RejectsQueuedAndLateOperations()
    {
        var builder = CreateBuilder(out _);
        var first = CreatePluginDirectory("first", "sample.first", "pause-start.on", "record-stop.on");
        var second = CreatePluginDirectory("second", "sample.second");
        var host = builder.BuildModularHost();
        await using var cleanup = (IAsyncDisposable)host;
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> pause = () => { started.TrySetResult(); return resume.Task; };
        AppContext.SetData(first, pause);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            var loading = service.LoadAsync(first);
            await started.Task.WaitAsync(timeout);
            var queued = service.LoadAsync(second);
            using var caller = new CancellationTokenSource();
            var waiting = host.StopAsync(caller.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            var stopping = host.StopAsync();
            Assert.False(stopping.IsCompleted);
            Assert.Equal("host-state", (await service.LoadAsync(second).WaitAsync(timeout)).FailureStage);
            resume.TrySetResult();
            Assert.True((await loading.WaitAsync(timeout)).Succeeded);
            Assert.Equal("host-state", (await queued.WaitAsync(timeout)).FailureStage);
            await stopping.WaitAsync(timeout);
            Assert.Empty(service.GetPlugins());
            Assert.Equal(["first"], File.ReadAllLines(Path.Combine(_root, "stop-order.log")));
        }
        finally
        {
            resume.TrySetResult();
            AppContext.SetData(first, null);
        }
    }

    private string CreateDependentPlugin(params string[] markers)
    {
        var directory = CreatePluginDirectory("consumer", "sample.consumer", markers);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), """
        { "Id": "sample.consumer", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Dependencies": ["SAMPLE.PROVIDER"] }
        """);
        return directory;
    }

    [Fact]
    public async Task UnloadAsync_ForStartupPlugin_RequiresHostRestart()
    {
        // 启动期插件在 AddStartupPluginsFromDirectory 时已被发现，必须先于 builder 创建目录。
        var directory = CreatePluginDirectory("startup-managed", "sample.startup-managed");
        var builder = CreateBuilder(out _);
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();

        var result = await service.UnloadAsync("sample.startup-managed");

        Assert.Equal(PluginUnloadConclusion.Failed, result.Conclusion);
        Assert.Equal("startup-managed", result.FailureStage);
        Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.startup-managed" && !plugin.RuntimeLoaded);

        await ((IAsyncDisposable)host).DisposeAsync();
        GC.KeepAlive(directory);
    }

    [Fact]
    public async Task GetPlugins_AfterHostDispose_ThrowsObjectDisposed()
    {
        var builder = CreateBuilder(out _);
        var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => service.GetPlugins());
    }

    [Fact]
    public async Task Collaboration_RuntimePluginPublishesOnlyAfterActivationAndReleasesCallbacksBeforeReload()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("ui", "sample.ui", "collaboration.on", "pause-start.on");
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        var bus = host.Services.GetRequiredService<IMessageBus>();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AppContext.SetData(directory, (Func<Task>)(() => resume.Task));
        try
        {
            var loading = service.LoadAsync(directory);
            Assert.False(loading.IsCompleted);
            Assert.Empty(commands.GetContributions());
            await bus.PublishAsync("early");
            resume.TrySetResult();
            Assert.True((await loading.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        }
        finally
        {
            resume.TrySetResult();
            AppContext.SetData(directory, null);
        }
        var snapshot = Assert.Single(commands.GetContributions());
        Assert.Equal("sample.ui", snapshot.PluginId);
        Assert.Equal("sample.run", commands.FindCommand(new("R")));
        Assert.True(await commands.ExecuteAsync("sample.run"));
        await bus.PublishAsync("active");
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.ui")).Conclusion);
        Assert.Empty(commands.GetContributions());
        Assert.Null(commands.FindCommand(new("R")));
        Assert.False(await commands.ExecuteAsync("sample.run"));
        await bus.PublishAsync("late");
        Assert.Equal("active", File.ReadAllText(Path.Combine(directory, "message.log")));
        Assert.True((await service.ReloadAsync("sample.ui")).Succeeded);
        Assert.True(await commands.ExecuteAsync(snapshot.Descriptor.Id));
        Assert.Equal("runrun", File.ReadAllText(Path.Combine(directory, "run.log")));
        Assert.Equal(PluginUnloadConclusion.Released, (await service.UnloadAsync("sample.ui")).Conclusion);
        GC.KeepAlive(snapshot);
    }

    [Fact]
    public async Task Collaboration_FailedActivationReleasesReservationsAndSubscriptions()
    {
        var builder = CreateBuilder(out _);
        var directory = CreatePluginDirectory("failed", "sample.failed", "collaboration.on", "fail-start.on");
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        Assert.False((await service.LoadAsync(directory)).Succeeded);
        await host.Services.GetRequiredService<IMessageBus>().PublishAsync("late");
        Assert.False(File.Exists(Path.Combine(directory, "message.log")));
        Assert.Empty(commands.GetContributions());
        using var replacement = commands.Register(new("sample.run", "Replacement", Shortcut: new("R")), _ => Task.CompletedTask);
        Assert.True(commands.CanExecute("sample.run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Collaboration_StopCancelsAndDrainsPluginWork(bool startup)
    {
        var builder = startup ? null : CreateBuilder(out _);
        var directory = CreatePluginDirectory("work", "sample.work", "collaboration.on", "background.on", "block-command.on");
        builder ??= CreateBuilder(out _);
        using var host = builder.BuildModularHost();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        if (!startup) Assert.True((await service.LoadAsync(directory)).Succeeded);
        var command = commands.ExecuteAsync("sample.run");
        Assert.False(command.IsCompleted);
        for (var retry = 0; retry < 200 && !File.Exists(Path.Combine(directory, "working")); retry++)
            await Task.Delay(10);
        Assert.True(File.Exists(Path.Combine(directory, "working")));
        if (startup) await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        else await service.UnloadAsync("sample.work").WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
        Assert.True(File.Exists(Path.Combine(directory, "ended")));
        Assert.True(File.Exists(Path.Combine(directory, "command-ended")));
        Assert.False(commands.CanExecute("sample.run"));
    }

    [Fact]
    [Trait("Suite", "PortableFileSystem")]
    public async Task LoadAsync_RequiresDirectChildAndPreservesFileSystemCaseSemantics()
    {
        var allowed = Directory.CreateDirectory(Path.Combine(_root, "root")).FullName;
        var other = Path.Combine(_root, "ROOT");
        var distinct = !Directory.Exists(other);
        var builder = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(allowed + Path.DirectorySeparatorChar);
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var first = CreatePluginDirectory("root/one", "sample.first");
        var sibling = CreatePluginDirectory("root-extra/one", "sample.sibling");
        var nested = CreatePluginDirectory("root/nested/one", "sample.nested");
        Assert.Equal("path", (await service.LoadAsync(sibling)).FailureStage);
        Assert.Equal("path", (await service.LoadAsync(nested)).FailureStage);
        Assert.True((await service.LoadAsync(Path.Combine(first, ".") + Path.DirectorySeparatorChar)).Succeeded);
        Assert.Equal("duplicate-id", (await service.LoadAsync(first)).FailureStage);
        if (distinct)
        {
            var outside = CreatePluginDirectory("ROOT/one", "sample.outside");
            Assert.Equal("path", (await service.LoadAsync(outside)).FailureStage);
            var second = CreatePluginDirectory("root/ONE", "sample.second");
            Assert.True((await service.LoadAsync(second)).Succeeded);
        }
        else
        {
            var alias = await service.LoadAsync(Path.Combine(other, "ONE"));
            Assert.Equal("duplicate-id", alias.FailureStage);
            Assert.Equal("sample.first", alias.PluginId);
            Assert.Contains("插件目录", alias.Message);
        }
        await host.StopAsync();
    }

    [Fact]
    [Trait("Suite", "PortableFileSystem")]
    public async Task LoadAsync_MergesConfiguredRootsWithoutCollapsingDistinctCaseVariants()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "root")).FullName;
        var alternate = Directory.CreateDirectory(Path.Combine(_root, "ROOT")).FullName;
        var builder = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(root)
            .AddStartupPluginsFromDirectory(alternate);
        using var host = builder.BuildModularHost();
        await host.StartAsync();
        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        Assert.True((await service.LoadAsync(CreatePluginDirectory("root/a", "sample.a"))).Succeeded);
        Assert.True((await service.LoadAsync(CreatePluginDirectory("ROOT/b", "sample.b"))).Succeeded);
        await host.StopAsync();
    }

    private HostApplicationBuilder CreateBuilder(out RecordingLoggerProvider logger)
    {
        Directory.CreateDirectory(_root);
        var builder = Host.CreateApplicationBuilder();
        logger = new RecordingLoggerProvider();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logger);
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        return builder;
    }

    private string CreatePluginDirectory(string name, string id, params string[] markers)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        File.Copy(typeof(PluginLifecycleServiceTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
        { "Id": "{{id}}", "Version": "1.0.0", "EntryAssembly": "sample.dll" }
        """);
        foreach (var marker in markers)
            SampleStartupPluginModule.WriteMarker(directory, marker);
        return directory;
    }

    public void Dispose()
    {
        AppContext.SetData(RetainedPluginKey, null);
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
}
