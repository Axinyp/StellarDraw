using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Extensions;

namespace Axinyp.AppFramework.Tests;

[Trait("Suite", "PortableFileSystem")]
public sealed class PluginResourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Axinyp-WpfHosting-Resources-{Guid.NewGuid():N}");
    private readonly string _outside = Path.Combine(Path.GetTempPath(), $"Axinyp-WpfHosting-Outside-{Guid.NewGuid():N}");

    [Fact]
    public void Build_ExposesDeclaredResourcesThroughCatalog()
    {
        var directory = CreateLoadablePluginDirectory("with-resources", "sample.resource",
            """{ "icons.logo": "assets/logo.png", "messages": "assets/messages.json" }""",
            ("assets/logo.png", "logo-content"),
            ("assets/messages.json", "{}"));

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        var host = builder.BuildModularHost();
        var catalog = host.Services.GetRequiredService<IPluginResourceCatalog>();
        IResourceProvider? provider = null;
        Stream? held = null;
        try
        {
            Assert.Single(catalog.PluginIds, id => string.Equals(id, "sample.resource", StringComparison.OrdinalIgnoreCase));
            provider = Assert.IsAssignableFrom<IResourceProvider>(catalog.GetProvider("SAMPLE.RESOURCE"));
            Assert.Contains("icons.logo", provider.Keys, StringComparer.OrdinalIgnoreCase);

            Assert.True(provider.TryGetUri("ICONS.LOGO", out var uri));
            Assert.Equal("file", uri.Scheme);
            Assert.Equal("logo.png", Path.GetFileName(uri.LocalPath));

            Assert.True(provider.TryOpenRead("icons.logo", out var stream));
            using (stream)
            using (var reader = new StreamReader(stream))
                Assert.Equal("logo-content", reader.ReadToEnd());

            Assert.True(provider.TryOpenRead("messages", out held));
            Assert.False(provider.TryOpenRead("not.declared", out var missing));
            Assert.Null(missing);
            Assert.False(provider.TryOpenRead(" ", out _));
        }
        finally
        {
            host.Dispose();
        }

        Assert.Null(catalog.GetProvider("sample.resource"));
        Assert.NotNull(catalog.PluginIds.Single());
        Assert.False(provider!.TryGetUri("icons.logo", out _));
        Assert.False(provider.TryOpenRead("icons.logo", out _));

        // 已交付的流不因清理被撤销，仍由调用方负责释放。
        using (held!)
        using (var reader = new StreamReader(held))
            Assert.Equal("{}", reader.ReadToEnd());
    }

    [Fact]
    public void Build_RejectsResourcePathWithParentTraversal()
    {
        CreateLoadablePluginDirectory("traversal", "sample.traversal",
            """{ "outside": "../outside.png" }""");

        var failure = BuildAndGetSingleFailure();

        Assert.Equal("sample.traversal", failure.Id);
        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_RejectsRootedResourcePath()
    {
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(_root, "outside.png");
        File.WriteAllText(outside, "outside");
        CreateLoadablePluginDirectory("rooted", "sample.rooted",
            $"{{ \"outside\": {JsonSerializer.Serialize(outside)} }}");

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_RejectsMissingResourceFile()
    {
        CreateLoadablePluginDirectory("missing-file", "sample.missing-file",
            """{ "logo": "assets/absent.png" }""");

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_RejectsDuplicateResourceKeysCaseInsensitively()
    {
        CreateLoadablePluginDirectory("duplicate-keys", "sample.duplicate-keys",
            """{ "icons.logo": "assets/logo.png", "ICONS.LOGO": "assets/logo.png" }""",
            ("assets/logo.png", "logo-content"));

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_PluginWithoutResources_HasNoProviderOrCatalogEntry()
    {
        CreateLoadablePluginDirectory("no-resources", "sample.no-resources");

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        var plugins = host.Services.GetRequiredService<IPluginCatalog>();
        var catalog = host.Services.GetRequiredService<IPluginResourceCatalog>();

        Assert.Single(plugins.Plugins);
        Assert.Empty(catalog.PluginIds);
        Assert.Null(catalog.GetProvider("sample.no-resources"));
    }

    [Fact]
    public void Provider_ReturnsFalseWhenResourceFileRemovedAfterLoad()
    {
        var directory = CreateLoadablePluginDirectory("removed-file", "sample.removed-file",
            """{ "logo": "assets/logo.png" }""",
            ("assets/logo.png", "logo-content"));

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        var provider = host.Services.GetRequiredService<IPluginResourceCatalog>().GetProvider("sample.removed-file");
        Assert.NotNull(provider);

        File.Delete(Path.Combine(directory, "assets", "logo.png"));

        Assert.False(provider!.TryOpenRead("logo", out var stream));
        Assert.Null(stream);
    }

    [Fact]
    public void Build_IsolatesInvalidResourcePathAndKeepsOtherPlugins()
    {
        CreateLoadablePluginDirectory("invalid-path", "sample.invalid-path",
            """{ "logo": "assets/\u0000logo.png" }""");
        CreateLoadablePluginDirectory("valid-neighbor", "sample.valid-neighbor");

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        var catalog = host.Services.GetRequiredService<IPluginCatalog>();

        var plugin = Assert.Single(catalog.Plugins);
        Assert.Equal("sample.valid-neighbor", plugin.Id);
        var failure = Assert.Single(catalog.Failures);
        Assert.Equal("sample.invalid-path", failure.Id);
        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_RejectsExactDuplicateResourceKeys()
    {
        CreateLoadablePluginDirectory("exact-duplicate-keys", "sample.exact-duplicate",
            """{ "logo": "assets/logo.png", "logo": "assets/logo.png" }""",
            ("assets/logo.png", "logo-content"));

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_IsolatesInvalidEntryAssemblyPath()
    {
        var directory = Path.Combine(_root, "invalid-entry");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"),
            """{ "Id": "sample.invalid-entry", "Version": "1.0.0", "EntryAssembly": "sample\u0000.dll", "Required": false }""");

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
        Assert.Contains("路径", failure.Message);
    }

    [Fact]
    public void Build_RejectsResourcePathThroughLink()
    {
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "logo.png"), "outside");

        var directory = CreateLoadablePluginDirectory("linked", "sample.linked",
            """{ "logo": "assets/logo.png" }""");
        CreateDirectoryLinkOrJunction(Path.Combine(directory, "assets"), _outside);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
        Assert.Contains("链接", failure.Message);
    }

    [Fact]
    public void Provider_ReturnsFalseWhenResourceFileLockedExclusively()
    {
        var directory = CreateLoadablePluginDirectory("locked-file", "sample.locked-file",
            """{ "logo": "assets/logo.png" }""",
            ("assets/logo.png", "logo-content"));

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        var provider = host.Services.GetRequiredService<IPluginResourceCatalog>().GetProvider("sample.locked-file");
        Assert.NotNull(provider);

        using var exclusive = new FileStream(Path.Combine(directory, "assets", "logo.png"),
            FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.False(provider!.TryOpenRead("logo", out var stream));
        Assert.Null(stream);
    }

    [Fact]
    public async Task DisposeAsync_RevokesProviderAccess()
    {
        CreateLoadablePluginDirectory("async", "sample.async",
            """{ "logo": "assets/logo.png" }""",
            ("assets/logo.png", "logo-content"));

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        var host = builder.BuildModularHost();
        var provider = host.Services.GetRequiredService<IPluginResourceCatalog>().GetProvider("sample.async");
        Assert.True(provider!.TryGetUri("logo", out _));

        await ((IAsyncDisposable)host).DisposeAsync();

        Assert.False(provider.TryGetUri("logo", out _));
        Assert.False(provider.TryOpenRead("logo", out _));
    }

    [Fact]
    public void Build_TreatsExplicitNullResourcesAsUndeclared()
    {
        CreateLoadablePluginDirectory("null-resources", "sample.null-resources", "null");

        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        var catalog = host.Services.GetRequiredService<IPluginResourceCatalog>();

        Assert.Single(host.Services.GetRequiredService<IPluginCatalog>().Plugins);
        Assert.Empty(catalog.PluginIds);
    }

    [Fact]
    public void Build_WithoutPluginState_DoesNotRegisterResourceCatalog()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting();

        using var host = builder.BuildModularHost();

        Assert.Null(host.Services.GetService<IPluginResourceCatalog>());
    }

    [Fact]
    public void Provider_RejectsDirectoryReplacedByLinkAfterDiscovery()
    {
        var directory = CreateLoadablePluginDirectory("changed", "sample.changed",
            """{ "logo": "assets/logo.png" }""", ("assets/logo.png", "original"));
        using var host = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(_root).BuildModularHost();
        var provider = host.Services.GetRequiredService<IPluginResourceCatalog>().GetProvider("sample.changed")!;
        var assets = Path.Combine(directory, "assets");
        Directory.Move(assets, Path.Combine(directory, "original"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "logo.png"), "outside");
        CreateDirectoryLinkOrJunction(assets, _outside);

        Assert.False(provider.TryGetUri("logo", out _));
        Assert.False(provider.TryOpenRead("logo", out _));
        Directory.Delete(assets);
        Directory.Move(Path.Combine(directory, "original"), assets);
        Assert.True(provider.TryOpenRead("logo", out var stream));
        using var reader = new StreamReader(stream);
        Assert.Equal("original", reader.ReadToEnd());
    }

    [Fact]
    public void Build_RejectsEntryAssemblyBehindDirectoryLink()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "linked-entry")).FullName;
        Directory.CreateDirectory(_outside);
        File.Copy(typeof(PluginResourceTests).Assembly.Location, Path.Combine(_outside, "entry.dll"));
        CreateDirectoryLinkOrJunction(Path.Combine(directory, "bin"), _outside);
        File.WriteAllText(Path.Combine(directory, "plugin.json"),
            """{ "Id": "sample.entry", "Version": "1", "EntryAssembly": "bin/entry.dll", "Required": false }""");

        var failure = BuildAndGetSingleFailure();
        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
        Assert.Contains("链接", failure.Message);
    }

    [Fact]
    public async Task LinkedPluginDirectory_IsRejectedByDiscoveryAndRuntime()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        var link = Path.Combine(_root, "alias");
        using var host = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(_root).BuildModularHost();
        await host.StartAsync();
        CreateDirectoryLinkOrJunction(link, _outside);
        var result = await host.Services.GetRequiredService<IPluginLifecycleService>().LoadAsync(link);
        Assert.Equal("path", result.FailureStage);
        await host.StopAsync();

        var builder = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(_root);
        var error = Assert.Throws<AggregateException>(() => builder.BuildModularHost());
        Assert.Contains("链接", error.ToString());
    }

    [Fact]
    public void Build_RejectsLinkedDiscoveryRootBeforeScanningChildren()
    {
        Directory.CreateDirectory(_outside);
        CreateDirectoryLinkOrJunction(_root, _outside);
        var builder = Host.CreateApplicationBuilder().AddStartupPluginsFromDirectory(_root);
        var error = Assert.Throws<AggregateException>(() => builder.BuildModularHost());
        Assert.Contains("链接", error.ToString());
    }

    private PluginLoadFailure BuildAndGetSingleFailure()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);

        using var host = builder.BuildModularHost();
        Assert.Empty(host.Services.GetRequiredService<IPluginCatalog>().Plugins);
        Assert.Empty(host.Services.GetRequiredService<IPluginResourceCatalog>().PluginIds);
        return Assert.Single(host.Services.GetRequiredService<IPluginCatalog>().Failures);
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, target);
            return;
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() &&
            exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // 符号链接在 Windows 需要特权；目录联接不需要，退化为联接以保证该用例真实执行。
        }

        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(target);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 cmd.exe 创建目录联接。");
        process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (!Directory.Exists(linkPath))
            throw new InvalidOperationException($"无法创建目录链接（符号链接与目录联接均失败）：{error}");
    }

    private string CreateLoadablePluginDirectory(
        string name,
        string id,
        string? resourcesJson = null,
        params (string RelativePath, string Content)[] files)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        File.Copy(typeof(PluginResourceTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        foreach (var (relativePath, content) in files)
        {
            var path = Path.Combine(directory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        var suffix = resourcesJson is null ? string.Empty : $", \"Resources\": {resourcesJson}";
        File.WriteAllText(Path.Combine(directory, "plugin.json"),
            $"{{ \"Id\": \"{id}\", \"Version\": \"1.0.0\", \"EntryAssembly\": \"sample.dll\", \"Required\": false{suffix} }}");
        return directory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root) && (File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
            Directory.Delete(_root);
        else
            DeleteWithRetry(_root);
        DeleteWithRetry(_outside);
    }

    private static void DeleteWithRetry(string directory)
    {
        if (!Directory.Exists(directory)) return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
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
