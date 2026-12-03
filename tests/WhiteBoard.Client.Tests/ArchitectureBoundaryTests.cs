using System.Reflection;

namespace WhiteBoard.Client.Tests;

/// <summary>
/// A 层架构门禁：产品契约与 legacy 适配器不得引用 UI 框架或 Shell 适配器。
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
    [InlineData("WhiteBoard.Client.Application.Contracts")]
    [InlineData("WhiteBoard.Client.LegacyAdapters")]
    public void CoreAssembly_DoesNotReferenceUiFrameworks(string assemblyName)
    {
        var violations = FindReferencedAssemblies(assemblyName,
            referenced => UiAssemblyPrefixes.Any(prefix =>
                referenced.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

        Assert.True(violations.Count == 0,
            $"{assemblyName} 属于 A 层，不得引用 UI 框架：{string.Join(", ", violations)}");
    }

    [Theory]
    [InlineData("WhiteBoard.Client.Application.Contracts")]
    [InlineData("WhiteBoard.Client.LegacyAdapters")]
    public void CoreAssembly_DoesNotReferenceShellAdapters(string assemblyName)
    {
        var violations = FindReferencedAssemblies(assemblyName,
            referenced => referenced.StartsWith(
                "Axinyp.AppFramework.Wpf", StringComparison.OrdinalIgnoreCase));

        Assert.True(violations.Count == 0,
            $"{assemblyName} 属于 A 层，不得引用 Shell 适配器：{string.Join(", ", violations)}");
    }

    [Fact]
    public void Detector_FlagsKnownWpfAssembly()
    {
        var violations = FindReferencedAssemblies("WhiteBoard.Client",
            referenced => UiAssemblyPrefixes.Any(prefix =>
                referenced.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

        Assert.Contains("PresentationFramework", violations);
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
