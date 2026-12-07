using System.IO;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.Application.Operations;
using WhiteBoard.Client.ViewModels;

namespace WhiteBoard.Client.Tests;

public sealed class DocumentPersistenceTests
{
    [Fact]
    public async Task Document_OpenCancel_DoesNotChangeDocumentState()
    {
        var viewModel = new DocumentViewModel(new TestFacade(), new TestStore(), new TestPicker());

        await viewModel.OpenCommand.ExecuteAsync(null);

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("未命名白板", viewModel.DisplayName);
        Assert.Equal("尚未打开文档。", viewModel.DocumentMessage);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Document_OpenSuccess_UpdatesPathAndEstablishesCheckpoint()
    {
        var facade = new TestFacade { ReplacementStamp = "opened-stamp" };
        var store = new TestStore { ReadResult = ApplicationResult<byte[]>.Success([4, 5]) };
        var picker = new TestPicker
        {
            OpenSelection = new FileSelection("C:\\boards\\sample.whiteboard", "sample.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.OpenCommand.ExecuteAsync(null);
        viewModel.ObserveContentMutation("opened-stamp");

        Assert.Equal("C:\\boards\\sample.whiteboard", viewModel.CurrentPath);
        Assert.Equal("sample.whiteboard", viewModel.DisplayName);
        Assert.Equal("已打开：sample.whiteboard", viewModel.DocumentMessage);
        Assert.Equal([4, 5], facade.LastReplacedPackage);
        Assert.False(viewModel.HasUnsavedChanges);
    }

    [Fact]
    public async Task Document_OpenInvalidPackage_PreservesExistingDocumentState()
    {
        var facade = new TestFacade();
        var store = new TestStore
        {
            ReadResult = ApplicationResult<byte[]>.Failure(ProductErrorCode.DocumentInvalid),
        };
        var picker = new TestPicker
        {
            OpenSelection = new FileSelection("C:\\boards\\broken.whiteboard", "broken.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.OpenCommand.ExecuteAsync(null);

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("未命名白板", viewModel.DisplayName);
        Assert.Equal("文档无效或已损坏，当前文档未改变。", viewModel.DocumentMessage);
        Assert.Null(facade.LastReplacedPackage);
    }

    [Fact]
    public async Task Document_SaveWithoutPath_UsesSnapshotAndUpdatesPathAfterConfirmedWrite()
    {
        var facade = new TestFacade
        {
            PackageSnapshotResult = ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([9, 8, 7], "saved-stamp")),
            ContentStampResult = ApplicationResult<string>.Success("saved-stamp"),
        };
        var store = new TestStore { WriteResult = ApplicationResult<bool>.Success(true) };
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\saved.whiteboard", "saved.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal("C:\\boards\\saved.whiteboard", viewModel.CurrentPath);
        Assert.Equal("saved.whiteboard", viewModel.DisplayName);
        Assert.Equal("已保存：saved.whiteboard", viewModel.DocumentMessage);
        Assert.Equal("未命名白板", picker.LastSuggestedFileName);
        Assert.Equal([9, 8, 7], store.LastWrittenPackage);
        Assert.False(viewModel.HasUnsavedChanges);
    }

    [Fact]
    public async Task Document_SaveFailure_DoesNotChangePath()
    {
        var facade = new TestFacade
        {
            PackageSnapshotResult = ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable),
        };
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\failed.whiteboard", "failed.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, new TestStore(), picker);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("白板运行时当前不可用。", viewModel.DocumentMessage);
    }

    [Fact]
    public async Task Document_SaveWithoutStampConfirmation_RemainsDirtyAfterSuccessfulWrite()
    {
        var facade = new TestFacade
        {
            PackageSnapshotResult = ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([6], "captured-stamp")),
            ContentStampResult = ApplicationResult<string>.Failure(ProductErrorCode.RuntimeUnavailable),
        };
        var store = new TestStore { WriteResult = ApplicationResult<bool>.Success(true) };
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\uncertain.whiteboard", "uncertain.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasUnsavedChanges);
        Assert.Equal("C:\\boards\\uncertain.whiteboard", viewModel.CurrentPath);
        Assert.Equal("文档已写入，但未能确认当前保存状态。", viewModel.DocumentMessage);
    }

