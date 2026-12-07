using System.IO;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Application.Document;
using WhiteBoard.Client.Application.Input;
using WhiteBoard.Client.Controls;
using WhiteBoard.Client.LegacyAdapters;

namespace WhiteBoard.Client.Tests;

public sealed class ProductInkCommitTests
{
    [Fact]
    public async Task LegacyFacade_CommitStrokeReturnsAuthoritativeStrokeAndUndoRedoRestore()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var initialStamp = await facade.CaptureContentStampAsync();

        var committed = await facade.CommitStrokeAsync(CreateStroke());
        var undone = await facade.UndoAsync();
        var redone = await facade.RedoAsync();

        Assert.True(committed.Succeeded);
        var result = Assert.IsType<WorkspaceOperationResultDto>(committed.Value);
        Assert.True(result.ContentChanged);
        var stroke = Assert.IsType<CanvasStrokeDto>(
            Assert.Single(result.Workspace.CurrentCanvas.Objects));
        Assert.Equal(3, stroke.Points.Count);
        Assert.Equal(CanvasPenKind.Pen, stroke.Style.PenKind);
        Assert.Equal(3, stroke.Style.Thickness);
        Assert.Equal(0xFF000000u, stroke.Style.ColorArgb);
        Assert.True(result.Workspace.History.CanUndo);
        Assert.NotEqual(initialStamp.Value, result.ContentStamp);

        var undoneResult = Assert.IsType<WorkspaceOperationResultDto>(undone.Value);
        Assert.True(undoneResult.ContentChanged);
        Assert.Empty(undoneResult.Workspace.CurrentCanvas.Objects);
        Assert.True(undoneResult.Workspace.History.CanRedo);
        Assert.Equal(initialStamp.Value, undoneResult.ContentStamp);

