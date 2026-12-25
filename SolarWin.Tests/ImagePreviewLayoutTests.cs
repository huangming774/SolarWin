using SolarWin.Helpers;

namespace SolarWin.Tests;

public class ImagePreviewLayoutTests
{
    [Theory]
    [InlineData(2400, 1200, 1000, 600, 1000, 500)]
    [InlineData(1200, 2400, 1000, 600, 300, 600)]
    [InlineData(100, 80, 1000, 600, 100, 80)]
    [InlineData(2400, 1200, 320, 240, 320, 160)]
    [InlineData(0, 0, 400, 400, 400, 300)]
    [InlineData(800, 600, 0, 0, 1, 0.75)]
    public void FitPreservesAspectRatioAndStaysWithinViewport(
        double width, double height, double availableWidth, double availableHeight,
        double expectedWidth, double expectedHeight)
    {
        var size = ImagePreviewLayout.Fit(width, height, availableWidth, availableHeight);

        Assert.Equal(expectedWidth, size.Width, 6);
        Assert.Equal(expectedHeight, size.Height, 6);
    }

    [Theory]
    [InlineData(0, 200, 400, 400, 1, 2, 200)]
    [InlineData(0, 200, 400, 400, 0.5, 2, 200)]
    [InlineData(0, 150, 400, 400, 0.5, 2, 50)]
    [InlineData(100, 100, 400, 800, 1, 2, 300)]
    [InlineData(200, 200, 400, 400, 2, 0.5, 0)]
    [InlineData(0, 0, 400, 400, 0.5, 2, 0)]
    [InlineData(0, 400, 400, 400, 0.5, 2, 400)]
    public void ZoomKeepsPointerAnchoredAndClampsToScrollableBounds(
        double offset, double pointer, double viewport, double content,
        double oldZoom, double newZoom, double expected)
    {
        Assert.Equal(expected, ImagePreviewLayout.ZoomOffset(
            offset, pointer, viewport, content, oldZoom, newZoom), 6);
    }

    [Fact]
    public void BuildGalleryItemsPairsSeedsAndFullResUrlsIncludingOverflowBeyondFour()
    {
        var thumbs = new[] { "t1", "t2", "t3", "t4", "t5", "t6" };
        var fulls = new[] { "f1", "f2", "f3", "f4", "f5" };

        var gallery = ImagePreviewLayout.BuildGalleryItems(thumbs, fulls);

        Assert.Equal(6, gallery.Count);
        Assert.Equal(new ImagePreviewGalleryItem("t1", "f1"), gallery[0]);
        Assert.Equal(new ImagePreviewGalleryItem("t5", "f5"), gallery[4]);
        // Falls back to seed when full-res slot is missing
        Assert.Equal(new ImagePreviewGalleryItem("t6", "t6"), gallery[5]);
    }

    [Fact]
    public void TryStepIndexAndCanNavigateRespectGalleryBounds()
    {
        Assert.False(ImagePreviewLayout.CanGoPrevious(0, 3));
        Assert.True(ImagePreviewLayout.CanGoNext(0, 3));
        Assert.False(ImagePreviewLayout.TryStepIndex(0, -1, 3, out var stayedStart));
        Assert.Equal(0, stayedStart);

        Assert.True(ImagePreviewLayout.TryStepIndex(0, 1, 3, out var second));
        Assert.Equal(1, second);
        Assert.True(ImagePreviewLayout.CanGoPrevious(second, 3));
        Assert.True(ImagePreviewLayout.CanGoNext(second, 3));

        Assert.True(ImagePreviewLayout.TryStepIndex(second, 1, 3, out var last));
        Assert.Equal(2, last);
        Assert.True(ImagePreviewLayout.CanGoPrevious(last, 3));
        Assert.False(ImagePreviewLayout.CanGoNext(last, 3));
        Assert.False(ImagePreviewLayout.TryStepIndex(last, 1, 3, out var stayedEnd));
        Assert.Equal(2, stayedEnd);
    }

    [Fact]
    public void FormatGalleryTitleIncludesOneBasedPositionForMultiImagePosts()
    {
        Assert.Equal("图片预览", ImagePreviewLayout.FormatGalleryTitle("图片预览", 0, 1));
        Assert.Equal("图片预览 (2 / 5)", ImagePreviewLayout.FormatGalleryTitle("图片预览", 1, 5));
    }
}
