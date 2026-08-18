using System.IO;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.ViewModels;

namespace WhiteBoard.Client.Tests;

public sealed class DocumentPersistenceTests
{
    [Fact]
    public async Task Document_OpenCancel_DoesNotChangeDocumentState()
    {
        var facade = new TestFacade();
        var store = new TestStore();
        var picker = new TestPicker();
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.OpenCommand.ExecuteAsync(null);

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("未命名白板", viewModel.DisplayName);
        Assert.Equal("尚未打开文档。", viewModel.DocumentMessage);
        Assert.Empty(store.ReadPaths);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Document_OpenSuccess_UpdatesPathAndRaisesReplace()
    {
        var facade = new TestFacade();
        var store = new TestStore { ReadResult = ApplicationResult<byte[]>.Success([4, 5]) };
        var picker = new TestPicker
        {
            OpenSelection = new FileSelection("C:\\boards\\sample.whiteboard", "sample.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);
        var replaced = 0;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DocumentViewModel.CurrentPath))
                replaced++;
        };

        await viewModel.OpenCommand.ExecuteAsync(null);

        Assert.Equal("C:\\boards\\sample.whiteboard", viewModel.CurrentPath);
        Assert.Equal("sample.whiteboard", viewModel.DisplayName);
        Assert.Equal("已打开：sample.whiteboard", viewModel.DocumentMessage);
        Assert.Equal([4, 5], facade.LastReplacedPackage);
        Assert.Equal(1, replaced);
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
    public async Task Document_SaveWithoutPath_UsesSaveAsAndUpdatesPathAfterWrite()
    {
        var facade = new TestFacade
        {
            CaptureResult = ApplicationResult<byte[]>.Success([9, 8, 7]),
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
    }

    [Fact]
    public async Task Document_SaveFailure_DoesNotChangePath()
    {
        var facade = new TestFacade
        {
            CaptureResult = ApplicationResult<byte[]>.Failure(ProductErrorCode.RuntimeUnavailable),
        };
        var store = new TestStore();
        var picker = new TestPicker
        {
            SaveSelection = new FileSelection("C:\\boards\\failed.whiteboard", "failed.whiteboard"),
        };
        var viewModel = new DocumentViewModel(facade, store, picker);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Null(viewModel.CurrentPath);
        Assert.Equal("白板运行时当前不可用。", viewModel.DocumentMessage);
        Assert.Null(store.LastWrittenPackage);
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
        public ApplicationResult<byte[]> CaptureResult { get; set; } =
            ApplicationResult<byte[]>.Success([1]);

        public byte[]? LastReplacedPackage { get; private set; }

        public Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable));

        public Task<ApplicationResult<byte[]>> CapturePackageAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(CaptureResult);

        public Task<ApplicationResult<bool>> ReplacePackageAsync(
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default)
        {
            LastReplacedPackage = package.ToArray();
            return Task.FromResult(ApplicationResult<bool>.Success(true));
        }
    }

    private sealed class TestStore : IWhiteboardDocumentStore
    {
        public ApplicationResult<byte[]> ReadResult { get; set; } =
            ApplicationResult<byte[]>.Success([1]);

        public ApplicationResult<bool> WriteResult { get; set; } =
            ApplicationResult<bool>.Success(true);

        public List<string> ReadPaths { get; } = [];
        public byte[]? LastWrittenPackage { get; private set; }

        public Task<ApplicationResult<byte[]>> ReadAsync(
            string path,
            CancellationToken cancellationToken = default)
        {
            ReadPaths.Add(path);
            return Task.FromResult(ReadResult);
        }

        public Task<ApplicationResult<bool>> WriteAtomicAsync(
            string path,
            ReadOnlyMemory<byte> package,
            CancellationToken cancellationToken = default)
        {
            LastWrittenPackage = package.ToArray();
            return Task.FromResult(WriteResult);
        }
    }

    private sealed class TestPicker : IWhiteboardFilePicker
    {
        public FileSelection? OpenSelection { get; set; }
        public FileSelection? SaveSelection { get; set; }
        public string? LastSuggestedFileName { get; private set; }

        public Task<FileSelection?> PickOpenFileAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OpenSelection);

        public Task<FileSelection?> PickSaveFileAsync(
            string? suggestedFileName,
            CancellationToken cancellationToken = default)
        {
            LastSuggestedFileName = suggestedFileName;
            return Task.FromResult(SaveSelection);
        }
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
