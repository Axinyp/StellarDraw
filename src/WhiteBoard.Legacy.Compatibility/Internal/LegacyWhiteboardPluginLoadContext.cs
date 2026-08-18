using System.Reflection;
using System.Runtime.Loader;

namespace WhiteBoard.Legacy.Compatibility.Internal;

internal sealed class LegacyWhiteboardPluginLoadContext : AssemblyLoadContext
{
    private static readonly HashSet<string> SharedAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsBase",
        "PresentationCore",
        "PresentationFramework",
        "System.Xaml",
        "WhiteBoard.Contracts",
        "WhiteBoard.Contracts.Wpf",
        "System.Text.Json",
        "System.Runtime",
    };

    private readonly AssemblyDependencyResolver _resolver;

    internal LegacyWhiteboardPluginLoadContext(string pluginAssemblyPath)
        : base("WhiteBoard.Legacy.Compatibility", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (SharedAssemblies.Contains(assemblyName.Name ?? string.Empty))
            return null;

        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        return assemblyPath is null ? null : LoadFromAssemblyPath(assemblyPath);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return libraryPath is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(libraryPath);
    }
}
