using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Operations;
using WhiteBoard.Client.LegacyAdapters;
using WhiteBoard.Client.ViewModels;
using WhiteBoard.Contracts.Models;
using WhiteBoard.Contracts.Services;
using WhiteBoard.Core.Domain;
using WhiteBoard.Core.Domain.Objects;
using WhiteBoard.Core.Services;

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
    public async Task LegacyFacade_MapsCurrentCanvasObjectsInZOrderWithoutLegacyTypes()
    {
        WhiteboardSession? session = null;
        await using var runtime = new LegacyBoardRuntime(
            () => session = new WhiteboardSession());
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var initial = await facade.CaptureWorkspaceAsync();
        Assert.True(initial.Succeeded);
        Assert.NotNull(session);

        var shape = new ShapeObject(
            ShapeType.Rectangle,
            0xFF112233,
            0xFF445566,
            3,
            true,
            20,
            20,
            120,
            80)
        {
            ZIndex = 10,
        };
        var path = new PathObject(
            "M 0 0 L 100 0 L 50 80 Z",
            0x00000000,
            0xFF00AAFF,
            2,
            false)
        {
            ZIndex = 20,
        };
        var stroke = new StrokeObject(
            [
                new PressurePoint(10, 10, 0.5f, 1),
                new PressurePoint(80, 50, 0.8f, 2),
            ],
            new StrokeStyle(PenType.Pen, InkType.Normal, 0xFFAA5500, 4))
        {
            ZIndex = 30,
        };
        var text = new TextObject(
            "只读文本",
            new TextStyle("Segoe UI", 18, false, false, 0xFF000000),
            200,
            100,
            180,
            40)
        {
            ZIndex = 40,
        };

        await session!.AddShapeAsync(shape);
        await session.AddPathAsync(path);
        await session.AddStrokeAsync(stroke);
        await session.AddTextObjectAsync(text);

        var result = await facade.CaptureWorkspaceAsync();

        Assert.True(result.Succeeded);
        var workspace = Assert.IsType<WorkspaceSnapshotDto>(result.Value);
        Assert.Equal(workspace.CurrentPageId, workspace.CurrentCanvas.PageId);
        Assert.Equal(workspace.CanvasSize, workspace.CurrentCanvas.CanvasSize);
        Assert.Equal(
            [10, 20, 30, 40],
            workspace.CurrentCanvas.Objects.Select(canvasObject => canvasObject.ZIndex));
        Assert.IsType<CanvasShapeDto>(workspace.CurrentCanvas.Objects[0]);
        Assert.IsType<CanvasPathDto>(workspace.CurrentCanvas.Objects[1]);
        Assert.IsType<CanvasStrokeDto>(workspace.CurrentCanvas.Objects[2]);
        Assert.IsType<CanvasTextDto>(workspace.CurrentCanvas.Objects[3]);
        Assert.DoesNotContain(
            workspace.CurrentCanvas.Objects,
            canvasObject => canvasObject.GetType().Name.Contains("PageModel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyFacade_UnsupportedLegacyObjectMapsToPlaceholderWithoutLeakingReference()
    {
        var collaboration = new TestCollaborationAdapter();
        WhiteboardSession? session = null;
        await using var runtime = new LegacyBoardRuntime(
            () => session = new WhiteboardSession(collaboration));
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var initial = await facade.CaptureWorkspaceAsync();
        var workspace = Assert.IsType<WorkspaceSnapshotDto>(initial.Value);
        session!.StateChanged += _ => collaboration.EventApplied.TrySetResult();
        var unsupported = new TableObject(new TableData(1, 1), 40, 40, 200, 100)
        {
            ZIndex = 10,
        };
        collaboration.Publish(new ObjectAddedEvent(
            Guid.NewGuid().ToString("N"),
            workspace.CurrentPageId,
            unsupported.Id.ToString(),
            "test-client",
            DateTimeOffset.UtcNow,
            PageSerializer.SerializeObject(unsupported),
            Guid.NewGuid().ToString("N"),
            null));
        await collaboration.EventApplied.Task;

        var result = await facade.CaptureWorkspaceAsync();

        Assert.True(result.Succeeded);
        var updated = Assert.IsType<WorkspaceSnapshotDto>(result.Value);
        var placeholder = Assert.Single(updated.CurrentCanvas.Objects);
        var canvasPlaceholder = Assert.IsType<CanvasPlaceholderDto>(placeholder);
        Assert.Equal(CanvasPlaceholderKind.Unsupported, canvasPlaceholder.Kind);
        Assert.DoesNotContain("TableData", canvasPlaceholder.GetType().ToString(), StringComparison.Ordinal);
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
        var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
        Assert.Equal("page-1", canvas.PageId);
        Assert.Equal(7, canvas.Revision);
        Assert.Equal(new CanvasSizeDto(1920, 1080), canvas.CanvasSize);
        Assert.False(viewModel.CanUndo);
        Assert.False(viewModel.CanRedo);
    }

    [Fact]
    public async Task ProductOperationCoordinator_SerializesOperationsAndAdvancesGeneration()
    {
        using var coordinator = new ProductOperationCoordinator();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();

        var first = coordinator.ExecuteAsync(async () =>
        {
            executionOrder.Add("first-start");
            firstStarted.TrySetResult();
            await releaseFirst.Task;
            executionOrder.Add("first-end");
            return true;
        }, advancesGeneration: static changed => changed);
        await firstStarted.Task;

        var second = coordinator.ExecuteAsync(() =>
        {
            executionOrder.Add("second");
            return Task.FromResult("second-result");
        });

        Assert.False(second.IsCompleted);
        releaseFirst.TrySetResult();

        var firstResult = await first;
        var secondResult = await second;

        Assert.Equal(["first-start", "first-end", "second"], executionOrder);
        Assert.Equal(0, firstResult.StartingGeneration);
        Assert.Equal(1, firstResult.CompletionGeneration);
        Assert.Equal(2, secondResult.Sequence);
        Assert.Equal("second-result", secondResult.Value);
    }

    [Fact]
    public async Task ClientHome_RapidPageSelectionsConvergeToLatestIntent()
    {
        using var coordinator = new ProductOperationCoordinator();
        var facade = new DelayedSelectionFacade();
        var viewModel = new ClientHomeViewModel(facade, coordinator: coordinator);
        await viewModel.RefreshAsync();

        viewModel.SelectedPageId = "page-2";
        await facade.FirstSelectionStarted.Task;
        viewModel.SelectedPageId = "page-1";
        viewModel.SelectedPageId = "page-3";

        facade.ReleaseFirstSelection.TrySetResult();
        await viewModel.SelectPageCommand.ExecuteAsync(null);

        Assert.Equal(["page-2", "page-3"], facade.SelectedPageIds);
        Assert.Equal("page-3", viewModel.SelectedPageId);
        Assert.Equal("page-3", viewModel.CurrentPage?.Id);
        var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
        Assert.Equal("page-3", canvas.PageId);
        Assert.Equal(3, canvas.Revision);
        Assert.Equal(new CanvasSizeDto(1920, 1080), canvas.CanvasSize);
        Assert.Equal(3, viewModel.Revision);
    }

    [Fact]
    public void AdapterAssembly_DoesNotExportLegacySessionType()
    {
        var exportedTypes = typeof(WhiteboardApplicationServiceCollectionExtensions).Assembly.GetExportedTypes();

        Assert.DoesNotContain(exportedTypes, type =>
            type == typeof(WhiteboardSession) ||
            type.FullName?.Contains("WhiteboardSession", StringComparison.Ordinal) == true);
    }

    private sealed class TestCollaborationAdapter : ICollaborationAdapter
    {
        private readonly Channel<WhiteboardEvent> _events = Channel.CreateUnbounded<WhiteboardEvent>();

        public bool IsActive => true;

        public TaskCompletionSource EventApplied { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnLocalEventAsync(WhiteboardEvent evt) => default;

        public void Publish(WhiteboardEvent evt) => _events.Writer.TryWrite(evt);

        public async IAsyncEnumerable<WhiteboardEvent> RemoteEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var evt in _events.Reader.ReadAllAsync(cancellationToken))
                yield return evt;
        }
    }

    private sealed class DelayedSelectionFacade : IWhiteboardApplicationFacade
    {
        private static readonly WorkspaceSnapshotDto InitialWorkspace = CreateWorkspace("page-1", 1);

        public TaskCompletionSource FirstSelectionStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstSelection { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> SelectedPageIds { get; } = [];

        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Success(InitialWorkspace));

        public Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<string>> CaptureContentStampAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<string>.Success("stamp"));

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public async Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
            string pageId,
            CancellationToken cancellationToken = default)
        {
            SelectedPageIds.Add(pageId);
            if (SelectedPageIds.Count == 1)
            {
                FirstSelectionStarted.TrySetResult();
                await ReleaseFirstSelection.Task;
            }

            var revision = pageId switch
            {
                "page-2" => 2,
                "page-3" => 3,
                _ => 1,
            };
            return ApplicationResult<WorkspaceOperationResultDto>.Success(
                new WorkspaceOperationResultDto(
                    ContentChanged: false,
                    Workspace: CreateWorkspace(pageId, revision),
                    ContentStamp: "stamp"));
        }

        public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
            ProductStrokeInputDto stroke,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
            float x,
            float y,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
            IReadOnlyList<string> objectIds,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
            float dx,
            float dy,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
            IReadOnlyList<ProductObjectBoundsDto> bounds,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
            float angleDegrees,
            float pivotX,
            float pivotY,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
            ProductImageInputDto image,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
            ProductTextInputDto text,
            CancellationToken cancellationToken = default) =>
            CompleteOperationAsync("page-1", 1, contentChanged: true);

        private static Task<ApplicationResult<WorkspaceOperationResultDto>> CompleteOperationAsync(
            string currentPageId,
            long revision,
            bool contentChanged) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Success(
                new WorkspaceOperationResultDto(
                    contentChanged,
                    CreateWorkspace(currentPageId, revision),
                    "stamp")));

        private static WorkspaceSnapshotDto CreateWorkspace(string currentPageId, long revision) =>
            new(
                revision,
                new CanvasSizeDto(1920, 1080),
                [
                    new WorkspacePageDto("page-1", "第一页", "white", 0, revision),
                    new WorkspacePageDto("page-2", "第二页", "white", 1, revision),
                    new WorkspacePageDto("page-3", "第三页", "white", 2, revision),
                ],
                currentPageId,
                currentPageId switch
                {
                    "page-2" => 1,
                    "page-3" => 2,
                    _ => 0,
                },
                new HistoryAvailabilityDto(false, false),
                CreateCanvas(currentPageId, revision));

        private static CanvasSnapshotDto CreateCanvas(string pageId, long revision) =>
            new(pageId, revision, new CanvasSizeDto(1920, 1080), "white", []);
    }

    private sealed class FakeWhiteboardApplicationFacade : IWhiteboardApplicationFacade
    {
        private static readonly WorkspaceSnapshotDto Workspace = new(
            Revision: 7,
            CanvasSize: new CanvasSizeDto(1920, 1080),
            Pages: [new WorkspacePageDto("page-1", "第一页", "white", 0, 3)],
            CurrentPageId: "page-1",
            CurrentPageIndex: 0,
            History: new HistoryAvailabilityDto(CanUndo: false, CanRedo: false),
            CurrentCanvas: new CanvasSnapshotDto(
                "page-1",
                7,
                new CanvasSizeDto(1920, 1080),
                "white",
                []));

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

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
            ProductStrokeInputDto stroke,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
            float x,
            float y,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
            IReadOnlyList<string> objectIds,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
            float dx,
            float dy,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
            IReadOnlyList<ProductObjectBoundsDto> bounds,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
            float angleDegrees,
            float pivotX,
            float pivotY,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
            ProductImageInputDto image,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
            ProductTextInputDto text,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true);

        private static Task<ApplicationResult<WorkspaceOperationResultDto>> CompleteOperationAsync(
            bool changed) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Success(
                new WorkspaceOperationResultDto(changed, Workspace, "stamp-1")));
    }
}
