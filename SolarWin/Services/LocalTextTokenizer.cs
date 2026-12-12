using System.Buffers;
using System.Text.RegularExpressions;

namespace SolarWin.Services;

/// <summary>
/// Dependency-free local tokenizer accelerated by .NET SIMD <see cref="SearchValues{T}"/>
/// and zero-state-machine <see cref="ReadOnlySpan{T}"/> scanning.
/// English words are normalized directly; Chinese runs are split around stopwords via
/// vectorized multi-pattern and single-char scans, and long runs use deterministic
/// two-character shingles.
/// </summary>
public sealed partial class LocalTextTokenizer : ITextTokenizer
{
    private static readonly SearchValues<string> UrlHintSearch =
        SearchValues.Create(["http://", "https://", "www."], StringComparison.OrdinalIgnoreCase);

    private readonly HashSet<string> _stopwords;
    private readonly string[] _multiCharCjkStopwords;
    private readonly SearchValues<string>? _multiCharCjkStopwordSearch;
    private readonly SearchValues<char>? _singleCharCjkStopwordSearch;

    public LocalTextTokenizer()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "stopwords-zh.txt");
        _stopwords = File.Exists(path)
            ? File.ReadLines(path)
                .Select(static x => x.Trim())
                .Where(static x => x.Length > 0 && !x.StartsWith('#'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : DefaultStopwords.ToHashSet(StringComparer.OrdinalIgnoreCase);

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
        _multiCharCjkStopwords = multiCharCjk.ToArray();
        _multiCharCjkStopwordSearch = _multiCharCjkStopwords.Length > 0
            ? SearchValues.Create(_multiCharCjkStopwords, StringComparison.Ordinal)
            : null;
        _singleCharCjkStopwordSearch = singleCharCjk.Count > 0
            ? SearchValues.Create(singleCharCjk.ToArray())
            : null;
    }

    public IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var cleaned = text;
        if (cleaned.AsSpan().ContainsAny(UrlHintSearch))
        {
            cleaned = UrlRegex().Replace(cleaned, " ");
        }

        if (cleaned.Contains('@', StringComparison.Ordinal))
        {
            cleaned = EmailRegex().Replace(cleaned, " ");
        }

        var tokens = new List<string>(8);
        var cleanedSpan = cleaned.AsSpan();
        foreach (var match in TokenRegex().EnumerateMatches(cleanedSpan))
        {
            var span = cleanedSpan.Slice(match.Index, match.Length).Trim();
            if (span.Length == 0) continue;

            var first = span[0];
            if (char.IsNumber(first)) continue;

            if (first is >= '\u3400' and <= '\u9fff')
            {
                TokenizeChineseRun(span, tokens);
                continue;
            }

            if (span.Length < 2) continue;

            var token = span.ToString().ToLowerInvariant();
            if (!_stopwords.Contains(token))
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    private void TokenizeChineseRun(ReadOnlySpan<char> run, List<string> output)
    {
        // Fast path: SIMD check proves no CJK stopwords exist in this run at all.
        var hasMulti = _multiCharCjkStopwordSearch is not null
            && run.ContainsAny(_multiCharCjkStopwordSearch);
        var hasSingle = _singleCharCjkStopwordSearch is not null
            && run.ContainsAny(_singleCharCjkStopwordSearch);

        if (!hasMulti && !hasSingle)
        {
            EmitChinesePart(run, output);
            return;
        }

        if (!hasMulti)
        {
            SplitSingleCharStopwords(run, _singleCharCjkStopwordSearch!, output);
            return;
        }

        var parts = new List<string> { run.ToString() };
        foreach (var stopword in _multiCharCjkStopwords)
        {
            for (var i = parts.Count - 1; i >= 0; i--)
            {
                var current = parts[i];
                if (current.Length < stopword.Length
                    || !current.Contains(stopword, StringComparison.Ordinal))
                {
                    continue;
                }

                var split = current.Split(
                    stopword,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                parts.RemoveAt(i);
                parts.InsertRange(i, split);
            }
        }

        if (!hasSingle || _singleCharCjkStopwordSearch is null)
        {
            foreach (var part in parts)
            {
                EmitChinesePart(part.AsSpan(), output);
            }

            return;
        }

        // Single-character stopwords cannot overlap, so one SIMD IndexOfAny pass is
        // mathematically equivalent to splitting each single-char stopword sequentially.
        foreach (var part in parts)
        {
            SplitSingleCharStopwords(part.AsSpan(), _singleCharCjkStopwordSearch, output);
        }
    }

    private static void SplitSingleCharStopwords(
        ReadOnlySpan<char> part,
        SearchValues<char> stopChars,
        List<string> output)
    {
        var remaining = part;
        while (!remaining.IsEmpty)
        {
            var idx = remaining.IndexOfAny(stopChars);
            if (idx < 0)
            {
                EmitChinesePart(remaining, output);
                break;
            }

            if (idx > 0)
            {
                EmitChinesePart(remaining[..idx], output);
            }

            remaining = remaining[(idx + 1)..];
        }
    }

    private static void EmitChinesePart(ReadOnlySpan<char> part, List<string> output)
    {
        if (part.Length is >= 2 and <= 6)
        {
            output.Add(part.ToString());
        }
        else if (part.Length > 6)
        {
            for (var i = 0; i < part.Length - 1; i += 2)
            {
                output.Add(part.Slice(i, Math.Min(2, part.Length - i)).ToString());
            }
        }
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
