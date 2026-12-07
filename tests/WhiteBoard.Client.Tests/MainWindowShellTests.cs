using System.ComponentModel;
using WhiteBoard.Client.Application.Contracts;

namespace WhiteBoard.Client.Tests;

public sealed class MainWindowShellTests
{
    [Fact]
    public async Task Shell_Loaded_NavigatesToClientHomeAndUnregistersRegionWhenClosed()
    {
        await Sta.RunAsync(async () =>
        {
            var services = CreateServices(includeHomeView: true);
            using var provider = services.BuildServiceProvider();
            var regions = provider.GetRequiredService<IRegionManager>();
            var viewModel = provider.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow(provider);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            window.Show();
            Assert.True(await window.WaitForInitialNavigationAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await WaitForInitializationAsync(viewModel);

            var regionHost = Assert.IsType<ContentControl>(window.FindName("MainRegionHost"));
            Assert.Null(window.FindName("PluginHost"));
            Assert.IsType<ClientHomeView>(regionHost.Content);
            Assert.False(viewModel.HasShellError);
            Assert.False(viewModel.IsInitializing);
            Assert.True(regions.IsRegistered("WhiteBoard.Client.Main"));

            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(regions.IsRegistered("WhiteBoard.Client.Main"));
            Assert.Null(regionHost.Content);
        });
    }

    [Fact]
    public async Task Shell_Loaded_WhenNavigationCannotCreateView_ShowsSafeDiagnosticAndLeavesProductShellEmpty()
    {
        await Sta.RunAsync(async () =>
        {
            var services = CreateServices(includeHomeView: false);
            using var provider = services.BuildServiceProvider();
            var regions = provider.GetRequiredService<IRegionManager>();
            var viewModel = provider.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow(provider);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            window.Show();
            Assert.False(await window.WaitForInitialNavigationAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await WaitForInitializationAsync(viewModel);

            Assert.True(viewModel.HasShellError);
            Assert.Equal("navigation.view-composition-failed", viewModel.ShellDiagnosticCode);
            Assert.Equal("Shell 初始化未能完成，请查看应用日志。", viewModel.ShellMessage);
            Assert.Null(Assert.IsType<ContentControl>(window.FindName("MainRegionHost")).Content);

            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(regions.IsRegistered("WhiteBoard.Client.Main"));
        });
    }

    [Fact]
    public void ShellStatus_AfterFailure_DoesNotReplaceSafeFailureMessage()
    {
        var viewModel = new MainWindowViewModel();
        viewModel.ReportShellFailure("Shell 初始化未能完成，请查看应用日志。", "navigation.view-composition-failed");

        viewModel.ReportShellStatus("正式产品模式已就绪。");

        Assert.Equal("Shell 初始化未能完成，请查看应用日志。", viewModel.ShellMessage);
        Assert.Equal("navigation.view-composition-failed", viewModel.ShellDiagnosticCode);
    }

    [Fact]
    public void Title_ReflectsDocumentNameAndUnsavedState()
    {
        var viewModel = new MainWindowViewModel();

        viewModel.UpdateDocumentState("未命名白板", hasUnsavedChanges: false);
        Assert.Equal("未命名白板 · 星绘白板 · 正式客户端", viewModel.Title);

        viewModel.UpdateDocumentState("board.sdwb", hasUnsavedChanges: true);
        Assert.Equal("board.sdwb * · 星绘白板 · 正式客户端", viewModel.Title);

        viewModel.UpdateDocumentState(null, hasUnsavedChanges: false);
        Assert.Equal("星绘白板 · 正式客户端", viewModel.Title);
    }

    private static ServiceCollection CreateServices(bool includeHomeView)
    {
        var services = new ServiceCollection();
        services.AddWpfPresentation();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<IWhiteboardApplicationFacade>(new ShellFacade());
        services.AddTransient<ClientHomeViewModel>(serviceProvider =>
            new ClientHomeViewModel(
                serviceProvider.GetRequiredService<IWhiteboardApplicationFacade>()));
        if (includeHomeView)
            services.AddView<ClientHomeViewModel, ClientHomeView>();
        return services;
    }

    private sealed class ShellFacade : IWhiteboardApplicationFacade
    {
        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<string>> CaptureContentStampAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<string>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
            string pageId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
            ProductStrokeInputDto stroke,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
            float x,
            float y,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
            IReadOnlyList<string> objectIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
            float dx,
            float dy,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
            IReadOnlyList<ProductObjectBoundsDto> bounds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
            float angleDegrees,
            float pivotX,
            float pivotY,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
            ProductImageInputDto image,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
            ProductTextInputDto text,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));
    }

    private static async Task WaitForInitializationAsync(MainWindowViewModel viewModel)
    {
        if (!viewModel.IsInitializing)
            return;

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? handler = null;
        handler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.IsInitializing) && !viewModel.IsInitializing)
                completed.TrySetResult();
        };
        viewModel.PropertyChanged += handler;
        try
        {
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            viewModel.PropertyChanged -= handler;
        }
    }
}
