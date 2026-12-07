using System.Windows;
using System.Windows.Controls;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Input;
using WhiteBoard.Client.Controls;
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
        CanvasPreview.EraseCommitter = EraseAtAsync;
        CanvasPreview.SelectionCommitter = SetSelectionAsync;
        CanvasPreview.MoveCommitter = MoveSelectionAsync;
        CanvasPreview.ResizeCommitter = ResizeSelectionAsync;
        CanvasPreview.RotateCommitter = RotateSelectionAsync;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceRequested || DataContext is not ClientHomeViewModel viewModel)
            return;

        _workspaceRequested = true;
        await viewModel.RefreshAsync();
        Focus();
    }

    private void OnSelectToolToggled(object sender, RoutedEventArgs e)
    {
        CanvasPreview.Tool = SelectToolToggle.IsChecked == true
            ? ProductCanvasTool.Select
            : ProductCanvasTool.Ink;
    }

    private void OnTextInputOverlayChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (TextInputOverlay.Visibility == Visibility.Visible)
            TextInputBox.Focus();
    }

    private async Task CommitInkStrokeAsync(IReadOnlyList<ProductInkPoint> points)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.CommitInkStrokeAsync(points);
    }

    private async Task EraseAtAsync(float x, float y)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.EraseAtAsync(x, y);
    }

    private async Task SetSelectionAsync(IReadOnlyList<string> objectIds)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.SetSelectionAsync(objectIds);
    }

    private async Task MoveSelectionAsync(float dx, float dy)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.MoveSelectionAsync(dx, dy);
    }

    private async Task ResizeSelectionAsync(IReadOnlyList<ProductObjectBoundsDto> bounds)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.ResizeSelectionAsync(bounds);
    }

    private async Task RotateSelectionAsync(float angleDegrees, float pivotX, float pivotY)
    {
        if (DataContext is ClientHomeViewModel viewModel)
            await viewModel.RotateSelectionAsync(angleDegrees, pivotX, pivotY);
    }
}
