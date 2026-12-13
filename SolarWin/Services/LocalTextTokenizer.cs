using System.Buffers;
using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace SolarWin.Services;

/// <summary>
/// Dependency-free local tokenizer accelerated by .NET SIMD <see cref="SearchValues{T}"/>
/// and zero-allocation <see cref="ReadOnlySpan{T}"/> scanning.
/// English words are normalized directly on the stack; Chinese runs are split around both
/// multi-char and single-char stopwords via single-pass vectorized scans, and long runs
/// emit deterministic two-character shingles.
/// </summary>
public sealed partial class LocalTextTokenizer : ITextTokenizer
{
    private static readonly SearchValues<string> UrlHintSearch =
        SearchValues.Create(["http://", "https://", "www."], StringComparison.OrdinalIgnoreCase);

    private readonly FrozenSet<string> _stopwords;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _stopwordsLookup;
    private readonly FrozenDictionary<char, string[]> _multiCharByFirstChar;
    private readonly SearchValues<string>? _multiCharCjkStopwordSearch;
    private readonly SearchValues<char>? _singleCharCjkStopwordSearch;

    public LocalTextTokenizer()
        : this(LoadDefaultStopwords())
    {
    }

    internal LocalTextTokenizer(IEnumerable<string> stopwords)
    {
        _stopwords = stopwords
            .Select(static x => x.Trim())
            .Where(static x => x.Length > 0 && !x.StartsWith('#'))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _stopwordsLookup = _stopwords.GetAlternateLookup<ReadOnlySpan<char>>();

        var multiCharCjk = new List<string>();
        var singleCharCjk = new List<char>();

        foreach (var stopword in _stopwords)
        {
            if (stopword.Length == 0 || !ContainsAnyCjk(stopword))
            {
                continue;
            }

            if (stopword.Length == 1)
            {
                singleCharCjk.Add(stopword[0]);
            }
            else
            {
                multiCharCjk.Add(stopword);
            }
        }

        multiCharCjk.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        _multiCharCjkStopwordSearch = multiCharCjk.Count > 0
            ? SearchValues.Create(multiCharCjk.ToArray(), StringComparison.Ordinal)
            : null;
        _multiCharByFirstChar = multiCharCjk
            .GroupBy(static s => s[0])
            .ToFrozenDictionary(
                static g => g.Key,
                static g => g.OrderByDescending(static s => s.Length).ThenBy(static s => s, StringComparer.Ordinal).ToArray());
        _singleCharCjkStopwordSearch = singleCharCjk.Count > 0
            ? SearchValues.Create(singleCharCjk.ToArray())
            : null;
    }