    [Fact]
    public async Task Document_SaveDuringContentMutation_RemainsDirtyAndDoesNotAdoptOldCheckpoint()
    {
        var facade = new TestFacade
        {
            PackageSnapshotResult = ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([9], "captured-stamp")),
            ContentStamps = new Queue<string>(["baseline-stamp", "newer-stamp"]),
        };
        var store = new TestStore { WriteResult = ApplicationResult<bool>.Success(true) };
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\race.whiteboard", "race.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);
        await viewModel.EnsureInitialCheckpointAsync();
        store.OnWrite = () => viewModel.ObserveContentMutation("newer-stamp");

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasUnsavedChanges);
        Assert.Equal("C:\\boards\\race.whiteboard", viewModel.CurrentPath);
        Assert.Equal("文档已写入，但保存期间内容发生变化。", viewModel.DocumentMessage);
        Assert.Equal([9], store.LastWrittenPackage);
    }

    [Fact]
    public async Task Document_MutationReturningToCheckpoint_BecomesClean()
    {
        var facade = new TestFacade
        {
            ContentStampResult = ApplicationResult<string>.Success("baseline-stamp"),
        };
        var viewModel = new DocumentViewModel(facade, new TestStore(), new TestPicker());
        await viewModel.EnsureInitialCheckpointAsync();

        viewModel.ObserveContentMutation("changed-stamp");
        Assert.True(viewModel.HasUnsavedChanges);

        viewModel.ObserveContentMutation("baseline-stamp");
        Assert.False(viewModel.HasUnsavedChanges);
    }

    [Fact]
    public void Document_NewDocumentResetsPathAndCheckpoint()
    {
        var viewModel = new DocumentViewModel(new TestFacade(), new TestStore(), new TestPicker());

        viewModel.ResetForNewDocument("new-stamp");
        viewModel.ObserveContentMutation("new-stamp");

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("未命名白板", viewModel.DisplayName);
        Assert.Equal("已创建新文档。", viewModel.DocumentMessage);
        Assert.False(viewModel.HasUnsavedChanges);
    }

    [Fact]
    public async Task Document_SaveAndNewDocument_ShareCoordinatorWithoutLatePathWriteBack()
    {
        using var coordinator = new ProductOperationCoordinator();
        var facade = new TestFacade
        {
            PackageSnapshotResult = ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([7], "saved-stamp")),
            ContentStampResult = ApplicationResult<string>.Success("saved-stamp"),
        };
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource<ApplicationResult<bool>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestStore
        {
            WriteStarted = writeStarted,
            WriteCompletion = releaseWrite,
        };
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\queued.whiteboard", "queued.whiteboard"),
        };
        var home = new ClientHomeViewModel(facade, store, picker, coordinator);
        var document = Assert.IsType<DocumentViewModel>(home.Document);

        var save = document.SaveCommand.ExecuteAsync(null);
        await writeStarted.Task;

        var createNew = home.CreateNewDocumentCommand.ExecuteAsync(null);
        Assert.False(createNew.IsCompleted);
        Assert.Equal(0, facade.CreateNewDocumentCalls);

        releaseWrite.TrySetResult(ApplicationResult<bool>.Success(true));
        await Task.WhenAll(save, createNew);

        Assert.Equal(1, facade.CreateNewDocumentCalls);
        Assert.Null(document.CurrentPath);
        Assert.Equal("未命名白板", document.DisplayName);
        Assert.Equal("已创建新文档。", document.DocumentMessage);
        Assert.Equal(1, coordinator.CurrentGeneration);
    }

    [Fact]
    public async Task FileStore_WriteAndRead_RoundTripsAndCleansTemporaryFiles()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "roundtrip.whiteboard");
        var store = new FileWhiteboardDocumentStore();

        var write = await store.WriteAtomicAsync(path, new byte[] { 1, 2, 3 });
        var read = await store.ReadAsync(path);

        Assert.True(write.Succeeded);
        Assert.True(read.Succeeded);
        Assert.Equal([1, 2, 3], read.Value);
        Assert.Empty(Directory.GetFiles(directory.Path, ".*.tmp"));
    }

    [Fact]
    public async Task FileStore_ReadEmptyAndOversizedFile_ReturnsDocumentInvalid()
    {
        using var directory = new TemporaryDirectory();
        var emptyPath = Path.Combine(directory.Path, "empty.whiteboard");
        var oversizedPath = Path.Combine(directory.Path, "oversized.whiteboard");
        await File.WriteAllBytesAsync(emptyPath, []);
        await using (var stream = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write))
            stream.SetLength((long)ProductDocumentLimits.MaxPackageBytes + 1);

        var store = new FileWhiteboardDocumentStore();

        var empty = await store.ReadAsync(emptyPath);
        var oversized = await store.ReadAsync(oversizedPath);

        Assert.Equal(ProductErrorCode.DocumentInvalid, empty.ErrorCode);
        Assert.Equal(ProductErrorCode.DocumentInvalid, oversized.ErrorCode);
    }

    private sealed class TestFacade : IWhiteboardApplicationFacade
    {
        public ApplicationResult<DocumentPackageSnapshotDto> PackageSnapshotResult { get; set; } =
            ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto([1], "default-stamp"));

        public ApplicationResult<string> ContentStampResult { get; set; } =
            ApplicationResult<string>.Success("default-stamp");

        public Queue<string>? ContentStamps { get; set; }
        public string ReplacementStamp { get; set; } = "replacement-stamp";
        public int CreateNewDocumentCalls { get; private set; }
        public byte[]? LastReplacedPackage { get; private set; }

        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(PackageSnapshotResult);

        public Task<ApplicationResult<string>> CaptureContentStampAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ContentStamps is { Count: > 0 }
                ? ApplicationResult<string>.Success(ContentStamps.Dequeue())
                : ContentStampResult);

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default)
        {
            LastReplacedPackage = package.ToArray();
            return CompleteOperationAsync(true, ReplacementStamp);
        }

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
            CancellationToken cancellationToken = default)
        {
            CreateNewDocumentCalls++;
            return CompleteOperationAsync(true, "new-stamp");
        }

        public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "added-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
            string pageId,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false, "default-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "default-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "default-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> CommitStrokeAsync(
            ProductStrokeInputDto stroke,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "stroke-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> EraseAtAsync(
            float x,
            float y,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "erase-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> SetSelectionAsync(
            IReadOnlyList<string> objectIds,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(false, "selection-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> MoveSelectionAsync(
            float dx,
            float dy,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "move-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> ResizeSelectionAsync(
            IReadOnlyList<ProductObjectBoundsDto> bounds,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "resize-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> RotateSelectionAsync(
            float angleDegrees,
            float pivotX,
            float pivotY,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "rotate-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> DeleteSelectionAsync(
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "delete-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertImageAsync(
            ProductImageInputDto image,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "image-stamp");

        public Task<ApplicationResult<WorkspaceOperationResultDto>> InsertTextAsync(
            ProductTextInputDto text,
            CancellationToken cancellationToken = default) => CompleteOperationAsync(true, "text-stamp");

        private static Task<ApplicationResult<WorkspaceOperationResultDto>> CompleteOperationAsync(
            bool changed,
            string stamp) =>
            Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Success(
                new WorkspaceOperationResultDto(changed, CreateWorkspace(), stamp)));

        private static WorkspaceSnapshotDto CreateWorkspace() => new(
            1,
            new CanvasSizeDto(1920, 1080),
            [new WorkspacePageDto("page-1", "第一页", "white", 0, 0)],
            "page-1",
            0,
            new HistoryAvailabilityDto(false, false),
            new CanvasSnapshotDto("page-1", 0, new CanvasSizeDto(1920, 1080), "white", []));
    }

    private sealed class TestStore : IWhiteboardDocumentStore
    {
        public ApplicationResult<byte[]> ReadResult { get; set; } =
            ApplicationResult<byte[]>.Success([1]);

        public ApplicationResult<bool> WriteResult { get; set; } =
            ApplicationResult<bool>.Success(true);

        public Action? OnWrite { get; set; }
        public TaskCompletionSource? WriteStarted { get; set; }
        public TaskCompletionSource<ApplicationResult<bool>>? WriteCompletion { get; set; }
        public byte[]? LastWrittenPackage { get; private set; }

        public Task<ApplicationResult<byte[]>> ReadAsync(
            string path,
            CancellationToken cancellationToken = default) => Task.FromResult(ReadResult);

        public Task<ApplicationResult<bool>> WriteAtomicAsync(
            string path,
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default)
        {
            LastWrittenPackage = package.ToArray();
            OnWrite?.Invoke();
            WriteStarted?.TrySetResult();
            return WriteCompletion?.Task ?? Task.FromResult(WriteResult);
        }
    }

    private sealed class TestPicker : IWhiteboardFilePicker
    {
        public FileSelection? OpenSelection { get; set; }
        public FileSelection? SaveSelection { get; set; }
        public FileSelection? ImageSelection { get; set; }
        public string? LastSuggestedFileName { get; private set; }

        public Task<FileSelection?> PickOpenFileAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(OpenSelection);

        public Task<FileSelection?> PickSaveFileAsync(
            string? suggestedFileName,
            CancellationToken cancellationToken = default)
        {
            LastSuggestedFileName = suggestedFileName;
            return Task.FromResult(SaveSelection);
        }

        public Task<FileSelection?> PickImageFileAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(ImageSelection);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"stellardraw-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
