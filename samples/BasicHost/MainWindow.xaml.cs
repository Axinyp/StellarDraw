using System.Windows;

namespace Axinyp.AppFramework.Samples.BasicHost;

/// <summary>
/// 主窗口。DataContext 由 IWindowManager 在显示时统一绑定，
/// 避免 View 构造和窗口管理路径分别解析出不同的 ViewModel 实例。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>
    /// 初始化主窗口视图。
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
    }
}
