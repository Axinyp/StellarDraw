using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Client.Controls;

namespace WhiteBoard.Client.Tests;

public sealed class ProductCanvasPreviewTests
{
    [Fact]
    public async Task ProductCanvasPreview_RendersValidProductObjectsOnSta()
    {
        await Sta.RunAsync(() =>
        {
            var preview = new ProductCanvasPreview
            {
                Snapshot = CreateSnapshot(
                    new CanvasShapeDto(
                        "shape",
                        1,
                        new CanvasBoundsDto(20, 20, 120, 80),
                        IdentityTransform,
                        CanvasShapeKind.Rectangle,
                        0xFF112233,
                        0xFF445566,
                        3,
                        true),
                    new CanvasTextDto(
                        "text",
                        2,
                        new CanvasBoundsDto(200, 100, 180, 40),
                        IdentityTransform,
                        "只读预览",
                        new CanvasTextStyleDto("Segoe UI", 18, false, false, 0xFF000000)))
            };

            Render(preview);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ProductCanvasPreview_InvalidPathAndImage_DegradeWithoutUiException()
    {
        await Sta.RunAsync(() =>
        {
            var preview = new ProductCanvasPreview
            {
                Snapshot = CreateSnapshot(
                    new CanvasPathDto(
                        "invalid-path",
                        1,
                        new CanvasBoundsDto(20, 20, 120, 80),
                        IdentityTransform,
                        "not a valid geometry",
                        0,
                        0xFF000000,
                        2,
                        false),
                    new CanvasImageDto(
                        "invalid-image",
                        2,
                        new CanvasBoundsDto(200, 100, 120, 80),
                        IdentityTransform,
                        new byte[] { 1, 2, 3 }),
                    new CanvasPlaceholderDto(
                        "placeholder",
                        3,
                        new CanvasBoundsDto(340, 160, 100, 60),
                        IdentityTransform,
                        CanvasPlaceholderKind.Unsupported))
            };

            Render(preview);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ProductCanvasPreview_InvalidTransform_IsSkippedSafely()
    {
        await Sta.RunAsync(() =>
        {
            var preview = new ProductCanvasPreview
            {
                Snapshot = CreateSnapshot(
                    new CanvasStrokeDto(
                        "invalid-transform",
                        1,
                        new CanvasBoundsDto(20, 20, 120, 80),
                        new CanvasTransformDto(float.NaN, 0, 0, 1, 0, 0),
                        [
                            new CanvasPointDto(20, 20),
                            new CanvasPointDto(80, 60),
                        ],
                        new CanvasStrokeStyleDto(
                            CanvasPenKind.Pen,
                            0xFF000000,
                            3,
                            false,
                            true)))
            };

            Render(preview);
            return Task.CompletedTask;
        });
    }

    private static CanvasSnapshotDto CreateSnapshot(params CanvasObjectDto[] objects) =>
        new(
            "page-1",
            1,
            new CanvasSizeDto(640, 360),
            "white",
            objects);

    private static void Render(ProductCanvasPreview preview)
    {
        var size = new Size(480, 270);
        preview.Measure(size);
        preview.Arrange(new Rect(new Point(), size));
        preview.UpdateLayout();

        var bitmap = new RenderTargetBitmap(
            480,
            270,
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(preview);
    }

    private static CanvasTransformDto IdentityTransform => new(1, 0, 0, 1, 0, 0);
}
