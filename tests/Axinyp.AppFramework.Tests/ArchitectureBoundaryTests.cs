using System.Reflection;

namespace Axinyp.AppFramework.Tests;

/// <summary>
/// A 层架构门禁：核心程序集不得引用 UI 框架或 Shell 适配器。
/// </summary>
public sealed class ArchitectureBoundaryTests
{
    private static readonly string[] UiAssemblyPrefixes =
    [
        "PresentationFramework",
        "PresentationCore",
        "WindowsBase",
        "System.Windows.Forms",
        "System.Xaml",
        "Avalonia",
        "Microsoft.Maui",
    ];

    [Theory]
    [InlineData("Axinyp.AppFramework")]
    [InlineData("Axinyp.AppFramework.Abstractions")]
    public void CoreAssembly_DoesNotReferenceUiFrameworks(string assemblyName)
    {
        var violations = FindReferencedAssemblies(assemblyName,
            referenced => UiAssemblyPrefixes.Any(prefix =>
                referenced.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

        Assert.True(violations.Count == 0,
            $"{assemblyName} 属于 A 层，不得引用 UI 框架：{string.Join(", ", violations)}");
    }

    [Theory]
    [InlineData("Axinyp.AppFramework")]
    [InlineData("Axinyp.AppFramework.Abstractions")]
    public void CoreAssembly_DoesNotReferenceShellAdapters(string assemblyName)
    {
        var violations = FindReferencedAssemblies(assemblyName,
            referenced => referenced.StartsWith(
                "Axinyp.AppFramework.Wpf", StringComparison.OrdinalIgnoreCase));

        Assert.True(violations.Count == 0,
            $"{assemblyName} 属于 A 层，不得引用 Shell 适配器：{string.Join(", ", violations)}");
    }

    private static List<string> FindReferencedAssemblies(
        string assemblyName,
        Func<string, bool> isForbidden)
    {
        var assembly = Assembly.Load(assemblyName);
        return assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(isForbidden)
            .ToList();
    }
}
