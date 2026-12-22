namespace SolarWin.Helpers;

/// <summary>
/// Keyword list for chat popup alerts: parse the multi-line setting into a normalized list
/// and match it against a plain-text message body. No I/O, no UI types.
/// </summary>
public static class ChatNotificationKeywords
{
    public const int MaxKeywords = 50;
    public const int MaxKeywordLength = 64;

    /// <summary>
    /// One keyword per line: trim, drop blank lines, drop lines longer than
    /// <see cref="MaxKeywordLength"/> (never truncate — half a word would misfire),
    /// drop case-insensitive duplicates keeping the first, keep at most <see cref="MaxKeywords"/>.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in raw.Split('\n'))
        {
            var keyword = line.Trim();
            if (keyword.Length == 0 || keyword.Length > MaxKeywordLength)
            {
                continue;
            }

            if (!seen.Add(keyword))
            {
                continue;
            }

            result.Add(keyword);
            if (result.Count == MaxKeywords)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>First keyword contained in <paramref name="plainText"/> (case-insensitive), or null.</summary>
    public static string? Match(IReadOnlyList<string> keywords, string? plainText)
    {
        if (keywords.Count == 0 || string.IsNullOrWhiteSpace(plainText))
        {
            return null;
        }

        foreach (var keyword in keywords)
        {
            if (plainText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return keyword;
            }
        }

        return null;
    }
}
