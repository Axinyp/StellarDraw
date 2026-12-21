#if !WPF_ADAPTER
using Axinyp.AppFramework.Abstractions.Settings;
using Axinyp.AppFramework.Extensions;
using Microsoft.Extensions.DependencyInjection;

internal static class LinuxSettingsProbe
{
    // This runs in the standalone portable consumer, not a concurrent unit-test process.
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = Directory.CreateTempSubdirectory("axinyp-settings-");
        try
        {
            var dataHome = Path.Combine(root.FullName, "data");
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
            const string app = "Reports";
            var path = new SettingsStoreOptions { ApplicationName = app }.GetFilePath();
            var directory = Path.Combine(dataHome, app);
            if (path != Path.Combine(directory, "settings.json") || Directory.Exists(dataHome))
                throw new InvalidOperationException("Expected a non-creating absolute XDG path on first use.");

            var services = new ServiceCollection().AddJsonSettings(options => options.ApplicationName = app);
            using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<ISettingsStore>();
            await store.SetAsync("format", "pdf");
            if (Directory.Exists(Path.Combine(dataHome, "REPORTS")))
                throw new InvalidOperationException("Linux verification requires a case-sensitive temporary volume.");
            var original = await File.ReadAllBytesAsync(path);
            var mode = File.GetUnixFileMode(directory);
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    await store.SetAsync("format", "svg");
                    throw new InvalidOperationException("Write succeeded without directory write permission. Run as non-root.");
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
                var persisted = await File.ReadAllBytesAsync(path);
                if (await store.GetAsync("format", "") != "pdf" ||
                    !original.SequenceEqual(persisted) || Directory.EnumerateFiles(directory, "*.tmp").Any())
                    throw new InvalidOperationException("Failed save changed settings or left a temporary file.");
            }
            finally { File.SetUnixFileMode(directory, mode); }

            await store.SetAsync("format", "svg");
            using var reloaded = services.BuildServiceProvider();
            if (await reloaded.GetRequiredService<ISettingsStore>().GetAsync("format", "") != "svg")
                throw new InvalidOperationException("Save did not recover after restoring permissions.");
            Console.WriteLine("Linux: XDG first use, case-sensitive volume, read-only rollback and retry passed");
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            root.Delete(recursive: true);
        }
    }
}
#endif
