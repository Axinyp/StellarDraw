using Axinyp.AppFramework.Abstractions.Diagnostics;
using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Tests;

/// <summary>必需 / 可选插件失败策略（验收项 4.4）：仅覆盖发现、清单装载与服务容器构建三个阶段。</summary>
public sealed class PluginFailurePolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Axinyp-PluginPolicy-{Guid.NewGuid():N}");

    [Fact]
    public void Diagnostics_FailureWithoutIdDoesNotSubstituteDirectoryOrIncludeMessages()
    {
        var builder = Host.CreateApplicationBuilder().AddModularHosting();
        var failure = new PluginLoadFailure("private-directory", null, PluginLoadFailureKind.ManifestInvalid, "private-message")
        {
            Metadata = new("invalid-manifest", 1040, EntryAssembly: "private-assembly"),
        };
        builder.Services.AddSingleton<IPluginCatalog>(new PluginCatalog([], [failure]));
        using var host = builder.BuildModularHost();
        var report = host.Services.GetRequiredService<IFrameworkDiagnostics>().Capture();
        Assert.Null(Assert.Single(report.DiscoveryFailures).PluginId);
        Assert.DoesNotContain("private-", System.Text.Json.JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task Diagnostics_SeparatesDiscoveryFailuresAndOmitsLocalPaths()
    {
        CreatePluginDirectory("good", "sample.good");
        CreatePluginDirectory("private-directory", "sample.missing", copyAssembly: false);
        using var host = CreateBuilder(out _).BuildModularHost();
        var diagnostics = host.Services.GetRequiredService<IFrameworkDiagnostics>();
        var before = diagnostics.Capture();
        await host.StartAsync();
        var after = diagnostics.Capture();
        Assert.Equal(PluginRuntimeState.Loaded, Assert.Single(before.Plugins).State);
        Assert.Equal(PluginRuntimeState.Active, Assert.Single(after.Plugins).State);
        var failure = Assert.Single(after.DiscoveryFailures);
        Assert.Equal("sample.missing", failure.PluginId);
        Assert.Equal(PluginLoadFailureKind.EntryAssemblyMissing, failure.Kind);
        Assert.False(failure.Required);
        Assert.NotNull(failure.DiagnosticCode);
        Assert.NotNull(failure.EventId);
        Assert.EndsWith("PluginEntryAssemblyMissingException", failure.ExceptionType);
        var json = System.Text.Json.JsonSerializer.Serialize(after);
        Assert.DoesNotContain("private-directory", json);
        Assert.DoesNotContain(Path.GetFileName(_root), json);
    }

    [Fact]
    public async Task OptionalDiscoveryFailure_SkipsBadPluginAndKeepsGoodPluginActive()
    {
        CreatePluginDirectory("good", "sample.good");
        CreatePluginDirectory("optional-missing", "sample.optional-missing", copyAssembly: false);

        var builder = CreateBuilder(out _);
        var host = builder.BuildModularHost();
        await host.StartAsync();

        var catalog = host.Services.GetRequiredService<IPluginCatalog>();
        Assert.Equal("sample.good", Assert.Single(catalog.Plugins).Id);
        var failure = Assert.Single(catalog.Failures);
        Assert.Equal("sample.optional-missing", failure.Id);
        Assert.False(failure.Required);
        Assert.Equal(PluginLoadFailureKind.EntryAssemblyMissing, failure.Kind);

        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var good = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.good");
        Assert.Equal(PluginRuntimeState.Active, good.State);
        Assert.False(good.RuntimeLoaded);

        var bad = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.optional-missing");
        Assert.Equal(PluginRuntimeState.Faulted, bad.State);
        Assert.Equal("discovery", bad.FailureStage);
        Assert.EndsWith("PluginEntryAssemblyMissingException", bad.ExceptionType);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task OptionalConfigureServicesFailure_SkipsBadPluginAndLogsFaultedEvent()
    {
        CreatePluginDirectory("good", "sample.good");
        CreatePluginDirectory("optional-configure", "sample.optional-configure",
            markers: "fail-configure-services.on");

        var builder = CreateBuilder(out var logger);
        var host = builder.BuildModularHost();
        await host.StartAsync();

        var catalog = host.Services.GetRequiredService<IPluginCatalog>();
        Assert.Equal("sample.good", Assert.Single(catalog.Plugins).Id);
        Assert.Empty(catalog.Failures);
        var registration = Assert.Single(host.Services.GetRequiredService<IModuleCatalog>().Modules);
        Assert.Equal(typeof(SampleStartupPluginModule).Name, registration.ModuleType.Name);

        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var good = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.good");
        Assert.Equal(PluginRuntimeState.Active, good.State);
        var bad = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.optional-configure");
        Assert.Equal(PluginRuntimeState.Faulted, bad.State);
        Assert.Equal("configure-services", bad.FailureStage);
        Assert.Equal(typeof(InvalidOperationException).FullName, bad.ExceptionType);

        var fault = Assert.Single(logger.Entries, entry => entry.EventId.Id == 1047);
        Assert.Equal(LogLevel.Warning, fault.LogLevel);
        Assert.Equal("sample.optional-configure", fault.Properties["PluginId"]);
        Assert.Equal("configure-services", fault.Properties["Stage"]);
        Assert.Equal(typeof(InvalidOperationException).FullName, fault.Properties["ExceptionType"]);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public async Task OptionalContainerFailure_SkipsBadPluginAndKeepsGoodPluginActive()
    {
        CreatePluginDirectory("good", "sample.good");
        CreatePluginDirectory("optional-container", "sample.optional-container",
            markers: "register-missing-dependency.on");

        var builder = CreateBuilder(out var logger);
        var host = builder.BuildModularHost();
        await host.StartAsync();

        var catalog = host.Services.GetRequiredService<IPluginCatalog>();
        Assert.Equal("sample.good", Assert.Single(catalog.Plugins).Id);
        Assert.Empty(catalog.Failures);

        var service = host.Services.GetRequiredService<IPluginLifecycleService>();
        var good = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.good");
        Assert.Equal(PluginRuntimeState.Active, good.State);
        var bad = Assert.Single(service.GetPlugins(), plugin => plugin.PluginId == "sample.optional-container");
        Assert.Equal(PluginRuntimeState.Faulted, bad.State);
        Assert.Equal("container", bad.FailureStage);
        Assert.NotNull(bad.ExceptionType);

        var fault = Assert.Single(logger.Entries, entry => entry.EventId.Id == 1047);
        Assert.Equal("sample.optional-container", fault.Properties["PluginId"]);
        Assert.Equal("container", fault.Properties["Stage"]);

        await ((IAsyncDisposable)host).DisposeAsync();
    }

    [Fact]
    public void RequiredDiscoveryFailure_BlocksHostBuildWithLocatableAggregate()
    {
        CreatePluginDirectory("required-missing", "sample.required-missing", required: true, copyAssembly: false);

        var builder = CreateBuilder(out _);
        var exception = Assert.Throws<AggregateException>(() => builder.BuildModularHost());

        var inner = Assert.Single(exception.InnerExceptions);
        Assert.Contains("sample.required-missing", inner.Message);
        Assert.Contains("discovery", inner.Message);
        Assert.Contains("PluginEntryAssemblyMissingException", inner.Message);
    }

    [Fact]
    public void RequiredConfigureServicesFailure_BlocksHostBuildWithLocatableAggregate()
    {
        CreatePluginDirectory("required-configure", "sample.required-configure",
            required: true, markers: "fail-configure-services.on");

        var builder = CreateBuilder(out _);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var exception = Assert.Throws<AggregateException>(() => builder.BuildModularHost());

        Assert.Contains("sample.required-configure", exception.Message);
        Assert.Contains("configure-services", exception.Message);
        Assert.Contains(typeof(InvalidOperationException).FullName!, exception.Message);
        Assert.IsType<InvalidOperationException>(Assert.Single(exception.InnerExceptions));
        Assert.Equal(PluginLifecyclePhase.Unloaded, Assert.Single(state.AllHandles).Lifecycle.Phase);
    }

    [Fact]
    public void RequiredContainerFailure_BlocksHostBuildWithLocatableAggregate()
    {
        CreatePluginDirectory("required-container", "sample.required-container",
            required: true, markers: "register-missing-dependency.on");

        var builder = CreateBuilder(out _);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var exception = Assert.Throws<AggregateException>(() => builder.BuildModularHost());

        Assert.Contains("sample.required-container", exception.Message);
        Assert.Contains("container", exception.Message);
        Assert.Contains("MissingPluginDependency", exception.ToString());
        Assert.All(state.AllHandles, handle =>
        {
            Assert.Null(handle.PluginServices);
            Assert.Equal(PluginLifecyclePhase.Unloaded, handle.Lifecycle.Phase);
        });
    }

    [Fact]
    public async Task OptionalPluginStartFailure_StillRollsBackHostStart()
    {
        CreatePluginDirectory("optional-start", "sample.optional-start", markers: "fail-start.on");
        var builder = CreateBuilder(out _);
        var state = StartupPluginStateStore.GetOrCreate(builder);
        var handle = Assert.Single(state.AcceptedHandles);
        var host = builder.BuildModularHost();

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
            Assert.Equal(PluginLifecyclePhase.Faulted, handle.Lifecycle.Phase);
            Assert.Equal("Start", handle.Lifecycle.StartupResult.Stage);
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync();
        }
    }

    [Fact]
    public void RequiredField_DefaultsTrueAndHonorsExplicitFalse()
    {
        CreatePluginDirectory("default-required", "sample.default-required", required: null);
        CreatePluginDirectory("explicit-optional", "sample.explicit-optional", required: false);

        var builder = CreateBuilder(out _);
        using var host = builder.BuildModularHost();
        var plugins = host.Services.GetRequiredService<IPluginCatalog>().Plugins;

        Assert.True(Assert.Single(plugins, plugin => plugin.Id == "sample.default-required").Required);
        Assert.False(Assert.Single(plugins, plugin => plugin.Id == "sample.explicit-optional").Required);
    }

    [Fact]
    public void RequiredFieldWithInvalidType_FallsBackToRequiredAndBlocksHost()
    {
        var directory = Path.Combine(_root, "invalid-required-type");
        Directory.CreateDirectory(directory);
        File.Copy(typeof(PluginFailurePolicyTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        File.WriteAllText(Path.Combine(directory, "plugin.json"), """
        { "Id": "sample.invalid-required-type", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": "false" }
        """);

        var builder = CreateBuilder(out _);
        var exception = Assert.Throws<AggregateException>(() => builder.BuildModularHost());

        var inner = Assert.Single(exception.InnerExceptions);
        Assert.Contains(directory, inner.Message);
        Assert.Contains("manifest", inner.Message);
        Assert.Contains(typeof(System.Text.Json.JsonException).FullName!, inner.Message);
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

    private string CreatePluginDirectory(string name, string id, bool? required = false, bool copyAssembly = true,
        params string[] markers)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        if (copyAssembly)
            File.Copy(typeof(PluginFailurePolicyTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        var requiredJson = required switch
        {
            true => ", \"Required\": true",
            false => ", \"Required\": false",
            null => string.Empty,
        };
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
        { "Id": "{{id}}", "Version": "1.0.0", "EntryAssembly": "sample.dll"{{requiredJson}} }
        """);
        foreach (var marker in markers)
            SampleStartupPluginModule.WriteMarker(directory, marker);
        return directory;
    }

    public void Dispose()
    {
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
