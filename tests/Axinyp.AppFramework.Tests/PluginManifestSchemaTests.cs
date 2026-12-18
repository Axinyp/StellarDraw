using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Extensions;

namespace Axinyp.AppFramework.Tests;

public sealed class PluginManifestSchemaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Axinyp-WpfHosting-Schema-{Guid.NewGuid():N}");

    [Fact]
    public void Build_DefaultsRuntimeAndKeepsProtocolVersionUnset()
    {
        CreateLoadablePluginDirectory("default", """
        { "Id": "sample.default", "Version": "1.0.0", "EntryAssembly": "sample.dll" }
        """);

        using var host = BuildHost();
        var plugin = Assert.Single(host.Services.GetRequiredService<IPluginCatalog>().Plugins);

        Assert.Equal(PluginManifest.DotNetInProcessRuntime, plugin.Runtime);
        Assert.Null(plugin.ProtocolVersion);
    }

    [Fact]
    public void Build_AcceptsExplicitSchemaRuntimeAndProtocolVersion()
    {
        CreateLoadablePluginDirectory("explicit", """
        {
          "Id": "sample.explicit", "Version": "1.0.0", "EntryAssembly": "sample.dll",
          "schemaVersion": 1, "runtime": "DOTNET-INPROCESS", "protocolVersion": 2
        }
        """);

        using var host = BuildHost();
        var plugin = Assert.Single(host.Services.GetRequiredService<IPluginCatalog>().Plugins);

        Assert.Equal(PluginManifest.DotNetInProcessRuntime, plugin.Runtime);
        Assert.Equal(2, plugin.ProtocolVersion);
        Assert.Empty(host.Services.GetRequiredService<IPluginCatalog>().Failures);
    }

    [Theory]
    [InlineData("process")]
    [InlineData("metadata")]
    [InlineData("webview")]
    public void Build_RejectsUnsupportedRuntime(string runtime)
    {
        CreateLoadablePluginDirectory("unsupported-runtime", $$"""
        { "Id": "sample.unsupported", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false, "Runtime": "{{runtime}}" }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal("sample.unsupported", failure.Id);
        Assert.Equal(PluginLoadFailureKind.ManifestUnsupported, failure.Kind);
        Assert.Equal("plugin.discovery.ManifestUnsupported", failure.Metadata?.DiagnosticCode);
    }

    [Fact]
    public void Build_RejectsUnknownTopLevelField()
    {
        CreateLoadablePluginDirectory("unknown-field", """
        { "Id": "sample.unknown", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false, "entryAssebmlyTypo": "x" }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestUnsupported, failure.Kind);
        Assert.Contains("entryAssebmlyTypo", failure.Message);
    }

    [Fact]
    public void Build_RejectsUnsupportedSchemaVersion()
    {
        CreateLoadablePluginDirectory("schema-v2", """
        { "Id": "sample.schema2", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false, "SchemaVersion": 2 }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestUnsupported, failure.Kind);
    }

    [Fact]
    public void Build_RejectsEmptyRuntime()
    {
        CreateLoadablePluginDirectory("empty-runtime", """
        { "Id": "sample.empty-runtime", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false, "Runtime": "  " }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Build_RejectsNonPositiveProtocolVersion(int protocolVersion)
    {
        CreateLoadablePluginDirectory("bad-protocol", $$"""
        { "Id": "sample.bad-protocol", "Version": "1.0.0", "EntryAssembly": "sample.dll", "Required": false, "ProtocolVersion": {{protocolVersion}} }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
    }

    [Fact]
    public void Build_RejectsNonObjectManifestRoot_AsRequiredFailure()
    {
        // 无法从非对象清单声明 required=false：按必需插件阻断宿主构建。
        CreateLoadablePluginDirectory("array-root", """
        [ { "Id": "sample.array" } ]
        """);

        var exception = Assert.Throws<AggregateException>(() => BuildHost());

        var inner = Assert.Single(exception.InnerExceptions);
        Assert.Contains("manifest", inner.Message);
        Assert.Contains("顶层必须是 JSON 对象", inner.Message);
    }

    [Fact]
    public void Build_RejectsUnsupportedSchemaBeforeTypedBinding()
    {
        // 未来 schema 可能改变既有字段结构：schema 判定必须先于 v1 强类型绑定，
        // 否则会在 Dependencies 绑定处抛出 JsonException 而误报为 ManifestInvalid。
        CreateLoadablePluginDirectory("schema-v2-shape", """
        {
          "Id": "sample.schema2-shape", "Version": "1.0.0", "EntryAssembly": "sample.dll",
          "schemaVersion": 2, "required": false, "dependencies": [ { "id": "sample.shared" } ]
        }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestUnsupported, failure.Kind);
        Assert.Equal("plugin.discovery.ManifestUnsupported", failure.Metadata?.DiagnosticCode);
    }

    [Fact]
    public void PluginLoadFailureKind_NumericValuesAreStable()
    {
        // 既有类别已被旧消费者编译为数值：只能追加到末尾，不能中间插入。
        Assert.Equal(0, (int)PluginLoadFailureKind.ManifestMissing);
        Assert.Equal(1, (int)PluginLoadFailureKind.ManifestInvalid);
        Assert.Equal(2, (int)PluginLoadFailureKind.DuplicatePluginId);
        Assert.Equal(3, (int)PluginLoadFailureKind.MissingDependency);
        Assert.Equal(4, (int)PluginLoadFailureKind.DependencyCycle);
        Assert.Equal(5, (int)PluginLoadFailureKind.DependencyFailed);
        Assert.Equal(6, (int)PluginLoadFailureKind.EntryAssemblyMissing);
        Assert.Equal(7, (int)PluginLoadFailureKind.AssemblyLoadFailed);
        Assert.Equal(8, (int)PluginLoadFailureKind.ModuleDiscoveryFailed);
        Assert.Equal(9, (int)PluginLoadFailureKind.ModuleActivationFailed);
        Assert.Equal(10, (int)PluginLoadFailureKind.ManifestUnsupported);
    }

    [Fact]
    public void PluginDescriptor_KeepsLegacyConstructorAndDeconstruct()
    {
        // 已编译消费者依赖原六参数构造函数与六元素解构：新字段只能以 init 属性追加。
        var descriptor = new PluginDescriptor(
            "sample.id", "1.0.0", "/plugins/sample", "sample.dll", ["sample.shared"], ["Sample.Module"]);

        var (id, version, directory, entryAssembly, dependencies, moduleTypes) = descriptor;

        Assert.Equal("sample.id", id);
        Assert.Equal("1.0.0", version);
        Assert.Equal("/plugins/sample", directory);
        Assert.Equal("sample.dll", entryAssembly);
        Assert.Equal(["sample.shared"], dependencies);
        Assert.Equal(["Sample.Module"], moduleTypes);
        Assert.Equal(PluginManifest.DotNetInProcessRuntime, descriptor.Runtime);
        Assert.Null(descriptor.ProtocolVersion);
    }

    [Theory]
    [InlineData("\"2\"")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("-2147483649")]
    [InlineData("true")]
    public void Build_RejectsSchemaVersionWithInvalidType(string schemaVersionJson)
    {
        CreateLoadablePluginDirectory("bad-schema-type", $$"""
        { "Id": "sample.bad-schema-type", "Version": "1.0.0", "EntryAssembly": "sample.dll", "required": false, "schemaVersion": {{schemaVersionJson}} }
        """);

        var failure = BuildAndGetSingleFailure();

        Assert.Equal(PluginLoadFailureKind.ManifestInvalid, failure.Kind);
        Assert.Equal("plugin.discovery.ManifestInvalid", failure.Metadata?.DiagnosticCode);
    }

    [Fact]
    public void Build_TreatsExplicitNullSchemaVersionAsUnspecified()
    {
        // JSON null 与字段缺省同义：按 v1 处理，不因显式 null 拒绝合法插件。
        CreateLoadablePluginDirectory("null-schema", """
        { "Id": "sample.null-schema", "Version": "1.0.0", "EntryAssembly": "sample.dll", "schemaVersion": null }
        """);

        using var host = BuildHost();
        var catalog = host.Services.GetRequiredService<IPluginCatalog>();

        Assert.Empty(catalog.Failures);
        var plugin = Assert.Single(catalog.Plugins);
        Assert.Equal(PluginManifest.DotNetInProcessRuntime, plugin.Runtime);
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddModularHosting().AddStartupPluginsFromDirectory(_root);
        return builder.BuildModularHost();
    }

    private PluginLoadFailure BuildAndGetSingleFailure()
    {
        using var host = BuildHost();
        Assert.Empty(host.Services.GetRequiredService<IPluginCatalog>().Plugins);
        return Assert.Single(host.Services.GetRequiredService<IPluginCatalog>().Failures);
    }

    private string CreateLoadablePluginDirectory(string name, string manifestJson)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        File.Copy(typeof(PluginManifestSchemaTests).Assembly.Location, Path.Combine(directory, "sample.dll"));
        File.WriteAllText(Path.Combine(directory, "plugin.json"), manifestJson);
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
