using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

internal sealed record StartupPluginDiagnostic(PluginLoadFailure Failure, Exception? Exception);
