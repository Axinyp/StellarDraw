using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Axinyp.AppFramework.Abstractions.Settings;
using Axinyp.AppFramework.Abstractions.Startup;
using Axinyp.AppFramework.Abstractions.Wpf.Themes;
using Axinyp.AppFramework.Wpf.Extensions;

namespace Axinyp.AppFramework.Wpf.Tests;

public sealed class ThemeServiceTests
{
    private static readonly Uri LightThemeUri = new(
        "pack://application:,,,/Axinyp.AppFramework.Wpf.Tests;component/Themes/Light.xaml");
    private static readonly Uri DarkThemeUri = new(
        "pack://application:,,,/Axinyp.AppFramework.Wpf.Tests;component/Themes/Dark.xaml");

    [Fact]
    public async Task ApplyAsync_ReplacesMergedDictionaryPersistsThemeAndRaisesChanged()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new MemorySettingsStore();
            var services = CreateServices(settings);
            using var provider = services.BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();
            var initialCount = Application.Current.Resources.MergedDictionaries.Count;
            var changed = 0;
            themes.ThemeChanged += (_, _) => changed++;

            await themes.ApplyAsync("light");

            var lightDictionary = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
            Assert.Equal("Light", lightDictionary["TestTheme"]);
            Assert.Equal("light", themes.CurrentTheme.Id);
            Assert.Equal("light", await settings.GetAsync<string?>("ui.theme", null));

            await themes.ApplyAsync("dark");

            var remaining = Application.Current.Resources.MergedDictionaries.Skip(initialCount).ToList();
            var darkDictionary = Assert.Single(remaining);
            Assert.NotSame(lightDictionary, darkDictionary);
            Assert.Equal("Dark", darkDictionary["TestTheme"]);
            Assert.Equal("dark", themes.CurrentTheme.Id);
            Assert.Equal("dark", await settings.GetAsync<string?>("ui.theme", null));
            Assert.Equal(2, changed);