    public IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var tokens = new List<string>(8);
        TokenizeTo(text, span => tokens.Add(span.ToString()));
        return tokens;
    }

    public void TokenizeTo(string text, TokenSpanVisitor onToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var cleaned = text;
        if (cleaned.AsSpan().ContainsAny(UrlHintSearch))
        {
            cleaned = UrlRegex().Replace(cleaned, " ");
        }

        if (cleaned.Contains('@', StringComparison.Ordinal))
        {
            cleaned = EmailRegex().Replace(cleaned, " ");
        }

        Span<char> lowerStack = stackalloc char[128];
        var cleanedSpan = cleaned.AsSpan();
        foreach (var match in TokenRegex().EnumerateMatches(cleanedSpan))
        {
            var span = cleanedSpan.Slice(match.Index, match.Length).Trim();
            if (span.Length == 0) continue;

            var first = span[0];
            if (char.IsNumber(first)) continue;

            if (first is >= '\u3400' and <= '\u9fff')
            {
                TokenizeChineseRun(span, onToken);
                continue;
            }

            if (span.Length < 2) continue;

            if (span.Length <= lowerStack.Length)
            {
                var written = span.ToLowerInvariant(lowerStack);
                if (written > 0)
                {
                    var lower = lowerStack[..written];
                    if (!_stopwordsLookup.Contains(lower))
                    {
                        onToken(lower);
                    }

                    continue;
                }
            }

            var token = span.ToString().ToLowerInvariant();
            if (!_stopwords.Contains(token))
            {
                onToken(token.AsSpan());
            }
        }
    }

    private void TokenizeChineseRun(ReadOnlySpan<char> run, TokenSpanVisitor onToken)
    {
        // Fast path: SIMD check proves no CJK stopwords exist in this run at all.
        var hasMulti = _multiCharCjkStopwordSearch is not null
            && run.ContainsAny(_multiCharCjkStopwordSearch);
        var hasSingle = _singleCharCjkStopwordSearch is not null
            && run.ContainsAny(_singleCharCjkStopwordSearch);

        if (!hasMulti && !hasSingle)
        {
            EmitChinesePart(run, onToken);
            return;
        }

        if (!hasMulti)
        {
            SplitSingleCharStopwords(run, _singleCharCjkStopwordSearch!, onToken);
            return;
        }

        // Single-pass SIMD multi-pattern scan eliminates O(stopwords * parts) nested splits
        // and all intermediate string/List allocations.
        var remaining = run;
        while (!remaining.IsEmpty)
        {
            var idx = remaining.IndexOfAny(_multiCharCjkStopwordSearch!);
            if (idx < 0)
            {
                EmitChineseSegment(remaining, hasSingle, onToken);
                break;
            }

            if (idx > 0)
            {
                EmitChineseSegment(remaining[..idx], hasSingle, onToken);
            }

            var matchLen = MatchMultiCharStopwordLength(remaining[idx..]);
            remaining = remaining[(idx + matchLen)..];
        }
    }

    private void EmitChineseSegment(
        ReadOnlySpan<char> segment,
        bool hasSingle,
        TokenSpanVisitor onToken)
    {
        if (hasSingle
            && _singleCharCjkStopwordSearch is not null
            && segment.ContainsAny(_singleCharCjkStopwordSearch))
        {
            SplitSingleCharStopwords(segment, _singleCharCjkStopwordSearch, onToken);
            return;
        }

        EmitChinesePart(segment, onToken);
    }

    private int MatchMultiCharStopwordLength(ReadOnlySpan<char> candidate)
    {
        if (!candidate.IsEmpty && _multiCharByFirstChar.TryGetValue(candidate[0], out var bucket))
        {
            for (var i = 0; i < bucket.Length; i++)
            {
                var sw = bucket[i];
                if (candidate.StartsWith(sw.AsSpan(), StringComparison.Ordinal))
                {
                    return sw.Length;
                }
            }
        }

        return 1;
    }

    private static void SplitSingleCharStopwords(
        ReadOnlySpan<char> part,
        SearchValues<char> stopChars,
        TokenSpanVisitor onToken)
    {
        var remaining = part;
        while (!remaining.IsEmpty)
        {
            var idx = remaining.IndexOfAny(stopChars);
            if (idx < 0)
            {
                EmitChinesePart(remaining, onToken);
                break;
            }

            if (idx > 0)
            {
                EmitChinesePart(remaining[..idx], onToken);
            }

            remaining = remaining[(idx + 1)..];
        }
    }

    private static void EmitChinesePart(ReadOnlySpan<char> part, TokenSpanVisitor onToken)
    {
        if (part.Length is >= 2 and <= 6)
        {
            onToken(part);
        }
        else if (part.Length > 6)
        {
            for (var i = 0; i < part.Length - 1; i += 2)
            {
                onToken(part.Slice(i, Math.Min(2, part.Length - i)));
            }
        }
    }

    private static IEnumerable<string> LoadDefaultStopwords()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "stopwords-zh.txt");
        return File.Exists(path) ? File.ReadLines(path) : DefaultStopwords;
    }

    private static bool ContainsAnyCjk(string value)
    {
        foreach (var c in value)
        {
            if (c is >= '\u3400' and <= '\u9fff') return true;
        }

        return false;
    }

    private static readonly string[] DefaultStopwords =
        ["的", "了", "是", "我", "你", "他", "她", "它", "在", "有", "和", "就", "都", "也", "还", "吗", "呢", "啊", "吧", "哦", "嗯"];

    [GeneratedRegex(@"https?://\S+|www\.\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9_'-]*|[\u3400-\u9fff]+|\p{N}+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
