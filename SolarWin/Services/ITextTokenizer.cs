namespace SolarWin.Services;

/// <summary>Callback invoked for each emitted token span without intermediate string allocations.</summary>
public delegate void TokenSpanVisitor(ReadOnlySpan<char> token);

public interface ITextTokenizer
{
    IEnumerable<string> Tokenize(string text);

    /// <summary>
    /// Streams tokens directly as <see cref="ReadOnlySpan{T}"/> slices so bulk frequency counters
    /// can increment existing dictionary entries with zero heap allocations.
    /// </summary>
    void TokenizeTo(string text, TokenSpanVisitor onToken)
    {
        foreach (var token in Tokenize(text))
        {
            onToken(token.AsSpan());
        }
    }
}
