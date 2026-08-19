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
            "WhiteBoard.Core", "WhiteBoard.UI", "WhiteBoard.Protocol", "WhiteBoard.AI",
            "WhiteBoard.Mcp.Core", "WhiteBoard.Plugin", "WhiteBoard.Legacy.Compatibility",
            "WhiteBoard.Contracts", "WhiteBoard.Contracts.Wpf",
        };

        var references = typeof(ClientHomeViewModel).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(references, reference =>
            reference.Name is not null && legacyRuntimeAssemblyNames.Contains(reference.Name));
    }

    [Fact]
    public async Task LegacyFacade_MapsPublicSessionSnapshotToProductDto()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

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
    public async Task LegacyFacade_WorkspaceCommandsReturnAuthoritativeProductSnapshots()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var initial = await facade.CaptureContentStampAsync();
        var added = await facade.AddPageAsync();
        var selected = await facade.SelectPageAsync(Assert.IsType<WorkspaceOperationResultDto>(added.Value).Workspace.Pages[0].Id);
        var current = await facade.CaptureContentStampAsync();

        Assert.True(initial.Succeeded);
        Assert.True(added.Succeeded);
        Assert.True(Assert.IsType<WorkspaceOperationResultDto>(added.Value).ContentChanged);
        Assert.Equal(2, added.Value.Workspace.Pages.Count);
        Assert.True(selected.Succeeded);
        Assert.False(Assert.IsType<WorkspaceOperationResultDto>(selected.Value).ContentChanged);
        Assert.NotEqual(initial.Value, added.Value.ContentStamp);
        Assert.Equal(added.Value.ContentStamp, current.Value);
        Assert.False(selected.Value.Workspace.History.CanUndo);
        Assert.False(selected.Value.Workspace.History.CanRedo);
    }

    [Fact]
    public async Task LegacyFacade_CreateNewDocumentAndInvalidSelectionStayWithinStableBoundary()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var added = await facade.AddPageAsync();
        var created = await facade.CreateNewDocumentAsync();
        var missing = await facade.SelectPageAsync("missing-page");

        Assert.True(added.Succeeded);
        Assert.True(created.Succeeded);
        Assert.True(Assert.IsType<WorkspaceOperationResultDto>(created.Value).ContentChanged);
        Assert.Single(created.Value.Workspace.Pages);
        Assert.False(created.Value.Workspace.History.CanUndo);
        Assert.False(missing.Succeeded);
        Assert.Equal(ProductErrorCode.PageNotFound, missing.ErrorCode);
        Assert.Null(missing.Value);
    }

    [Fact]
    public async Task LegacyFacade_EmptyHistoryUndoAndRedoReturnUnchangedSnapshots()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var undo = await facade.UndoAsync();
        var redo = await facade.RedoAsync();

        Assert.True(undo.Succeeded);
        Assert.False(Assert.IsType<WorkspaceOperationResultDto>(undo.Value).ContentChanged);
        Assert.True(redo.Succeeded);
        Assert.False(Assert.IsType<WorkspaceOperationResultDto>(redo.Value).ContentChanged);
    }

    [Fact]
    public async Task LegacyFacade_MapsCancellationAndRuntimeFailureToStableErrorCodes()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var cancelled = await facade.CaptureWorkspaceAsync(cancellation.Token);
        await runtime.DisposeAsync();
        var unavailable = await facade.CaptureWorkspaceAsync();

        Assert.Equal(ProductErrorCode.OperationCancelled, cancelled.ErrorCode);
        Assert.Equal(ProductErrorCode.RuntimeUnavailable, unavailable.ErrorCode);
    }

    [Fact]
    public async Task LegacyRuntime_RequestCancellationDoesNotStopStartedSession()
    {
        await using var runtime = new LegacyBoardRuntime();
        using var cancellation = new CancellationTokenSource();

        var first = await runtime.CaptureUiSnapshotAsync(cancellation.Token);
        cancellation.Cancel();

        var second = await runtime.CaptureUiSnapshotAsync();

        Assert.NotNull(first);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task LegacyFacade_MapsAdapterFailureToInternalFailure()
    {
        await using var runtime = new LegacyBoardRuntime(
            static () => throw new InvalidOperationException("test-only failure"));
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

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
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var captured = await facade.CapturePackageSnapshotAsync();
        var replacement = await facade.ReplacePackageAsync(new byte[] { 1, 2, 3 });
        var workspace = await facade.CaptureWorkspaceAsync();

        Assert.True(captured.Succeeded);
        Assert.NotEmpty(Assert.IsType<DocumentPackageSnapshotDto>(captured.Value).Package);
        Assert.False(replacement.Succeeded);
        Assert.Equal(ProductErrorCode.DocumentInvalid, replacement.ErrorCode);
        Assert.True(workspace.Succeeded);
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
        Assert.Equal("page-1", viewModel.SelectedPageId);
        Assert.False(viewModel.CanUndo);
        Assert.False(viewModel.CanRedo);
    }

    [Fact]
    public void AdapterAssembly_DoesNotExportLegacySessionType()
    {
        var exportedTypes = typeof(WhiteboardApplicationServiceCollectionExtensions).Assembly.GetExportedTypes();

        Assert.DoesNotContain(exportedTypes, type =>
            type == typeof(WhiteboardSession) ||
            type.FullName?.Contains("WhiteboardSession", StringComparison.Ordinal) == true);
    }

    private sealed class FakeWhiteboardApplicationFacade : IWhiteboardApplicationFacade
    {
        private static readonly WorkspaceSnapshotDto Workspace = new(
            Revision: 7,
            CanvasSize: new CanvasSizeDto(1920, 1080),
            Pages: [new WorkspacePageDto("page-1", "第一页", "white", 0, 3)],
            CurrentPageId: "page-1",
            CurrentPageIndex: 0,
            History: new HistoryAvailabilityDto(CanUndo: false, CanRedo: false));

        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Success(Workspace));

        public Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([1, 2, 3], "stamp-1")));

        public Task<ApplicationResult<string>> CaptureContentStampAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<string>.Success("stamp-1"));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
            string pageId,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false);

        private static Task<ApplicationResult<WorkspaceOperationResultDto>> CompleteOperationAsync(
            bool changed) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Success(
                new WorkspaceOperationResultDto(changed, Workspace, "stamp-1")));
    }
}
