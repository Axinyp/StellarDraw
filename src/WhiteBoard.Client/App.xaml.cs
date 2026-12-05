using System.Globalization;
using System.Resources;
using System.Windows;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Abstractions.Wpf;
using Axinyp.AppFramework.Abstractions.Wpf.Themes;
using Axinyp.AppFramework.Wpf;
using Axinyp.AppFramework.Wpf.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.Application.Operations;
using WhiteBoard.Client.LegacyAdapters;
using WhiteBoard.Client.ViewModels;
using WhiteBoard.Client.Views;

namespace WhiteBoard.Client;

/// <summary>
/// WhiteBoard.Client 的 WPF 宿主入口。
/// 正式 Client 只启动产品 facade/runtime；legacy plugin compatibility 由独立验证轨承载。
/// </summary>
public partial class App : System.Windows.Application
{
    /// <summary>
    /// 构建 Axinyp 宿主并启动正式产品工作区。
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
                shell.ShowStatus("正在初始化正式产品工作区…");
                return shell;
            },
            AfterShellShownAsync = async (_, _) =>
            {
                if (await shell!.WaitForInitialNavigationAsync())
                    shell.ShowStatus("正式产品模式已就绪。");
                else
                    shell.ShowStatus("正式产品工作区初始化未完成。");

                ScheduleAutoCloseForVerification(shell);
            },
            BeforeHostStopAsync = async () =>
            {
                if (shell is not { } window)
                    return;

                // 状态文字更新属于 UI 亲和工作：业务收尾在线程池执行，必须调度回 Dispatcher；
                // 真实应用退出期间 Dispatcher 不再推进，此时跳过（宿主仍会停止与释放）。
                var dispatcher = window.Dispatcher;
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                try
                {
                    await dispatcher.InvokeAsync(() => window.ShowStatus("正在关闭正式产品工作区…")).Task;
                }
                catch (OperationCanceledException)
                {
                    // 调度后 Dispatcher 关闭：排队的收尾被取消，已无法执行。
                }
            },
            FailureCaption = "WhiteBoard.Client",
            StartupFailureMessage = "客户端无法启动，请查看应用日志后重试。",
            ShutdownFailureMessage = "客户端关闭未能完成，请查看应用日志；再次关闭窗口将强制退出。",
        });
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
        builder.Services.AddScoped<IProductOperationCoordinator, ProductOperationCoordinator>();
        builder.Services.AddTransient<ClientHomeViewModel>(serviceProvider =>
            new ClientHomeViewModel(
                serviceProvider.GetRequiredService<IWhiteboardApplicationFacade>(),
                serviceProvider.GetRequiredService<IWhiteboardDocumentStore>(),
                serviceProvider.GetRequiredService<IWhiteboardFilePicker>(),
                serviceProvider.GetRequiredService<IProductOperationCoordinator>()));
        builder.Services.AddSingleton<IWhiteboardDocumentStore>(
            _ => new FileWhiteboardDocumentStore());
        builder.Services.AddSingleton<IWhiteboardFilePicker>(
            _ => new NativeWhiteboardFilePicker());
        builder.Services.AddWhiteboardApplication();
        builder.Services.AddView<MainWindowViewModel, MainWindow>();
        builder.Services.AddView<ClientHomeViewModel, ClientHomeView>();

        return builder.BuildModularHost();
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
}
