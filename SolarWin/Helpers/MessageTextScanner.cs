using System.Buffers;
using System.Text.RegularExpressions;

namespace SolarWin.Helpers;

/// <summary>
/// SIMD-prefiltered, source-generated message text scanner for chat bubbles.
/// Uses .NET vectorized <see cref="SearchValues{T}"/> and <see cref="ReadOnlySpan{T}"/>
/// fast-rejection so the vast majority of messages without URLs, fenced code blocks,
/// or sticker placeholders never invoke the regex engine or allocate match objects.
/// </summary>
internal static partial class MessageTextScanner
{
    private const string FenceToken = "```";

    private static readonly SearchValues<string> WebUrlSchemeSearch =
        SearchValues.Create(["http://", "https://"], StringComparison.OrdinalIgnoreCase);

    internal readonly record struct TextRange(int Start, int Length);

    internal readonly record struct FencedCodeMatch(int Index, int Length, string Language, string Code);

    internal static string NormalizeStickerIdentifier(string? placeholder)
    {
        if (string.IsNullOrWhiteSpace(placeholder))
        {
            return string.Empty;
        }

        var span = placeholder.AsSpan().Trim();
        if (span.Length > 2 && span[0] == ':' && span[^1] == ':')
        {
            span = span[1..^1].Trim();
        }

        return span.IsEmpty ? string.Empty : span.ToString();
    }

    internal static List<string> ExtractStickerPlaceholders(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return [];
        }

        var span = content.AsSpan();
        // :prefix+slug: requires at least two colons and a '+' separator.
        if (span.Length < 5 || !span.Contains('+'))
        {
            return [];
        }

        var firstColon = span.IndexOf(':');
        if (firstColon < 0 || span.Slice(firstColon + 1).IndexOf(':') < 0)
        {
            return [];
        }

