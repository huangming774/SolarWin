using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace SolarWin.Helpers;

/// <summary>
/// Single-pass, zero-allocation syntax tokenizer powered by SIMD <see cref="SearchValues{T}"/>
/// and <see cref="FrozenSet{T}.AlternateLookup{TAlternateKey}"/>.
/// Eliminates backtracking regex overhead and temporary substring allocations.
/// </summary>
internal static class CodeHighlighting
{
    internal enum Kind { Keyword, String, Number, Comment }
    internal readonly record struct Span(int Start, int Length, Kind Color);

    private const int MaxHighlightedCharacters = 24_000;
    private const int MaxHighlightedTokens = 1_200;
    private const int MinKeywordLength = 2;
    private const int MaxKeywordLength = 10;

    private static readonly SearchValues<char> TokenStartChars = SearchValues.Create(
        "/#\"'`0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");
    private static readonly SearchValues<char> NewLineChars = SearchValues.Create("\r\n");
    private static readonly SearchValues<char> DoubleQuoteOrEscape = SearchValues.Create("\"\\");
    private static readonly SearchValues<char> SingleQuoteOrEscape = SearchValues.Create("'\\");
    private static readonly SearchValues<char> BacktickOrEscape = SearchValues.Create("`\\");
    private static readonly SearchValues<char> AsciiDigitChars = SearchValues.Create("0123456789");
    private static readonly SearchValues<char> HexDigitChars = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly SearchValues<char> AsciiWordChars = SearchValues.Create(
        "0123456789_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");

    private static readonly FrozenSet<string> Keywords = new[]
    {
        "abstract", "async", "await", "base", "bool", "break", "case", "catch", "class",
        "const", "continue", "def", "delete", "do", "double", "else", "enum", "export",
        "extends", "false", "finally", "float", "for", "foreach", "from", "function", "if",
        "implements", "import", "in", "int", "interface", "internal", "is", "let",
        "namespace", "new", "null", "object", "of", "override", "package", "private",
        "protected", "public", "readonly", "record", "return", "sealed", "select", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "using",
        "var", "virtual", "void", "while", "with", "yield",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KeywordLookup =
        Keywords.GetAlternateLookup<ReadOnlySpan<char>>();

    internal static List<Span> Tokenize(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text) || text.Length > MaxHighlightedCharacters)
        {
            return [];
        }

        var span = text.AsSpan();
        var length = span.Length;
        var ranges = new List<Span>(Math.Min(MaxHighlightedTokens, Math.Max(16, length / 12)));

        var i = 0;
        var iterations = 0;
        while (i < length && ranges.Count < MaxHighlightedTokens)
        {
            if ((++iterations & 63) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            var rel = span.Slice(i).IndexOfAny(TokenStartChars);
            if (rel < 0)
            {
                break;
            }

            i += rel;
            var c = span[i];

            if (c == '/')
            {
                if (i + 1 < length)
                {
                    var next = span[i + 1];
                    if (next == '/')
                    {
                        var nl = span.Slice(i + 2).IndexOfAny(NewLineChars);
                        var end = nl < 0 ? length : i + 2 + nl;
                        ranges.Add(new Span(i, end - i, Kind.Comment));
                        i = end;
                        continue;
                    }

                    if (next == '*')
                    {
                        var close = span.Slice(i + 2).IndexOf("*/", StringComparison.Ordinal);
                        if (close >= 0)
                        {
                            var end = i + 2 + close + 2;
                            ranges.Add(new Span(i, end - i, Kind.Comment));
                            i = end;
                            continue;
                        }
                    }
                }

                i++;
                continue;
            }

            if (c == '#')
            {
                var nl = span.Slice(i + 1).IndexOfAny(NewLineChars);
                var end = nl < 0 ? length : i + 1 + nl;
                ranges.Add(new Span(i, end - i, Kind.Comment));
                i = end;
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                var quoteSearch = c == '"'
                    ? DoubleQuoteOrEscape
                    : c == '\''
                        ? SingleQuoteOrEscape
                        : BacktickOrEscape;
                var pos = i + 1;
                var foundEnd = -1;
                while (pos < length)
                {
                    var step = span.Slice(pos).IndexOfAny(quoteSearch);
                    if (step < 0)
                    {
                        break;
                    }

                    pos += step;
                    if (span[pos] == '\\')
                    {
                        if (pos + 1 < length)
                        {
                            pos += 2;
                            continue;
                        }

                        break;
                    }

                    foundEnd = pos + 1;
                    break;
                }

                if (foundEnd > i)
                {
                    ranges.Add(new Span(i, foundEnd - i, Kind.String));
                    i = foundEnd;
                    continue;
                }

                i++;
                continue;
            }

            if (c is >= '0' and <= '9')
            {
                if (i > 0 && IsWordChar(span[i - 1]))
                {
                    var skip = span.Slice(i).IndexOfAnyExcept(AsciiWordChars);
                    i = skip < 0 ? length : i + skip;
                    continue;
                }

                int end;
                if (c == '0' && i + 2 < length && (span[i + 1] is 'x' or 'X') && IsHexDigit(span[i + 2]))
                {
                    var tail = span.Slice(i + 2).IndexOfAnyExcept(HexDigitChars);
                    end = tail < 0 ? length : i + 2 + tail;
                }
                else
                {
                    var tail = span.Slice(i).IndexOfAnyExcept(AsciiDigitChars);
                    end = tail < 0 ? length : i + tail;
                    if (end + 1 < length && span[end] == '.' && span[end + 1] is >= '0' and <= '9')
                    {
                        var frac = span.Slice(end + 1).IndexOfAnyExcept(AsciiDigitChars);
                        end = frac < 0 ? length : end + 1 + frac;
                    }
                }

                if (end == length || !IsWordChar(span[end]))
                {
                    ranges.Add(new Span(i, end - i, Kind.Number));
                    i = end;
                }
                else
                {
                    var rest = span.Slice(end).IndexOfAnyExcept(AsciiWordChars);
                    i = rest < 0 ? length : end + rest;
                }

                continue;
            }

            // ASCII letter: scan full ASCII identifier and test word boundaries + FrozenSet lookup.
            var wordTail = span.Slice(i).IndexOfAnyExcept(AsciiWordChars);
            var wordEnd = wordTail < 0 ? length : i + wordTail;
            var wordLen = wordEnd - i;
            if (wordLen is >= MinKeywordLength and <= MaxKeywordLength
                && (i == 0 || !IsWordChar(span[i - 1]))
                && (wordEnd == length || !IsWordChar(span[wordEnd]))
                && KeywordLookup.Contains(span.Slice(i, wordLen)))
            {
                ranges.Add(new Span(i, wordLen, Kind.Keyword));
            }

            i = wordEnd;
        }

        return ranges;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexDigit(char c)
        => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordChar(char c)
        => c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_'
           || (c > 127 && char.IsLetterOrDigit(c));
}
