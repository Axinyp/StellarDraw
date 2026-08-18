using Microsoft.Extensions.DependencyInjection;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.LegacyAdapters;
using WhiteBoard.Client.ViewModels;
using WhiteBoard.Core.Domain;

namespace WhiteBoard.Client.Tests;

public sealed class ApplicationFacadeContractsTests
{
    [Fact]
    public async Task FakeFacade_ReturnsOnlyImmutableWorkspaceDto()
    {
        IWhiteboardApplicationFacade facade = new FakeWhiteboardApplicationFacade();

        var result = await facade.CaptureWorkspaceAsync();

        Assert.True(result.Succeeded);
        Assert.Null(result.ErrorCode);
        var workspace = Assert.IsType<WorkspaceSnapshotDto>(result.Value);
        Assert.Equal(7, workspace.Revision);
        Assert.Single(workspace.Pages);
        Assert.Equal("page-1", workspace.CurrentPageId);
    }

    [Fact]
    public void ClientAssembly_DoesNotReferenceLegacyRuntimeAssemblies()
    {
        var legacyRuntimeAssemblyNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "WhiteBoard.Core",
            "WhiteBoard.UI",
            "WhiteBoard.Protocol",
            "WhiteBoard.AI",
            "WhiteBoard.Mcp.Core",
            "WhiteBoard.Plugin",
            "WhiteBoard.Legacy.Compatibility",
            "WhiteBoard.Contracts",
            "WhiteBoard.Contracts.Wpf",
        };

        var references = typeof(ClientHomeViewModel).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(references, reference =>
            reference.Name is not null && legacyRuntimeAssemblyNames.Contains(reference.Name));
    }

    [Fact]
    public async Task LegacyFacade_MapsPublicSessionSnapshotToProductDto()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade =
            new LegacyWhiteboardApplicationFacade(runtime);

        var result = await facade.CaptureWorkspaceAsync();

        Assert.True(result.Succeeded);
        var workspace = Assert.IsType<WorkspaceSnapshotDto>(result.Value);
        Assert.Equal(1920, workspace.CanvasSize.Width);
        Assert.Equal(1080, workspace.CanvasSize.Height);
        Assert.Single(workspace.Pages);
        Assert.Equal(workspace.CurrentPageId, workspace.Pages[0].Id);
        Assert.Equal(0, workspace.CurrentPageIndex);
    }

    [Fact]
    public async Task LegacyFacade_MapsCancellationToStableErrorCode()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade =
            new LegacyWhiteboardApplicationFacade(runtime);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await facade.CaptureWorkspaceAsync(cancellation.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(ProductErrorCode.OperationCancelled, result.ErrorCode);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task LegacyFacade_MapsRuntimeUnavailableWithoutRawException()
    {
        var runtime = new LegacyBoardRuntime();
        await runtime.DisposeAsync();
        IWhiteboardApplicationFacade facade =
            new LegacyWhiteboardApplicationFacade(runtime);

        var result = await facade.CaptureWorkspaceAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(ProductErrorCode.RuntimeUnavailable, result.ErrorCode);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task LegacyFacade_MapsAdapterFailureToInternalFailure()
    {
        await using var runtime = new LegacyBoardRuntime(
            static () => throw new InvalidOperationException("test-only failure"));
        IWhiteboardApplicationFacade facade =
            new LegacyWhiteboardApplicationFacade(runtime);

        var result = await facade.CaptureWorkspaceAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(ProductErrorCode.InternalFailure, result.ErrorCode);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task ApplicationServices_ResolveProductFacadeWithoutLegacyTypeBoundary()
    {
        var services = new ServiceCollection();
        services.AddWhiteboardApplication();

        await using var provider = services.BuildServiceProvider();
        var facade = provider.GetRequiredService<IWhiteboardApplicationFacade>();

        Assert.IsType<LegacyWhiteboardApplicationFacade>(facade);
    }

    [Fact]
    public async Task LegacyFacade_CapturesPackageAndRejectsInvalidReplacement()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade =
            new LegacyWhiteboardApplicationFacade(runtime);

        var captured = await facade.CapturePackageAsync();
        var replacement = await facade.ReplacePackageAsync(new byte[] { 1, 2, 3 });
        var workspace = await facade.CaptureWorkspaceAsync();

        Assert.True(captured.Succeeded);
        Assert.NotEmpty(Assert.IsType<byte[]>(captured.Value));
        Assert.False(replacement.Succeeded);
        Assert.Equal(ProductErrorCode.DocumentInvalid, replacement.ErrorCode);
        Assert.True(workspace.Succeeded);
        Assert.NotNull(workspace.Value);
    }

    [Fact]
    public async Task LegacyRuntime_DisposeIsIdempotent()
    {
        var runtime = new LegacyBoardRuntime();

        await runtime.DisposeAsync();
        await runtime.DisposeAsync();
    }

    [Fact]
    public async Task ClientHome_RefreshesOnlyProductWorkspaceState()
    {
        var viewModel = new ClientHomeViewModel(new FakeWhiteboardApplicationFacade());

        await viewModel.RefreshAsync();

        Assert.Equal(7, viewModel.Revision);
        Assert.Single(viewModel.Pages);
        Assert.Equal("page-1", viewModel.CurrentPage?.Id);
        Assert.False(viewModel.CanUndo);
        Assert.False(viewModel.CanRedo);
    }

    [Fact]
    public void AdapterAssembly_DoesNotExportLegacySessionType()
    {
        var exportedTypes = typeof(WhiteboardApplicationServiceCollectionExtensions)
            .Assembly
            .GetExportedTypes();

        Assert.DoesNotContain(exportedTypes, type =>
            type == typeof(WhiteboardSession) ||
            type.FullName?.Contains("WhiteboardSession", StringComparison.Ordinal) == true);
    }
    private sealed class FakeWhiteboardApplicationFacade : IWhiteboardApplicationFacade
    {
        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default)
        {
            var workspace = new WorkspaceSnapshotDto(
                Revision: 7,
                CanvasSize: new CanvasSizeDto(1920, 1080),
                Pages: [new WorkspacePageDto("page-1", "第一页", "white", 0, 3)],
                CurrentPageId: "page-1",
                CurrentPageIndex: 0,
                History: new HistoryAvailabilityDto(CanUndo: false, CanRedo: false));
            return Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Success(workspace));
        }

        public Task<ApplicationResult<byte[]>> CapturePackageAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<byte[]>.Success([1, 2, 3]));

        public Task<ApplicationResult<bool>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<bool>.Success(true));
    }
}
