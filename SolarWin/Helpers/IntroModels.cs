namespace SolarWin.Helpers;

/// <summary>
/// One intro page. <paramref name="IconSymbol"/> is a WinUI <c>Symbol</c> name
/// (for example <c>Home</c> or <c>Chat</c>) so the overlay can render it with
/// <c>SymbolIcon</c> without shipping glyph codepoints.
/// </summary>
public sealed record IntroSlide(string IconSymbol, string Title, string Description);

/// <summary>An ordered set of slides shown as one carousel (welcome tour or one release's highlights).</summary>
public sealed record IntroDeck(string Id, string Title, IReadOnlyList<IntroSlide> Slides)
{
    public const string WelcomeId = "welcome";

    public static string WhatsNewId(string version) => $"whatsnew-{version}";

    public bool IsWelcome => string.Equals(Id, WelcomeId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Read-only lookup over the decks shipped with the app.</summary>
public sealed class IntroCatalog
{
    private readonly List<IntroDeck> _decks;

    public IntroCatalog(IEnumerable<IntroDeck> decks)
    {
        ArgumentNullException.ThrowIfNull(decks);
        _decks = decks.ToList();
    }

    public IReadOnlyList<IntroDeck> Decks => _decks;

    public IntroDeck? Find(string? id) => string.IsNullOrWhiteSpace(id)
        ? null
        : _decks.FirstOrDefault(deck => string.Equals(deck.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Persisted "already shown" markers. Implemented over AppSettings in the app, in-memory in tests.</summary>
public interface IIntroStateStore
{
    bool WelcomeSeen { get; set; }

    string LastSeenVersion { get; set; }
}
