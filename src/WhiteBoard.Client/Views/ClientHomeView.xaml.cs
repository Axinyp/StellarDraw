using System.Windows;
using System.Windows.Controls;
using WhiteBoard.Client.Application.Input;
using WhiteBoard.Client.ViewModels;

namespace WhiteBoard.Client.Views;

/// <summary>
/// 由 Axinyp View 映射创建的产品工作区首页。
/// </summary>
public partial class ClientHomeView : UserControl
{
    private bool _workspaceRequested;

    /// <summary>
    /// 创建首页视图。
    /// </summary>
    public ClientHomeView()
    {
        InitializeComponent();
        CanvasPreview.StrokeCommitter = CommitInkStrokeAsync;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceRequested || DataContext is not ClientHomeViewModel viewModel)
            return;

        _workspaceRequested = true;
        await viewModel.RefreshAsync();
    }

    private async Task CommitInkStrokeAsync(IReadOnlyList<ProductInkPoint> points)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.CommitInkStrokeAsync(points);
    }
}
