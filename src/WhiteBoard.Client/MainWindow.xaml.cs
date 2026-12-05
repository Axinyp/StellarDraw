using System.ComponentModel;
using System.Windows;
using Axinyp.AppFramework.Abstractions.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WhiteBoard.Client.ViewModels;
using WhiteBoard.Client.Views;

namespace WhiteBoard.Client;

/// <summary>
/// WhiteBoard.Client 的主窗口宿主。
/// 正式 Shell 只承载 Axinyp Region，不直接承载 legacy plugin 视图。
/// </summary>
public partial class MainWindow : Window
{
    private const string MainRegionName = "WhiteBoard.Client.Main";
    private readonly IRegionManager _regionManager;
    private readonly INavigationService _navigationService;
    private readonly MainWindowViewModel _viewModel;
    private readonly ILogger<MainWindow> _logger;
    private readonly TaskCompletionSource<bool> _initialNavigation =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _mainRegionRegistration;
    private DocumentViewModel? _document;
    private bool _initialized;
    private bool _closeConfirmed;

    /// <summary>
    /// 由 Axinyp 窗口管理器通过当前窗口作用域创建 Shell。
    /// </summary>
    /// <param name="services">当前窗口作用域的服务提供程序。</param>
    public MainWindow(IServiceProvider services)
        : this(
            services.GetRequiredService<IRegionManager>(),
            services.GetRequiredService<INavigationService>(),
            services.GetRequiredService<MainWindowViewModel>(),
            services.GetRequiredService<ILogger<MainWindow>>())
    {
    }

    internal MainWindow(
        IRegionManager regionManager,
        INavigationService navigationService,
        MainWindowViewModel viewModel,
        ILogger<MainWindow> logger)
    {
        _regionManager = regionManager;
        _navigationService = navigationService;
        _viewModel = viewModel;
        _logger = logger;

        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    internal Task<bool> WaitForInitialNavigationAsync() => _initialNavigation.Task;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
            return;

        _initialized = true;
        try
        {
            _mainRegionRegistration = _regionManager.RegisterRegion(MainRegionName, MainRegionHost);
            var result = await _navigationService.NavigateAsync<ClientHomeViewModel>(MainRegionName);
            if (result.Succeeded)
            {
                _viewModel.ReportShellReady("Axinyp Shell 与 Region 导航已启动。");
                if (!TryAttachDocumentState())
                    MainRegionHost.LayoutUpdated += OnMainRegionLayoutUpdated;
                _initialNavigation.TrySetResult(true);
                return;
            }

            _viewModel.ReportShellFailure(
                "Shell 初始化未能完成，请查看应用日志。",
                result.DiagnosticCode);
            _logger.LogError(
                "WhiteBoard.Client Shell 导航失败。{FailureKind} {DiagnosticCode}",
                result.FailureKind,
                result.DiagnosticCode);
            _initialNavigation.TrySetResult(false);
        }
        catch (Exception ex)
        {
            _viewModel.ReportShellFailure("Shell 初始化未能完成，请查看应用日志。");
            _logger.LogError(ex, "WhiteBoard.Client Shell 初始化失败。");
            _initialNavigation.TrySetResult(false);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        MainRegionHost.LayoutUpdated -= OnMainRegionLayoutUpdated;
        if (_document is not null)
        {
            _document.PropertyChanged -= OnDocumentPropertyChanged;
            _document = null;
        }

        _mainRegionRegistration?.Dispose();
        _mainRegionRegistration = null;
        _initialNavigation.TrySetResult(false);
    }

    /// <inheritdoc />
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_closeConfirmed || _document is not { HasUnsavedChanges: true })
        {
            base.OnClosing(e);
            return;
        }

        // 模态对话框在部分远程桌面/安全管控环境不可见地阻塞，这里用窗口内确认层替代。
        e.Cancel = true;
        CloseConfirmOverlay.Visibility = Visibility.Visible;
        CloseSaveButton.Focus();
    }

    private async void OnCloseSaveClick(object sender, RoutedEventArgs e)
    {
        if (_document is not { } document)
        {
            CloseConfirmOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        CloseSaveButton.IsEnabled = false;
        try
        {
            await document.SaveCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "关闭前保存文档失败。");
            _viewModel.ReportShellStatus("关闭前保存失败，窗口保持打开。");
            return;
        }
        finally
        {
            CloseSaveButton.IsEnabled = true;
        }

        if (document.HasUnsavedChanges)
        {
            _viewModel.ReportShellStatus("文档仍有未保存更改，窗口保持打开。");
            return;
        }

        CloseAfterConfirmation();
    }

    private void OnCloseDiscardClick(object sender, RoutedEventArgs e) => CloseAfterConfirmation();

    private void OnCloseCancelClick(object sender, RoutedEventArgs e) =>
        CloseConfirmOverlay.Visibility = Visibility.Collapsed;

    private void CloseAfterConfirmation()
    {
        CloseConfirmOverlay.Visibility = Visibility.Collapsed;
        _closeConfirmed = true;
        Close();
    }

    private void OnMainRegionLayoutUpdated(object? sender, EventArgs e)
    {
        if (TryAttachDocumentState())
            MainRegionHost.LayoutUpdated -= OnMainRegionLayoutUpdated;
    }

    private bool TryAttachDocumentState()
    {
        if (_document is not null)
            return true;

        if (MainRegionHost.Content is not FrameworkElement view ||
            view.DataContext is not ClientHomeViewModel { Document: { } document })
        {
            return false;
        }

        _document = document;
        _document.PropertyChanged += OnDocumentPropertyChanged;
        UpdateWindowTitle();
        return true;
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.DisplayName)
            or nameof(DocumentViewModel.HasUnsavedChanges))
        {
            UpdateWindowTitle();
        }
    }

    private void UpdateWindowTitle() =>
        _viewModel.UpdateDocumentState(_document?.DisplayName, _document?.HasUnsavedChanges ?? false);

    /// <summary>
    /// 更新已脱敏的 Shell 状态。
    /// </summary>
    /// <param name="text">用户可见状态。</param>
    public void ShowStatus(string text) => _viewModel.ReportShellStatus(text);
}
