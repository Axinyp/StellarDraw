using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Modules;

// This is a characterization test, not a requirement to keep WindowsDesktop in D1-4.
#if WINDOWS
const bool expectDesktop = true;
#else
const bool expectDesktop = false;
#endif
var contracts = typeof(IModule).Assembly;
var references = contracts.GetReferencedAssemblies().Select(a => a.Name).ToArray();
var navigation = contracts.GetType("Axinyp.AppFramework.Abstractions.Wpf.INavigationService");
if (typeof(ICommandRegistry).Assembly != contracts || (navigation != null) != expectDesktop ||
    references.Contains("PresentationFramework") != expectDesktop ||
    references.Contains("WindowsBase") != expectDesktop)
    throw new InvalidOperationException($"Unexpected contract surface: {string.Join(", ", references)}");

#if WPF_ADAPTER
await WpfPresentation.RunOnDispatcherAsync(HostProbe.RunAsync).WaitAsync(TimeSpan.FromSeconds(30));
#elif WITH_HOST
await HostProbe.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
if (OperatingSystem.IsLinux()) await LinuxSettingsProbe.RunAsync();
#endif
if (!expectDesktop && AppDomain.CurrentDomain.GetAssemblies().Any(a =>
    a.GetName().Name is "PresentationFramework" or "PresentationCore" or "WindowsBase" or "Axinyp.AppFramework.Wpf"))
    throw new InvalidOperationException("The portable consumer loaded a desktop assembly.");
Console.WriteLine($"Contracts: navigation={navigation != null}, desktop={expectDesktop}");
