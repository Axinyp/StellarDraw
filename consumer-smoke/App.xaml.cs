using System.Globalization;
using System.Resources;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Abstractions.Wpf;
using Axinyp.AppFramework.Wpf;
using Axinyp.AppFramework.Wpf.Extensions;
using Axinyp.AppFramework.Abstractions.Wpf.Themes;

namespace ConsumerSmoke;

/// <summary>
/// 本地 NuGet 消费验证入口。
/// 该项目不依赖源码 ProjectReference，只依赖刚刚打出的本地包，
/// 用于验证包消费者是否能按 README 的方式完成恢复、编译与最小宿主装配。
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// 启动临时消费验证应用。
    /// 这里的代码刻意保持最小化，只验证包接入路径，不做实际运行展示。
    /// </summary>
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        await WpfApplicationLifecycle.RunAsync(this, new WpfApplicationLifecycleOptions
        {
            HostFactory = () => BuildHost(e.Args),
            ShellFactory = async host =>
            {
                var windowManager = host.Services.GetRequiredService<IWindowManager>();
                return await windowManager.ShowAsync<MainWindowViewModel>();
            },
            FailureCaption = "ConsumerSmoke",
            StartupFailureMessage = "包消费验证宿主无法启动，请查看应用日志后重试。",
            ShutdownFailureMessage = "包消费验证宿主关闭未能完成，请查看应用日志；再次关闭窗口将强制退出。",
        });
    }

    private static IHost BuildHost(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.AddModularHosting();
        builder.Services.AddJsonSettings(options => options.ApplicationName = "ConsumerSmoke");
        builder.Services.AddResxLocalization(options =>
        {
            options.DefaultCulture = CultureInfo.GetCultureInfo("zh-CN");
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("zh-CN"));
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("en-US"));
            options.ResourceManagers.Add(new ResourceManager("ConsumerSmoke.Resources.Strings", typeof(App).Assembly));
        });
        builder.Services.AddWpfPresentation();
        builder.Services.AddWpfLocalizationBindings();
        builder.Services.AddWpfThemes(options =>
        {
            options.Themes.Add(new ThemeDescriptor("light", "Light",
                new Uri("pack://application:,,,/ConsumerSmoke;component/Themes/Light.xaml"), true));
            options.Themes.Add(new ThemeDescriptor("dark", "Dark",
                new Uri("pack://application:,,,/ConsumerSmoke;component/Themes/Dark.xaml")));
        });

        builder.Services.AddSingleton<MainWindowViewModel>();
        builder.Services.AddView<MainWindowViewModel, MainWindow>();

        return builder.BuildModularHost();
    }
}
