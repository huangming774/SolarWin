namespace SolarWin.ViewModels;

/// <summary>
/// Pure presentation helpers for post feeds and detail views (no WinUI dependency; unit-tested in SolarWin.Tests).
/// </summary>
public static class PostPresentationRules
{
    public const int MaxFeedPreviewImages = 4;

    /// <summary>
    /// Format interaction counts compactly for post action buttons.
    /// </summary>
    public static string FormatCount(int count)
    {
        if (count <= 0)
        {
            return "0";
        }

        if (count >= 10_000)
        {
            return $"{count / 10_000.0:0.#}w";
        }

        if (count >= 1_000)
        {
            return $"{count / 1_000.0:0.#}k";
        }

        return count.ToString();
    }

    /// <summary>
    /// Normalize post body text: treat gateway whitespace-only fallbacks (e.g. " ") as empty.
    /// </summary>
    public static string NormalizeContent(string? content, string? description = null)
    {
        var raw = !string.IsNullOrWhiteSpace(content) ? content : description;
        return string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
    }

    /// <summary>
    /// Trim forwarded/quoted body text cleanly for feed cards.
    /// </summary>
    public static string TruncatePreview(string? text, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        return trimmed[..maxLength].TrimEnd() + "…";
    }

    /// <summary>
    /// Build up to <paramref name="maxVisible"/> preview tile descriptors for multi-image feed grids.
    /// </summary>
    public static IReadOnlyList<PostImageTileDescriptor> BuildPreviewTiles(
        IReadOnlyList<string> thumbnailUrls,
        IReadOnlyList<string> fullUrls,
        int maxVisible = MaxFeedPreviewImages)
    {
        if (thumbnailUrls is null || thumbnailUrls.Count == 0 || maxVisible <= 0)
        {
            return [];
        }

        var total = thumbnailUrls.Count;
        var count = Math.Min(total, maxVisible);
        var result = new List<PostImageTileDescriptor>(count);
        for (var i = 0; i < count; i++)
        {
            var thumb = thumbnailUrls[i];
            var full = i < fullUrls.Count && !string.IsNullOrWhiteSpace(fullUrls[i])
                ? fullUrls[i]
                : thumb;
            var overflow = i == count - 1 && total > maxVisible
                ? total - maxVisible
                : 0;
            result.Add(new PostImageTileDescriptor(i, total, thumb, full, overflow));
        }

        return result;
    }

    /// <summary>
    /// Determine whether timeline fallback to public/featured posts should run when the primary fetch is empty.
    /// Only applies to the default Timeline feed with no active search filter.
    /// </summary>
    public static bool ShouldFallbackToPublicWhenEmpty(int feedModeIndex, string? activeSearchQuery)
        => feedModeIndex == 0 && string.IsNullOrWhiteSpace(activeSearchQuery);
}

public readonly record struct PostImageTileDescriptor(
    int Index,
    int TotalCount,
    string ThumbnailUrl,
    string FullUrl,
    int OverflowCount)
{
    public bool HasOverflow => OverflowCount > 0;

    public string OverflowLabel => HasOverflow ? $"+{OverflowCount}" : string.Empty;
}
