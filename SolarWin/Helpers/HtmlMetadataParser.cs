using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Text;

namespace SolarWin.Helpers;

/// <summary>
/// SIMD-accelerated, regex-free Open Graph / Twitter Card / HTML title metadata parser.
/// Slices the document to <c>&lt;/head&gt;</c> or <c>&lt;body</c> via <see cref="SearchValues{T}"/>,
/// steps across only <c>&lt;meta</c>, <c>&lt;title</c>, and HTML comments, and skips allocations
/// for irrelevant meta tags.
/// </summary>
internal static class HtmlMetadataParser
{
    internal readonly record struct ParsedHtmlMetadata(
        string? Title,
        string? Description,
        string? SiteName,
        string? ImageUrl);

    private static readonly SearchValues<string> HeadEndSearch =
        SearchValues.Create(["</head>", "<body"], StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> TagHintSearch =
        SearchValues.Create(["<meta", "<title", "<!--"], StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<char> TagCloseOrQuoteChars =
        SearchValues.Create(">\"'");

    private static readonly FrozenSet<string> InterestingMetaKeys = new[]
    {
        "og:title",
        "twitter:title",
        "og:description",
        "twitter:description",
        "description",
        "og:site_name",
        "og:image:secure_url",
        "og:image",
        "twitter:image",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> InterestingMetaKeyLookup =
        InterestingMetaKeys.GetAlternateLookup<ReadOnlySpan<char>>();

    internal static ParsedHtmlMetadata Parse(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return default;
        }

        var fullSpan = html.AsSpan();
        var headEnd = fullSpan.IndexOfAny(HeadEndSearch);
        var scanSpan = headEnd >= 0 ? fullSpan[..headEnd] : fullSpan;

        string? ogTitle = null;
        string? twitterTitle = null;
        string? htmlTitle = null;
        string? ogDescription = null;
        string? twitterDescription = null;
        string? metaDescription = null;
        string? ogSiteName = null;
        string? ogImageSecure = null;
        string? ogImage = null;
        string? twitterImage = null;

        var pos = 0;
        while (pos < scanSpan.Length)
        {
            var rel = scanSpan.Slice(pos).IndexOfAny(TagHintSearch);
            if (rel < 0)
            {
                break;
            }

            pos += rel;
            var remaining = scanSpan.Slice(pos);

            // Skip HTML comments so commented-out meta/title tags are ignored.
            if (remaining.StartsWith("<!--", StringComparison.Ordinal))
            {
                var endComment = remaining.Slice(4).IndexOf("-->", StringComparison.Ordinal);
                if (endComment < 0)
                {
                    break;
                }

                pos += 4 + endComment + 3;
                continue;
            }

            if (remaining.StartsWith("<meta", StringComparison.OrdinalIgnoreCase))
            {
                if (remaining.Length <= 5 || !char.IsWhiteSpace(remaining[5]))
                {
                    pos += 5;
                    continue;
                }

                var tagEnd = FindTagClose(remaining, 5);
                if (tagEnd < 0)
                {
                    break;
                }

                var attrSpan = remaining.Slice(5, tagEnd - 5);
                if (TryExtractMetaKeyValue(attrSpan, out var keySpan, out var valueSpan)
                    && InterestingMetaKeyLookup.Contains(keySpan))
                {
                    var cleaned = CleanText(valueSpan, 500);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        AssignMetaValue(
                            keySpan,
                            cleaned,
                            ref ogTitle,
                            ref twitterTitle,
                            ref ogDescription,
                            ref twitterDescription,
                            ref metaDescription,
                            ref ogSiteName,
                            ref ogImageSecure,
                            ref ogImage,
                            ref twitterImage);
                    }
                }

                pos += tagEnd + 1;
                continue;
            }

            if (remaining.StartsWith("<title", StringComparison.OrdinalIgnoreCase))
            {
                if (remaining.Length <= 6 || (remaining[6] != '>' && !char.IsWhiteSpace(remaining[6])))
                {
                    pos += 6;
                    continue;
                }

                var openEnd = FindTagClose(remaining, 6);
                if (openEnd < 0)
                {
                    break;
                }

                var afterOpen = remaining.Slice(openEnd + 1);
                var closeIdx = afterOpen.IndexOf("</title>", StringComparison.OrdinalIgnoreCase);
                if (closeIdx < 0)
                {
                    pos += openEnd + 1;
                    continue;
                }

                if (htmlTitle is null)
                {
                    var candidate = CleanText(afterOpen[..closeIdx], 160);
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        htmlTitle = candidate;
                    }
                }

                pos += openEnd + 1 + closeIdx + 8;
                continue;
            }

            pos++;
        }

        return new ParsedHtmlMetadata(
            Title: ogTitle ?? twitterTitle ?? htmlTitle,
            Description: ogDescription ?? twitterDescription ?? metaDescription,
            SiteName: ogSiteName,
            ImageUrl: ogImageSecure ?? ogImage ?? twitterImage);
    }

    internal static string CleanText(ReadOnlySpan<char> raw, int maxLength)
    {
        if (raw.IsEmpty)
        {
            return string.Empty;
        }

        string? allocated = null;
        var span = raw;

        if (span.Contains('<'))
        {
            allocated = StripTags(span);
            span = allocated.AsSpan();
        }

        if (span.Contains('&'))
        {
            allocated = WebUtility.HtmlDecode(allocated ?? span.ToString());
            span = allocated.AsSpan();
        }

        return CollapseWhitespaceAndTruncate(span, maxLength);
    }

