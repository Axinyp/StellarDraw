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
using Axinyp.AppFramework.Samples.BasicHost.ViewModels;

namespace Axinyp.AppFramework.Samples.BasicHost;

/// <summary>
/// 基础样例宿主入口。
/// 演示如何基于「Generic Host + DI + 显式 View 注册」启动一个最小 WPF 应用。
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// 启动样例应用并构建模块化 WPF 宿主。
    /// 启停失败处理与窗口关闭协调由框架生命周期统一负责。
    /// </summary>
    /// <param name="e">启动参数。</param>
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
            FailureCaption = "Axinyp BasicHost",
            StartupFailureMessage = "样例宿主无法启动，请查看应用日志后重试。",
            ShutdownFailureMessage = "样例宿主关闭未能完成，请查看应用日志；再次关闭窗口将强制退出。",
        });
    }

    private static IHost BuildHost(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.AddModularHosting();
        builder.Services.AddJsonSettings(options => options.ApplicationName = "Axinyp.AppFramework.BasicHost");
        builder.Services.AddResxLocalization(options =>
        {
            options.DefaultCulture = CultureInfo.GetCultureInfo("zh-CN");
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("zh-CN"));
            options.SupportedCultures.Add(CultureInfo.GetCultureInfo("en-US"));
            options.ResourceManagers.Add(new ResourceManager("Axinyp.AppFramework.Samples.BasicHost.Resources.Strings", typeof(App).Assembly));
        });
        builder.Services.AddWpfPresentation();
        builder.Services.AddWpfLocalizationBindings();
        builder.Services.AddWpfThemes(options =>
        {
            options.Themes.Add(new ThemeDescriptor("light", "Light",
                new Uri("pack://application:,,,/Axinyp.AppFramework.Samples.BasicHost;component/Themes/Light.xaml"), true));
            options.Themes.Add(new ThemeDescriptor("dark", "Dark",
                new Uri("pack://application:,,,/Axinyp.AppFramework.Samples.BasicHost;component/Themes/Dark.xaml")));
        });

        // ViewModel 生命周期由业务决定；View 映射显式注册且 View 始终保持 transient。
        builder.Services.AddSingleton<MainWindowViewModel>();
        builder.Services.AddView<MainWindowViewModel, MainWindow>();

        return builder.BuildModularHost();
    }
}
