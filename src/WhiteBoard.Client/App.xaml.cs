using System.Globalization;
using System.IO;
using System.Resources;
using System.Windows;
using Axinyp.Wpf.Hosting.Extensions;
using Axinyp.Wpf.Hosting.Abstractions.Wpf;
using Axinyp.Wpf.Hosting.Abstractions.Wpf.Themes;
using Axinyp.Wpf.Hosting.Wpf;
using Axinyp.Wpf.Hosting.Wpf.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WhiteBoard.Client.Internal.PluginHosting;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.LegacyAdapters;
using WhiteBoard.Client.ViewModels;
using WhiteBoard.Client.Views;
using WhiteBoard.Legacy.Compatibility.Internal;

namespace WhiteBoard.Client;

/// <summary>
/// WhiteBoard.Client 的 WPF 宿主入口。
/// 当前实现承载 legacy WPF plugin 视图，但不将它纳入 Axinyp 模块体系或导出其运行时状态。
/// </summary>
public partial class App : System.Windows.Application
{
    private readonly LegacyWhiteboardPluginHost _legacyPluginHost = new();
    private readonly InMemoryMessageBus _messageBus = new();
    private readonly ClientHostCapabilities _hostCapabilities = ClientHostCapabilities.Instance;

    /// <summary>
    /// 构建 Axinyp 宿主，等待 Shell 完成首次 Region 导航后再加载 legacy plugin。
    /// </summary>
    /// <param name="e">启动参数。</param>
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        MainWindow? shell = null;
        await WpfApplicationLifecycle.RunAsync(this, new WpfApplicationLifecycleOptions
        {
            HostFactory = () => BuildHost(e.Args),
            ShellFactory = async host =>
            {
                var windowManager = host.Services.GetRequiredService<IWindowManager>();
                shell = (MainWindow)await windowManager.ShowAsync<MainWindowViewModel>();
                shell.ShowStatus("正在初始化 Shell…");
                return shell;
            },
            AfterShellShownAsync = async (host, _) =>
            {
                if (await shell!.WaitForInitialNavigationAsync())
                    await LoadPluginAsync(host, shell);
                else
                    shell.ShowStatus("Shell 初始化未完成，未加载白板插件。");

                ScheduleAutoCloseForVerification(shell);
            },
            BeforeHostStopAsync = async () =>
            {
                shell?.ShowStatus("正在关闭白板插件与宿主…");
                await _legacyPluginHost.UnloadAsync();
            },
            FailureCaption = "WhiteBoard.Client",
            StartupFailureMessage = "客户端无法启动，请查看应用日志后重试。",
            ShutdownFailureMessage = "客户端关闭未能完成，请查看应用日志；再次关闭窗口将强制退出。",
        });
    }

    /// <summary>
    /// 在窗口关闭和宿主释放后，只报告 ALC 是否仍等待 GC；不把 pending 诊断伪报为回收成功。
    /// </summary>
    protected override void OnExit(ExitEventArgs e)
    {
        _legacyPluginHost.VerifyAlcUnloaded();
        base.OnExit(e);
    }

    private static IHost BuildHost(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.AddModularHosting();
        builder.Services.AddJsonSettings(options => options.ApplicationName = "StellarDraw");
        builder.Services.AddResxLocalization(options =>
        {
            options.DefaultCulture = CultureInfo.GetCultureInfo("zh-CN");
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("zh-CN"));
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("en-US"));
            options.ResourceManagers.Add(new ResourceManager("WhiteBoard.Client.Resources.Strings", typeof(App).Assembly));
        });
        builder.Services.AddWpfPresentation();
        builder.Services.AddWpfLocalizationBindings();
        builder.Services.AddWpfThemes(options =>
        {
            options.Themes.Add(new ThemeDescriptor("light", "Light",
                new Uri("pack://application:,,,/WhiteBoard.Client;component/Themes/Light.xaml"), true));
            options.Themes.Add(new ThemeDescriptor("dark", "Dark",
                new Uri("pack://application:,,,/WhiteBoard.Client;component/Themes/Dark.xaml")));
        });

        builder.Services.AddSingleton<MainWindowViewModel>();
        builder.Services.AddTransient<ClientHomeViewModel>(serviceProvider =>
            new ClientHomeViewModel(
                serviceProvider.GetRequiredService<IWhiteboardApplicationFacade>(),
                serviceProvider.GetRequiredService<IWhiteboardDocumentStore>(),
                serviceProvider.GetRequiredService<IWhiteboardFilePicker>()));
        builder.Services.AddSingleton<IWhiteboardDocumentStore>(
            _ => new FileWhiteboardDocumentStore());
        builder.Services.AddSingleton<IWhiteboardFilePicker>(
            _ => new NativeWhiteboardFilePicker());
        builder.Services.AddWhiteboardApplication();
        builder.Services.AddView<MainWindowViewModel, MainWindow>();
        builder.Services.AddView<ClientHomeViewModel, ClientHomeView>();

        return builder.BuildModularHost();
    }

    private async Task LoadPluginAsync(IHost host, MainWindow shell)
    {
        var pluginDllPath = FindPluginDll();
        if (pluginDllPath is null)
        {
            shell.ShowStatus($"未找到插件 DLL，请先构建 WhiteBoard.Plugin：{DefaultPluginDir()}");
            return;
        }

        try
        {
            await _legacyPluginHost.LoadAsync(
                pluginDllPath,
                shell.LegacyPluginHost,
                _messageBus,
                _hostCapabilities);
            shell.ShowStatus("白板插件已加载。");
        }
        catch (Exception ex)
        {
            host.Services.GetService<ILogger<App>>()?.LogError(ex, "白板插件加载失败。");
            shell.ShowStatus("白板插件未能加载，请查看应用日志。");
            MessageBox.Show("白板插件未能加载，请查看应用日志。", "插件加载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void ScheduleAutoCloseForVerification(MainWindow shell)
    {
        var raw = Environment.GetEnvironmentVariable("WHITEBOARD_CLIENT_AUTOCLOSE_SECONDS");
        if (!int.TryParse(raw, out var seconds) || seconds <= 0)
            return;

        shell.ShowStatus($"自动验证模式已启用，将在 {seconds} 秒后关闭窗口…");
        Console.WriteLine($"[Client:AutoClose] Scheduled after {seconds} seconds.");

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            await shell.Dispatcher.InvokeAsync(shell.Close);
        });
    }

    private static string? FindPluginDll()
    {
        var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDirectory, "plugins", "whiteboard", "WhiteBoard.Plugin.dll"),
            Path.Combine(baseDirectory, "WhiteBoard.Plugin.dll"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string DefaultPluginDir()
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "whiteboard");
}
