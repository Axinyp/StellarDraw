using Axinyp.AppFramework.Abstractions.Diagnostics;
using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Internal;

/// <summary>只复制值，不解析业务服务；读取时不占用运行期插件写门闩。</summary>
internal sealed class FrameworkDiagnostics(
    IApplicationLifetime lifetime,
    FrameworkStartupResult startup,
    IModuleCatalog modules,
    IPluginLifecycleService? lifecycle = null,
    IPluginCatalog? catalog = null) : IFrameworkDiagnostics
{
    public FrameworkDiagnosticsSnapshot Capture()
    {
        var capturedAt = DateTimeOffset.UtcNow;
        var state = lifetime.State;
        var progress = startup.Snapshot;
        var registrations = modules.Modules.Select(module => new ModuleDiagnosticsSnapshot(
            module.Descriptor.Id,
            TypeName(module.ModuleType),
            Array.AsReadOnly(module.Descriptor.Dependencies.Select(TypeName).ToArray()))).ToArray();

        var plugins = lifecycle is PluginLifecycleService service
            ? service.GetPlugins(includeDiscoveryFailures: false)
            : lifecycle?.GetPlugins() ?? [];
        var failures = (catalog?.Failures ?? []).Select(failure => new PluginDiscoveryFailureSnapshot(
            failure.Id, failure.Kind, failure.Required, failure.Metadata?.DiagnosticCode,
            failure.Metadata?.EventId, failure.Metadata?.ExceptionType)).ToArray();

        return new(capturedAt, state, progress, Array.AsReadOnly(registrations),
            Array.AsReadOnly(plugins.ToArray()), Array.AsReadOnly(failures));
    }

    private static string TypeName(Type type) => type.FullName ?? type.Name;
}
