using System.Windows;
using Axinyp.AppFramework.Abstractions.Wpf;
using Microsoft.Extensions.DependencyInjection;
using WhiteBoard.Legacy.Compatibility.Internal;

namespace StellarDraw.Axinyp.Spike;

/// <summary>
/// 最小化消费者 Shell。
/// Axinyp Region 与 legacy plugin View 分别由不同的内容槽位拥有，避免混淆生命周期。
/// </summary>
public partial class MainWindow : Window
{
    private const string StatusRegionName = "Spike.Status";
    private readonly IRegionManager _regionManager;
    private readonly INavigationService _navigationService;
    private readonly MainWindowViewModel _viewModel;
    private readonly LegacyWhiteboardPluginHost _legacyPluginHost;
    private readonly LegacyPluginOptions _legacyPluginOptions;
    private readonly LegacyPluginMessageBus _messageBus = new();
    private IDisposable? _statusRegionRegistration;
    private bool _initialized;

    /// <summary>
    /// 由 Axinyp 窗口管理器创建 Shell。
    /// 公开签名仅暴露框架通用的服务提供程序，legacy compatibility host 及其选项保持消费者内部实现。
    /// </summary>
    public MainWindow(IServiceProvider services)
        : this(
            services.GetRequiredService<IRegionManager>(),
            services.GetRequiredService<INavigationService>(),
            services.GetRequiredService<MainWindowViewModel>(),
            services.GetRequiredService<LegacyWhiteboardPluginHost>(),
            services.GetRequiredService<LegacyPluginOptions>())
    {
    }

    internal MainWindow(
        IRegionManager regionManager,
        INavigationService navigationService,
        MainWindowViewModel viewModel,
        LegacyWhiteboardPluginHost legacyPluginHost,
        LegacyPluginOptions legacyPluginOptions)
    {
        _regionManager = regionManager;
        _navigationService = navigationService;
        _viewModel = viewModel;
        _legacyPluginHost = legacyPluginHost;
        _legacyPluginOptions = legacyPluginOptions;

        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
            return;

        _initialized = true;
        try
        {
            _statusRegionRegistration = _regionManager.RegisterRegion(StatusRegionName, StatusRegionHost);
            var result = await _navigationService.NavigateAsync<StatusRegionViewModel>(StatusRegionName);
            if (!result.Succeeded)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Spike] Region initialization failed: {result.ErrorMessage}");
                _viewModel.Status = "Axinyp Region 初始化失败，请查看应用日志。";
                return;
            }

            if (_legacyPluginOptions.AssemblyPath is null)
            {
                _viewModel.Status = "Axinyp Shell、主题、本地化和 Region 导航均已启动；legacy 白板插件尚未加载。";
                return;
            }

            await _legacyPluginHost.LoadAsync(
                _legacyPluginOptions.AssemblyPath,
                PluginHost,
                _messageBus,
                LegacyHostCapabilities.Offline);
            _viewModel.Status = "Axinyp Shell、主题、本地化、Region 导航和 legacy 白板插件均已启动。";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Spike] Shell initialization failed: {ex}");
            _viewModel.Status = "Spike 初始化失败，请查看应用日志。";
        }
    }

    /// <summary>
    /// 供 App 层协调停机（WpfApplicationLifecycle.BeforeHostStopAsync）在停止宿主前卸载 legacy 插件。
    /// 未加载时为无操作；卸载异常向上传播，由协调停机统一按「保持窗口打开 → 二次关闭强制退出」处理。
    /// </summary>
    internal Task UnloadLegacyPluginAsync() => _legacyPluginHost.UnloadAsync();

    private void OnClosed(object? sender, EventArgs e)
    {
        _statusRegionRegistration?.Dispose();
        _statusRegionRegistration = null;
    }
}