            Application.Current.Resources.MergedDictionaries.Remove(darkDictionary);
        });
    }

    [Fact]
    public async Task StartupTask_RestoresSavedThemeAndFallsBackWhenSavedValueIsInvalid()
    {
        await Sta.RunAsync(async () =>
        {
            var savedSettings = new MemorySettingsStore();
            await savedSettings.SetAsync("ui.theme", "dark");
            using (var provider = CreateServices(savedSettings).BuildServiceProvider())
            {
                var dictionary = await ExecuteStartupAsync(provider);
                Assert.Equal("dark", provider.GetRequiredService<IThemeService>().CurrentTheme.Id);
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }

            var invalidSettings = new MemorySettingsStore();
            await invalidSettings.SetAsync("ui.theme", "missing");
            using (var provider = CreateServices(invalidSettings).BuildServiceProvider())
            {
                var dictionary = await ExecuteStartupAsync(provider);
                Assert.Equal("light", provider.GetRequiredService<IThemeService>().CurrentTheme.Id);
                Assert.Equal("light", await invalidSettings.GetAsync<string?>("ui.theme", null));
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }
        });
    }

    [Fact]
    public async Task ApplyAsync_WhenDispatcherIsUnavailable_DoesNotPersistTheme()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new MemorySettingsStore();
            var services = CreateServices(settings);
            services.AddSingleton<IUiDispatcher>(new RejectingUiDispatcher(Application.Current.Dispatcher));
            using var provider = services.BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();

            await Assert.ThrowsAsync<InvalidOperationException>(() => themes.ApplyAsync("light").AsTask());

            Assert.Null(await settings.GetAsync<string?>("ui.theme", null));
        });
    }

    [Fact]
    public async Task ApplyAsync_RaisesThemeChangedOnApplicationDispatcher()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new MemorySettingsStore();
            using var provider = CreateServices(settings).BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();
            var initialCount = Application.Current.Resources.MergedDictionaries.Count;
            var eventWasOnDispatcher = false;
            themes.ThemeChanged += (_, _) => eventWasOnDispatcher = Application.Current.Dispatcher.CheckAccess();

            await themes.ApplyAsync("light");

            Assert.True(eventWasOnDispatcher);
            var dictionary = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
            Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        });
    }

    [Fact]
    public async Task ApplyAsync_WhenThemeResourceCannotLoad_KeepsPreviouslyAppliedThemeAndSetting()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new MemorySettingsStore();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ISettingsStore>(settings);
            services.AddWpfThemes(options =>
            {
                options.Themes.Add(new ThemeDescriptor("light", "Light", LightThemeUri, true));
                options.Themes.Add(new ThemeDescriptor("missing", "Missing", new Uri(
                    "pack://application:,,,/Axinyp.AppFramework.Wpf.Tests;component/Themes/Missing.xaml")));
            });
            using var provider = services.BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();
            var initialCount = Application.Current.Resources.MergedDictionaries.Count;

            await themes.ApplyAsync("light");
            var applied = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));

            await Assert.ThrowsAnyAsync<Exception>(() => themes.ApplyAsync("missing").AsTask());

            Assert.Same(applied, Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount)));
            Assert.Equal("light", themes.CurrentTheme.Id);
            Assert.Equal("light", await settings.GetAsync<string?>("ui.theme", null));
            Application.Current.Resources.MergedDictionaries.Remove(applied);
        });
    }

    [Fact]
    public async Task ApplyAsync_WhenPersistingThemeFails_RollsBackAppliedDictionaryAndCurrentTheme()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new FailingSettingsStore();
            var services = CreateServices(settings);
            using var provider = services.BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();
            var initialCount = Application.Current.Resources.MergedDictionaries.Count;

            settings.AllowWrites = true;
            await themes.ApplyAsync("light");
            var lightDictionary = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
            settings.AllowWrites = false;

            await Assert.ThrowsAsync<InvalidOperationException>(() => themes.ApplyAsync("dark").AsTask());

            Assert.Same(lightDictionary, Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount)));
            Assert.Equal("light", themes.CurrentTheme.Id);
            Application.Current.Resources.MergedDictionaries.Remove(lightDictionary);
        });
    }

    [Fact]
    public async Task ApplyAsync_ConcurrentApplications_SerializeInsteadOfInterleaving()
    {
        await Sta.RunAsync(async () =>
        {
            var settings = new BlockingSettingsStore();
            var services = CreateServices(settings);
            using var provider = services.BuildServiceProvider();
            var themes = provider.GetRequiredService<IThemeService>();
            var initialCount = Application.Current.Resources.MergedDictionaries.Count;

            var light = themes.ApplyAsync("light").AsTask();
            await settings.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var dark = themes.ApplyAsync("dark").AsTask();
            for (var i = 0; i < 5; i++)
                await Application.Current.Dispatcher.InvokeAsync(
                    static () => { }, System.Windows.Threading.DispatcherPriority.Background);

            // 第二次切换必须在第一次的「应用 + 持久化」临界区结束前保持排队：
            // 否则它会移除 light 字典，light 的失败回滚将留下双主题字典与错误的 CurrentTheme。
            Assert.False(dark.IsCompleted);
            var pending = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
            Assert.Equal("Light", pending["TestTheme"]);
            Assert.Equal("light", themes.CurrentTheme.Id);

            settings.ReleaseWrites();
            await light.WaitAsync(TimeSpan.FromSeconds(5));
            await dark.WaitAsync(TimeSpan.FromSeconds(5));

            var final = Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
            Assert.Equal("Dark", final["TestTheme"]);
            Assert.Equal("dark", themes.CurrentTheme.Id);
            Application.Current.Resources.MergedDictionaries.Remove(final);
        });
    }

    private static ServiceCollection CreateServices(ISettingsStore settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISettingsStore>(settings);
        services.AddWpfThemes(options =>
        {
            options.Themes.Add(new ThemeDescriptor("light", "Light", LightThemeUri, true));
            options.Themes.Add(new ThemeDescriptor("dark", "Dark", DarkThemeUri));
        });
        return services;
    }

    private static async Task<ResourceDictionary> ExecuteStartupAsync(ServiceProvider provider)
    {
        var initialCount = Application.Current.Resources.MergedDictionaries.Count;
        var startup = Assert.Single(provider.GetServices<IStartupTask>());
        await startup.ExecuteAsync(CancellationToken.None);
        return Assert.Single(Application.Current.Resources.MergedDictionaries.Skip(initialCount));
    }

    private sealed class FailingSettingsStore : ISettingsStore
    {
        public bool AllowWrites { get; set; }

        public ValueTask<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(defaultValue);

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            if (!AllowWrites)
                throw new InvalidOperationException("Expected settings persistence failure.");
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class BlockingSettingsStore : ISettingsStore
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(defaultValue);

        public async ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            WriteStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public void ReleaseWrites() => _release.TrySetResult();
    }

    private sealed class MemorySettingsStore : ISettingsStore
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public ValueTask<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_values.TryGetValue(key, out var value) && value is T typed ? typed : defaultValue);

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_values.Remove(key));
    }
}
