namespace SolarWin.Helpers;

/// <summary>
/// One browsable image entry inside a multi-image lightbox gallery.
/// </summary>
public readonly record struct ImagePreviewGalleryItem(
    string SeedUrl,
    string FullUrl);

public static class ImagePreviewLayout
{
    public static (double Width, double Height) Fit(
        double imageWidth, double imageHeight, double availableWidth, double availableHeight)
    {
        availableWidth = Math.Max(1, availableWidth);
        availableHeight = Math.Max(1, availableHeight);
        if (imageWidth <= 0 || imageHeight <= 0)
        {
            imageWidth = 800;
            imageHeight = 600;
        }

        var scale = Math.Min(1, Math.Min(availableWidth / imageWidth, availableHeight / imageHeight));
        return (imageWidth * scale, imageHeight * scale);
    }

    public static double ZoomOffset(
        double offset, double pointer, double viewport, double content, double oldZoom, double newZoom)
    {
        // Centered content has a leading inset while it is smaller than the viewport.
        var oldInset = Math.Max(0, (viewport - content * oldZoom) / 2);
        var newInset = Math.Max(0, (viewport - content * newZoom) / 2);
        var target = (offset + pointer - oldInset) * (newZoom / oldZoom) + newInset - pointer;
        return Math.Clamp(target, 0, Math.Max(0, content * newZoom - viewport));
    }

    public static IReadOnlyList<ImagePreviewGalleryItem> BuildGalleryItems(
        IReadOnlyList<string>? seedUrls,
        IReadOnlyList<string>? fullUrls)
    {
        var seedCount = seedUrls?.Count ?? 0;
        var fullCount = fullUrls?.Count ?? 0;
        var total = Math.Max(seedCount, fullCount);
        if (total == 0)
        {
            return [];
        }

        var list = new List<ImagePreviewGalleryItem>(total);
        for (var i = 0; i < total; i++)
        {
            var seed = i < seedCount ? seedUrls![i] : null;
            var full = i < fullCount ? fullUrls![i] : null;
            var resolvedFull = !string.IsNullOrWhiteSpace(full) ? full!.Trim() : seed?.Trim();
            var resolvedSeed = !string.IsNullOrWhiteSpace(seed) ? seed!.Trim() : resolvedFull;
            if (string.IsNullOrWhiteSpace(resolvedFull) && string.IsNullOrWhiteSpace(resolvedSeed))
            {
                continue;
            }

            list.Add(new ImagePreviewGalleryItem(
                resolvedSeed ?? resolvedFull!,
                resolvedFull ?? resolvedSeed!));
        }

        return list;
    }

    public static int ClampIndex(int index, int count)
        => count <= 0 ? 0 : Math.Clamp(index, 0, count - 1);

    public static bool CanGoPrevious(int index, int count)
        => count > 1 && index > 0;

    public static bool CanGoNext(int index, int count)
        => count > 1 && index < count - 1;

    public static bool TryStepIndex(int currentIndex, int delta, int count, out int nextIndex)
    {
        if (count <= 1 || delta == 0)
        {
            nextIndex = ClampIndex(currentIndex, count);
            return false;
        }

        var clampedCurrent = ClampIndex(currentIndex, count);
        nextIndex = ClampIndex(clampedCurrent + delta, count);
        return nextIndex != clampedCurrent;
    }

    public static string FormatGalleryTitle(string? baseTitle, int index, int count)
    {
        var prefix = string.IsNullOrWhiteSpace(baseTitle) ? "图片预览" : baseTitle.Trim();
        if (count <= 1)
        {
            return prefix;
        }

        var clamped = ClampIndex(index, count);
        return $"{prefix} ({clamped + 1} / {count})";
    }
}