        var codeRanges = FindCodeRanges(span);
        List<string>? list = null;
        foreach (var match in StickerPlaceholderRegex().EnumerateMatches(span))
        {
            if (IsInsideRanges(match.Index, codeRanges))
            {
                continue;
            }

            var candidate = span.Slice(match.Index, match.Length);
            if (list is null)
            {
                list = [candidate.ToString()];
                continue;
            }

            var duplicate = false;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].AsSpan().Equals(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                list.Add(candidate.ToString());
            }
        }

        return list ?? [];
    }

    internal static string StripStickerPlaceholders(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return content;
        }

        var span = content.AsSpan();
        if (span.Length < 5 || !span.Contains('+') || !span.Contains(':'))
        {
            return content;
        }

        var codeRanges = FindCodeRanges(span);
        if (codeRanges is null)
        {
            return StickerPlaceholderRegex().Replace(content, string.Empty);
        }

        return StickerPlaceholderRegex().Replace(
            content,
            match => IsInsideRanges(match.Index, codeRanges) ? match.Value : string.Empty);
    }

    internal static bool MayContainWebUrl(ReadOnlySpan<char> span)
        => !span.IsEmpty && span.ContainsAny(WebUrlSchemeSearch);

    internal static string? ExtractFirstWebUrl(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var span = content.AsSpan();
        if (!span.ContainsAny(WebUrlSchemeSearch))
        {
            return null;
        }

        var codeRanges = FindFencedCodeRanges(span);
        foreach (var match in WebUrlRegex().EnumerateMatches(span))
        {
            if (IsInsideRanges(match.Index, codeRanges))
            {
                continue;
            }

            var candidate = span.Slice(match.Index, match.Length).TrimEnd(".,!?;:)]}");
            if (candidate.IsEmpty)
            {
                continue;
            }

            if (Uri.TryCreate(candidate.ToString(), UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https")
            {
                return uri.AbsoluteUri;
            }
        }

        return null;
    }

    internal static List<FencedCodeMatch> FindFencedCodeBlocks(string content, int maxBlocks)
    {
        if (string.IsNullOrEmpty(content)
            || maxBlocks <= 0
            || !content.AsSpan().Contains(FenceToken, StringComparison.Ordinal))
        {
            return [];
        }

        var matches = new List<FencedCodeMatch>();
        foreach (Match match in FencedCodeRegex().Matches(content))
        {
            var language = match.Groups["language"].Value.Trim();
            var code = match.Groups["code"].Value.TrimEnd('\r', '\n');
            matches.Add(new FencedCodeMatch(match.Index, match.Length, language, code));
            if (matches.Count >= maxBlocks)
            {
                break;
            }
        }

        return matches;
    }

    private static List<TextRange>? FindCodeRanges(ReadOnlySpan<char> span)
    {
        if (!span.Contains('`'))
        {
            return null;
        }

        var ranges = FindFencedCodeRanges(span);
        var fencedCount = ranges?.Count ?? 0;
        var fencedIdx = 0;
        var i = 0;
        while (i < span.Length)
        {
            while (fencedIdx < fencedCount)
            {
                var fenced = ranges![fencedIdx];
                if (i < fenced.Start)
                {
                    break;
                }

                if (i < fenced.Start + fenced.Length)
                {
                    i = fenced.Start + fenced.Length;
                }

                fencedIdx++;
            }

            if (i >= span.Length)
            {
                break;
            }

            var searchLimit = fencedIdx < fencedCount
                ? Math.Min(span.Length, ranges![fencedIdx].Start)
                : span.Length;
            var nextBacktick = span.Slice(i, searchLimit - i).IndexOf('`');
            if (nextBacktick < 0)
            {
                i = searchLimit;
                continue;
            }

            i += nextBacktick;

            // Skip runs of 3+ backticks not closed as a fenced block.
            if (i + 2 < searchLimit && span[i + 1] == '`' && span[i + 2] == '`')
            {
                while (i < searchLimit && span[i] == '`')
                {
                    i++;
                }

                continue;
            }

            var tail = span.Slice(i + 1, searchLimit - (i + 1));
            var stop = tail.IndexOfAny('`', '\r', '\n');
            if (stop >= 0 && tail[stop] == '`')
            {
                var close = i + 1 + stop;
                ranges ??= [];
                ranges.Add(new TextRange(i, close - i + 1));
                i = close + 1;
            }
            else if (stop >= 0)
            {
                // Hit \r or \n with no closing backtick on this line.
                i = i + 1 + stop + 1;
            }
            else
            {
                // No more backticks or line breaks before searchLimit.
                i = searchLimit;
            }
        }

        if (ranges is { Count: > 1 } && ranges.Count > fencedCount && fencedCount > 0)
        {
            ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }

        return ranges;
    }

    private static List<TextRange>? FindFencedCodeRanges(ReadOnlySpan<char> span)
    {
        if (!span.Contains(FenceToken, StringComparison.Ordinal))
        {
            return null;
        }

        List<TextRange>? ranges = null;
        foreach (var match in FencedCodeRegex().EnumerateMatches(span))
        {
            ranges ??= [];
            ranges.Add(new TextRange(match.Index, match.Length));
        }

        return ranges;
    }

    private static bool IsInsideRanges(int index, List<TextRange>? ranges)
    {
        if (ranges is null || ranges.Count == 0)
        {
            return false;
        }

        if (ranges.Count <= 4)
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                var range = ranges[i];
                if (index >= range.Start && index < range.Start + range.Length)
                {
                    return true;
                }
            }

            return false;
        }

        var lo = 0;
        var hi = ranges.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var range = ranges[mid];
            if (index < range.Start)
            {
                hi = mid - 1;
            }
            else if (index >= range.Start + range.Length)
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@":([A-Za-z0-9_.-]+\+[A-Za-z0-9_.-]+):", RegexOptions.CultureInvariant)]
    private static partial Regex StickerPlaceholderRegex();

    [GeneratedRegex(@"```(?<language>[^`\r\n]*)\r?\n(?<code>[\s\S]*?)```", RegexOptions.CultureInvariant)]
    private static partial Regex FencedCodeRegex();

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebUrlRegex();
}