    private static int FindTagClose(ReadOnlySpan<char> span, int startIndex)
    {
        var pos = startIndex;
        while (pos < span.Length)
        {
            var step = span.Slice(pos).IndexOfAny(TagCloseOrQuoteChars);
            if (step < 0)
            {
                return -1;
            }

            pos += step;
            var ch = span[pos];
            if (ch == '>')
            {
                return pos;
            }

            var closeQuote = span.Slice(pos + 1).IndexOf(ch);
            if (closeQuote < 0)
            {
                // Unterminated quote inside malformed tag: fall back to next '>'.
                var fallback = span.Slice(pos + 1).IndexOf('>');
                return fallback < 0 ? -1 : pos + 1 + fallback;
            }

            pos += 1 + closeQuote + 1;
        }

        return -1;
    }

    private static bool TryExtractMetaKeyValue(
        ReadOnlySpan<char> attrs,
        out ReadOnlySpan<char> key,
        out ReadOnlySpan<char> value)
    {
        key = default;
        value = default;

        var i = 0;
        var length = attrs.Length;
        while (i < length)
        {
            while (i < length && (char.IsWhiteSpace(attrs[i]) || attrs[i] == '/'))
            {
                i++;
            }

            if (i >= length)
            {
                break;
            }

            var nameStart = i;
            while (i < length && IsAttrNameChar(attrs[i]))
            {
                i++;
            }

            if (i == nameStart)
            {
                i++;
                continue;
            }

            var nameSpan = attrs.Slice(nameStart, i - nameStart);

            while (i < length && char.IsWhiteSpace(attrs[i]))
            {
                i++;
            }

            if (i >= length || attrs[i] != '=')
            {
                continue;
            }

            i++; // consume '='
            while (i < length && char.IsWhiteSpace(attrs[i]))
            {
                i++;
            }

            if (i >= length)
            {
                break;
            }

            ReadOnlySpan<char> valSpan;
            var q = attrs[i];
            if (q is '"' or '\'')
            {
                var valStart = i + 1;
                var close = attrs.Slice(valStart).IndexOf(q);
                if (close < 0)
                {
                    valSpan = attrs.Slice(valStart);
                    i = length;
                }
                else
                {
                    valSpan = attrs.Slice(valStart, close);
                    i = valStart + close + 1;
                }
            }
            else
            {
                var valStart = i;
                while (i < length && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '>')
                {
                    i++;
                }

                valSpan = attrs.Slice(valStart, i - valStart);
            }

            if (nameSpan.Equals("property", StringComparison.OrdinalIgnoreCase)
                || nameSpan.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                key = valSpan.Trim();
            }
            else if (nameSpan.Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                value = valSpan;
            }
        }

        return !key.IsEmpty && !value.IsWhiteSpace();
    }

    private static void AssignMetaValue(
        ReadOnlySpan<char> key,
        string value,
        ref string? ogTitle,
        ref string? twitterTitle,
        ref string? ogDescription,
        ref string? twitterDescription,
        ref string? metaDescription,
        ref string? ogSiteName,
        ref string? ogImageSecure,
        ref string? ogImage,
        ref string? twitterImage)
    {
        if (key.Equals("og:title", StringComparison.OrdinalIgnoreCase)) ogTitle ??= value;
        else if (key.Equals("twitter:title", StringComparison.OrdinalIgnoreCase)) twitterTitle ??= value;
        else if (key.Equals("og:description", StringComparison.OrdinalIgnoreCase)) ogDescription ??= value;
        else if (key.Equals("twitter:description", StringComparison.OrdinalIgnoreCase)) twitterDescription ??= value;
        else if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) metaDescription ??= value;
        else if (key.Equals("og:site_name", StringComparison.OrdinalIgnoreCase)) ogSiteName ??= value;
        else if (key.Equals("og:image:secure_url", StringComparison.OrdinalIgnoreCase)) ogImageSecure ??= value;
        else if (key.Equals("og:image", StringComparison.OrdinalIgnoreCase)) ogImage ??= value;
        else if (key.Equals("twitter:image", StringComparison.OrdinalIgnoreCase)) twitterImage ??= value;
    }

    private static bool IsAttrNameChar(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' or ':';

    private static string StripTags(ReadOnlySpan<char> span)
    {
        var sb = new StringBuilder(span.Length);
        var pos = 0;
        while (pos < span.Length)
        {
            var lt = span.Slice(pos).IndexOf('<');
            if (lt < 0)
            {
                sb.Append(span.Slice(pos));
                break;
            }

            if (lt > 0)
            {
                sb.Append(span.Slice(pos, lt));
            }

            var gt = span.Slice(pos + lt + 1).IndexOf('>');
            if (gt < 0)
            {
                sb.Append(span.Slice(pos + lt));
                break;
            }

            sb.Append(' ');
            pos += lt + 1 + gt + 1;
        }

        return sb.ToString();
    }

    private static string CollapseWhitespaceAndTruncate(ReadOnlySpan<char> span, int maxLength)
    {
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        var trimmed = span.Trim();
        if (trimmed.IsEmpty)
        {
            return string.Empty;
        }

        Span<char> stackBuf = maxLength <= 512 ? stackalloc char[maxLength + 1] : default;
        var heapBuf = maxLength > 512 ? new char[maxLength + 1] : null;
        var dest = heapBuf is not null ? heapBuf.AsSpan() : stackBuf;

        var written = 0;
        var inWhitespace = false;
        var truncated = false;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inWhitespace && written > 0)
                {
                    if (written >= maxLength)
                    {
                        truncated = true;
                        break;
                    }

                    dest[written++] = ' ';
                    inWhitespace = true;
                }

                continue;
            }

            inWhitespace = false;
            if (written >= maxLength)
            {
                truncated = true;
                break;
            }

            dest[written++] = c;
        }

        while (written > 0 && dest[written - 1] == ' ')
        {
            written--;
        }

        if (truncated)
        {
            dest[written++] = '…';
        }

        return new string(dest[..written]);
    }
}