        var redoneResult = Assert.IsType<WorkspaceOperationResultDto>(redone.Value);
        Assert.True(redoneResult.ContentChanged);
        Assert.IsType<CanvasStrokeDto>(Assert.Single(redoneResult.Workspace.CurrentCanvas.Objects));
        Assert.Equal(result.ContentStamp, redoneResult.ContentStamp);
    }

    [Fact]
    public async Task LegacyFacade_CommitStrokeRejectsInvalidPointSetsWithoutMutation()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var initialStamp = await facade.CaptureContentStampAsync();

        var invalidStrokes = new[]
        {
            new ProductStrokeInputDto([new ProductStrokePointDto(1, 1, 0.5f)]),
            new ProductStrokeInputDto(
            [
                new ProductStrokePointDto(float.NaN, 1, 0.5f),
                new ProductStrokePointDto(2, 2, 0.5f),
            ]),
            new ProductStrokeInputDto(
            [
                new ProductStrokePointDto(1, 1, 1.5f),
                new ProductStrokePointDto(2, 2, 0.5f),
            ]),
            new ProductStrokeInputDto(
                Enumerable
                    .Range(0, ProductDocumentLimits.MaxCanvasStrokePointCount + 1)
                    .Select(index => new ProductStrokePointDto(index, index, 0.5f))
                    .ToArray()),
        };

        foreach (var stroke in invalidStrokes)
        {
            var result = await facade.CommitStrokeAsync(stroke);
            Assert.False(result.Succeeded);
            Assert.Equal(ProductErrorCode.DocumentInvalid, result.ErrorCode);
            Assert.Null(result.Value);
        }

        var finalStamp = await facade.CaptureContentStampAsync();
        Assert.Equal(initialStamp.Value, finalStamp.Value);
    }

    [Fact]
    public async Task ClientHome_CommitInkStrokeAppliesAuthoritativeSnapshot()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();
        var initialRevision = viewModel.Revision;

        await viewModel.CommitInkStrokeAsync(
        [
            new ProductInkPoint(10, 10, 0.5f),
            new ProductInkPoint(40, 30, 0.7f),
            new ProductInkPoint(80, 60, 0.9f),
        ]);

        var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
        var stroke = Assert.IsType<CanvasStrokeDto>(Assert.Single(canvas.Objects));
        Assert.Equal(3, stroke.Points.Count);
        Assert.True(viewModel.Revision > initialRevision);
        Assert.True(viewModel.CanUndo);
        Assert.False(viewModel.CanRedo);
    }

    [Fact]
    public async Task LegacyFacade_EraseAtRemovesHitObjectAndUndoRestores()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var committed = await facade.CommitStrokeAsync(CreateStroke());
        var strokeStamp = Assert.IsType<WorkspaceOperationResultDto>(committed.Value).ContentStamp;

        var erased = await facade.EraseAtAsync(40, 30);
        var undone = await facade.UndoAsync();

        Assert.True(erased.Succeeded);
        var erasedResult = Assert.IsType<WorkspaceOperationResultDto>(erased.Value);
        Assert.True(erasedResult.ContentChanged);
        Assert.Empty(erasedResult.Workspace.CurrentCanvas.Objects);
        Assert.NotEqual(strokeStamp, erasedResult.ContentStamp);
        Assert.True(erasedResult.Workspace.History.CanUndo);

        var undoneResult = Assert.IsType<WorkspaceOperationResultDto>(undone.Value);
        Assert.True(undoneResult.ContentChanged);
        Assert.IsType<CanvasStrokeDto>(Assert.Single(undoneResult.Workspace.CurrentCanvas.Objects));
        Assert.Equal(strokeStamp, undoneResult.ContentStamp);
    }

    [Fact]
    public async Task LegacyFacade_EraseAtMissKeepsContentUnchanged()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var committed = await facade.CommitStrokeAsync(CreateStroke());
        var strokeStamp = Assert.IsType<WorkspaceOperationResultDto>(committed.Value).ContentStamp;

        var erased = await facade.EraseAtAsync(400, 300);

        Assert.True(erased.Succeeded);
        var result = Assert.IsType<WorkspaceOperationResultDto>(erased.Value);
        Assert.False(result.ContentChanged);
        Assert.IsType<CanvasStrokeDto>(Assert.Single(result.Workspace.CurrentCanvas.Objects));
        Assert.Equal(strokeStamp, result.ContentStamp);
    }

    [Fact]
    public async Task LegacyFacade_EraseAtRejectsNonFiniteCoordinatesWithoutMutation()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var committed = await facade.CommitStrokeAsync(CreateStroke());
        var strokeStamp = Assert.IsType<WorkspaceOperationResultDto>(committed.Value).ContentStamp;

        var invalidResults = new[]
        {
            await facade.EraseAtAsync(float.NaN, 0),
            await facade.EraseAtAsync(0, float.PositiveInfinity),
        };

        foreach (var invalid in invalidResults)
        {
            Assert.False(invalid.Succeeded);
            Assert.Equal(ProductErrorCode.DocumentInvalid, invalid.ErrorCode);
            Assert.Null(invalid.Value);
        }

        var finalStamp = await facade.CaptureContentStampAsync();
        Assert.Equal(strokeStamp, finalStamp.Value);
    }

    [Fact]
    public async Task ClientHome_EraseAtAppliesAuthoritativeSnapshot()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();

        await viewModel.CommitInkStrokeAsync(
        [
            new ProductInkPoint(10, 10, 0.5f),
            new ProductInkPoint(40, 30, 0.7f),
            new ProductInkPoint(80, 60, 0.9f),
        ]);
        var strokeRevision = viewModel.Revision;

        await viewModel.EraseAtAsync(40, 30);

        var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
        Assert.Empty(canvas.Objects);
        Assert.True(viewModel.Revision > strokeRevision);
        Assert.True(viewModel.CanUndo);
    }

    [Fact]
    public async Task LegacyFacade_DeleteSelectionRemovesSelectedObjectsAndUndoRestores()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var emptyDelete = await facade.DeleteSelectionAsync();
        var committed = await facade.CommitStrokeAsync(CreateStroke());
        var committedResult = Assert.IsType<WorkspaceOperationResultDto>(committed.Value);
        var strokeId = Assert.Single(committedResult.Workspace.CurrentCanvas.Objects).Id;
        var selected = await facade.SetSelectionAsync([strokeId]);

        var deleted = await facade.DeleteSelectionAsync();
        var undone = await facade.UndoAsync();

        Assert.True(emptyDelete.Succeeded);
        Assert.False(Assert.IsType<WorkspaceOperationResultDto>(emptyDelete.Value).ContentChanged);
        Assert.True(selected.Succeeded);
        Assert.Equal(
            strokeId,
            Assert.Single(Assert.IsType<WorkspaceOperationResultDto>(selected.Value)
                .Workspace.CurrentCanvas.SelectedObjectIds ?? []));

        var deletedResult = Assert.IsType<WorkspaceOperationResultDto>(deleted.Value);
        Assert.True(deletedResult.ContentChanged);
        Assert.Empty(deletedResult.Workspace.CurrentCanvas.Objects);
        Assert.Empty(deletedResult.Workspace.CurrentCanvas.SelectedObjectIds ?? []);
        Assert.NotEqual(committedResult.ContentStamp, deletedResult.ContentStamp);

        var undoneResult = Assert.IsType<WorkspaceOperationResultDto>(undone.Value);
        Assert.True(undoneResult.ContentChanged);
        Assert.IsType<CanvasStrokeDto>(Assert.Single(undoneResult.Workspace.CurrentCanvas.Objects));
        Assert.Equal(committedResult.ContentStamp, undoneResult.ContentStamp);
    }

    [Fact]
    public async Task LegacyFacade_CommitStrokeAppliesRequestedStyle()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var styled = new ProductStrokeInputDto(
            [new ProductStrokePointDto(10, 10, 0.5f), new ProductStrokePointDto(40, 30, 0.7f)],
            new ProductStrokeStyleDto(CanvasPenKind.Highlighter, 0xFFFF0000, 12));
        var invalidStyles = new[]
        {
            new ProductStrokeInputDto(
                [new ProductStrokePointDto(10, 10, 0.5f), new ProductStrokePointDto(40, 30, 0.7f)],
                new ProductStrokeStyleDto(CanvasPenKind.Eraser, 0xFF000000, 3)),
            new ProductStrokeInputDto(
                [new ProductStrokePointDto(10, 10, 0.5f), new ProductStrokePointDto(40, 30, 0.7f)],
                new ProductStrokeStyleDto(CanvasPenKind.Pen, 0xFF000000, float.NaN)),
            new ProductStrokeInputDto(
                [new ProductStrokePointDto(10, 10, 0.5f), new ProductStrokePointDto(40, 30, 0.7f)],
                new ProductStrokeStyleDto(
                    CanvasPenKind.Pen,
                    0xFF000000,
                    ProductDocumentLimits.MaxStrokeThickness + 1)),
        };

        foreach (var invalid in invalidStyles)
        {
            var rejected = await facade.CommitStrokeAsync(invalid);
            Assert.False(rejected.Succeeded);
            Assert.Equal(ProductErrorCode.DocumentInvalid, rejected.ErrorCode);
        }

        var committed = await facade.CommitStrokeAsync(styled);

        Assert.True(committed.Succeeded);
        var stroke = Assert.IsType<CanvasStrokeDto>(
            Assert.Single(Assert.IsType<WorkspaceOperationResultDto>(committed.Value)
                .Workspace.CurrentCanvas.Objects));
        Assert.Equal(CanvasPenKind.Highlighter, stroke.Style.PenKind);
        Assert.Equal(0xFFFF0000u, stroke.Style.ColorArgb);
        Assert.Equal(12, stroke.Style.Thickness);
    }

    [Fact]
    public async Task ClientHome_CommitInkStrokeUsesSelectedPenStyle()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();
        viewModel.SelectedPenKind = ProductPenKind.Marker;
        viewModel.SelectedPenColor = viewModel.PenColors[5];
        viewModel.StrokeThickness = 7;

        await viewModel.CommitInkStrokeAsync(
        [
            new ProductInkPoint(10, 10, 0.5f),
            new ProductInkPoint(40, 30, 0.7f),
        ]);

        var stroke = Assert.IsType<CanvasStrokeDto>(
            Assert.Single(Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas).Objects));
        Assert.Equal(CanvasPenKind.Marker, stroke.Style.PenKind);
        Assert.Equal(0xFF1E88E5u, stroke.Style.ColorArgb);
        Assert.Equal(7, stroke.Style.Thickness);
    }

    [Fact]
    public async Task ClientHome_DeleteSelectionCommandAppliesAuthoritativeSnapshot()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();
        await viewModel.CommitInkStrokeAsync(
        [
            new ProductInkPoint(10, 10, 0.5f),
            new ProductInkPoint(40, 30, 0.7f),
            new ProductInkPoint(80, 60, 0.9f),
        ]);
        var stroke = Assert.IsType<CanvasStrokeDto>(
            Assert.Single(Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas).Objects));
        await viewModel.SetSelectionAsync([stroke.Id]);
        var selectedRevision = viewModel.Revision;

        await viewModel.DeleteSelectionCommand.ExecuteAsync(null);

        Assert.Empty(Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas).Objects);
        Assert.True(viewModel.Revision > selectedRevision);
        Assert.True(viewModel.CanUndo);
    }

    [Fact]
    public void ProductCanvasPreview_ConvertsPointerToDocumentCoordinates()
    {
        var snapshot = new CanvasSnapshotDto(
            "page-1",
            1,
            new CanvasSizeDto(1000, 1000),
            "white",
            []);

        var centered = ProductCanvasPreview.TryConvertToDocumentPoint(
            new Size(480, 270), snapshot, new Point(240, 135), out var center);
        var topLeft = ProductCanvasPreview.TryConvertToDocumentPoint(
            new Size(480, 270), snapshot, new Point(105, 0), out var origin);
        var bottomRight = ProductCanvasPreview.TryConvertToDocumentPoint(
            new Size(480, 270), snapshot, new Point(375, 270), out var corner);
        var missing = ProductCanvasPreview.TryConvertToDocumentPoint(
            new Size(480, 270), null, new Point(10, 10), out _);

        Assert.True(centered);
        Assert.Equal(500, center.X, 3);
        Assert.Equal(500, center.Y, 3);
        Assert.True(topLeft);
        Assert.Equal(0, origin.X, 3);
        Assert.Equal(0, origin.Y, 3);
        Assert.True(bottomRight);
        Assert.Equal(1000, corner.X, 3);
        Assert.Equal(1000, corner.Y, 3);
        Assert.False(missing);
    }

    [Fact]
    public async Task LegacyFacade_InsertImageStoresAssetAndSelectsNewObject()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var png = CreatePngBytes(64, 48);

        var inserted = await facade.InsertImageAsync(new ProductImageInputDto(png, 960, 540));

        Assert.True(inserted.Succeeded);
        var result = Assert.IsType<WorkspaceOperationResultDto>(inserted.Value);
        Assert.True(result.ContentChanged);
        var canvas = result.Workspace.CurrentCanvas;
        var image = Assert.IsType<CanvasImageDto>(Assert.Single(canvas.Objects));
        Assert.False(image.DisplayBytes.IsEmpty);
        Assert.Equal(image.Id, Assert.Single(canvas.SelectedObjectIds ?? []));

        var bounds = image.Bounds;
        Assert.True(bounds.Width <= canvas.CanvasSize.Width * 0.8f + 0.01f);
        Assert.True(bounds.Height <= canvas.CanvasSize.Height * 0.8f + 0.01f);
        Assert.Equal(64f / 48f, bounds.Width / bounds.Height, 3);
        Assert.Equal((canvas.CanvasSize.Width - bounds.Width) / 2, bounds.X, 2);
        Assert.Equal((canvas.CanvasSize.Height - bounds.Height) / 2, bounds.Y, 2);
    }

    [Fact]
    public async Task LegacyFacade_InsertImageRejectsInvalidInputWithoutMutation()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var initialStamp = await facade.CaptureContentStampAsync();
        var png = CreatePngBytes(8, 6);

        var invalidInputs = new[]
        {
            new ProductImageInputDto([], 960, 540),
            new ProductImageInputDto([1, 2, 3, 4], 960, 540),
            new ProductImageInputDto(png, float.NaN, 540),
        };

        foreach (var input in invalidInputs)
        {
            var rejected = await facade.InsertImageAsync(input);
            Assert.False(rejected.Succeeded);
            Assert.Equal(ProductErrorCode.DocumentInvalid, rejected.ErrorCode);
            Assert.Null(rejected.Value);
        }

        var finalStamp = await facade.CaptureContentStampAsync();
        Assert.Equal(initialStamp.Value, finalStamp.Value);
    }

    [Fact]
    public async Task ClientHome_InsertImageCommandLoadsPickedFileAndAppliesSnapshot()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"stellardraw-test-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, CreatePngBytes(32, 24));
        try
        {
            await using var runtime = new LegacyBoardRuntime();
            IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
            var picker = new StubImagePicker(new FileSelection(path, Path.GetFileName(path)));
            var viewModel = new ClientHomeViewModel(facade, filePicker: picker);
            await viewModel.RefreshAsync();
            var initialRevision = viewModel.Revision;

            await viewModel.InsertImageCommand.ExecuteAsync(null);

            var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
            var image = Assert.IsType<CanvasImageDto>(Assert.Single(canvas.Objects));
            Assert.False(image.DisplayBytes.IsEmpty);
            Assert.Equal(image.Id, Assert.Single(canvas.SelectedObjectIds ?? []));
            Assert.True(viewModel.Revision > initialRevision);
            Assert.True(viewModel.CanUndo);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LegacyFacade_InsertTextStoresContentAndSelectsNewObject()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);

        var inserted = await facade.InsertTextAsync(new ProductTextInputDto("你好 StellarDraw", 960, 540));

        Assert.True(inserted.Succeeded);
        var result = Assert.IsType<WorkspaceOperationResultDto>(inserted.Value);
        Assert.True(result.ContentChanged);
        var canvas = result.Workspace.CurrentCanvas;
        var text = Assert.IsType<CanvasTextDto>(Assert.Single(canvas.Objects));
        Assert.Equal("你好 StellarDraw", text.Content);
        Assert.Equal("Microsoft YaHei", text.Style.FontFamily);
        Assert.Equal(24, text.Style.FontSize);
        Assert.Equal(0xFF000000u, text.Style.ColorArgb);
        Assert.Equal(text.Id, Assert.Single(canvas.SelectedObjectIds ?? []));
        Assert.True(text.Bounds.Width > 0 && text.Bounds.Height > 0);
        Assert.Equal(canvas.CanvasSize.Width / 2, text.Bounds.X + text.Bounds.Width / 2, 1);
        Assert.Equal(canvas.CanvasSize.Height / 2, text.Bounds.Y + text.Bounds.Height / 2, 1);
    }

    [Fact]
    public async Task LegacyFacade_InsertTextRejectsInvalidInputWithoutMutation()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var initialStamp = await facade.CaptureContentStampAsync();

        var invalidInputs = new[]
        {
            new ProductTextInputDto("", 960, 540),
            new ProductTextInputDto("   ", 960, 540),
            new ProductTextInputDto(
                new string('a', ProductDocumentLimits.MaxCanvasTextCharacters + 1),
                960,
                540),
            new ProductTextInputDto("内容", float.NaN, 540),
            new ProductTextInputDto(
                "内容",
                960,
                540,
                new ProductTextStyleDto("", 24, false, false, 0xFF000000)),
            new ProductTextInputDto(
                "内容",
                960,
                540,
                new ProductTextStyleDto("Arial", 0, false, false, 0xFF000000)),
            new ProductTextInputDto(
                "内容",
                960,
                540,
                new ProductTextStyleDto(
                    "Arial",
                    ProductDocumentLimits.MaxCanvasTextFontSize + 1,
                    false,
                    false,
                    0xFF000000)),
        };

        foreach (var input in invalidInputs)
        {
            var rejected = await facade.InsertTextAsync(input);
            Assert.False(rejected.Succeeded);
            Assert.Equal(ProductErrorCode.DocumentInvalid, rejected.ErrorCode);
            Assert.Null(rejected.Value);
        }

        var finalStamp = await facade.CaptureContentStampAsync();
        Assert.Equal(initialStamp.Value, finalStamp.Value);
    }

    [Fact]
    public async Task ClientHome_ConfirmTextInputInsertsAuthoritativeSnapshot()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();

        viewModel.OpenTextInputCommand.Execute(null);
        Assert.True(viewModel.IsTextInputOpen);
        viewModel.TextInputContent = "  会议记录  ";
        await viewModel.ConfirmTextInputCommand.ExecuteAsync(null);

        var canvas = Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas);
        var text = Assert.IsType<CanvasTextDto>(Assert.Single(canvas.Objects));
        Assert.Equal("会议记录", text.Content);
        Assert.Equal(text.Id, Assert.Single(canvas.SelectedObjectIds ?? []));
        Assert.False(viewModel.IsTextInputOpen);
        Assert.True(viewModel.CanUndo);
    }

    [Fact]
    public async Task ClientHome_ConfirmTextInputWithBlankContentKeepsOverlayOpen()
    {
        await using var runtime = new LegacyBoardRuntime();
        IWhiteboardApplicationFacade facade = new LegacyWhiteboardApplicationFacade(runtime);
        var viewModel = new ClientHomeViewModel(facade);
        await viewModel.RefreshAsync();

        viewModel.OpenTextInputCommand.Execute(null);
        viewModel.TextInputContent = "   ";
        await viewModel.ConfirmTextInputCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsTextInputOpen);
        Assert.Empty(Assert.IsType<CanvasSnapshotDto>(viewModel.CurrentCanvas).Objects);
    }

    private sealed class StubImagePicker(FileSelection? selection) : IWhiteboardFilePicker
    {
        public Task<FileSelection?> PickOpenFileAsync(
            CancellationToken cancellationToken = default) => Task.FromResult<FileSelection?>(null);

        public Task<FileSelection?> PickSaveFileAsync(
            string? suggestedFileName,
            CancellationToken cancellationToken = default) => Task.FromResult<FileSelection?>(null);

        public Task<FileSelection?> PickImageFileAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(selection);
    }

    private static byte[] CreatePngBytes(int width, int height)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (var row = 0; row < height; row++)
        {
            var rowStart = row * (stride + 1);
            raw[rowStart] = 0;
            for (var col = 0; col < width; col++)
            {
                var offset = rowStart + 1 + col * 4;
                raw[offset] = 0x30;
                raw[offset + 1] = 0x60;
                raw[offset + 2] = 0x90;
                raw[offset + 3] = 0xFF;
            }
        }

        using var stream = new MemoryStream();
        stream.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(stream, "IHDR"u8, header);
        WritePngChunk(stream, "IDAT"u8, CreateZlibStoredStream(raw));
        WritePngChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WritePngChunk(
        Stream stream,
        ReadOnlySpan<byte> type,
        ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        stream.Write(length);
        stream.Write(type);
        stream.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var value in type)
            crc = UpdatePngCrc(crc, value);
        foreach (var value in data)
            crc = UpdatePngCrc(crc, value);
        Span<byte> crcBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ~crc);
        stream.Write(crcBytes);
    }

    private static uint UpdatePngCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        return crc;
    }

    private static byte[] CreateZlibStoredStream(byte[] payload)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0x78);
        stream.WriteByte(0x01);
        stream.WriteByte(0x01);
        stream.WriteByte((byte)(payload.Length & 0xFF));
        stream.WriteByte((byte)((payload.Length >> 8) & 0xFF));
        stream.WriteByte((byte)(~payload.Length & 0xFF));
        stream.WriteByte((byte)((~payload.Length >> 8) & 0xFF));
        stream.Write(payload);
        var adler = ComputeAdler32(payload);
        stream.WriteByte((byte)(adler >> 24));
        stream.WriteByte((byte)(adler >> 16));
        stream.WriteByte((byte)(adler >> 8));
        stream.WriteByte((byte)adler);
        return stream.ToArray();
    }

    private static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        uint a = 1;
        uint b = 0;
        foreach (var value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    private static ProductStrokeInputDto CreateStroke() =>
        new(
        [
            new ProductStrokePointDto(10, 10, 0.5f),
            new ProductStrokePointDto(40, 30, 0.7f),
            new ProductStrokePointDto(80, 60, 0.9f),
        ]);
}
