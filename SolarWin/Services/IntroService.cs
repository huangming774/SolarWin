using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// Supplies the welcome / what's-new decks, remembers which ones were already shown,
/// and lets other pages ask the shell to replay the intro.
/// </summary>
public interface IIntroService
{
    /// <summary>Raised when another page (settings) wants the shell to replay the intro.</summary>
    event EventHandler? ShowRequested;

    /// <summary>Decks that still have to be shown on startup, in playback order.</summary>
    IReadOnlyList<IntroDeck> GetPendingDecks();

    /// <summary>Deck to replay on demand: this version's highlights, or the welcome tour when there is none.</summary>
    IntroDeck? GetReplayDeck();

    /// <summary>Records a deck as seen. Finishing and skipping both count.</summary>
    void MarkSeen(IntroDeck deck);

    void RequestShow();
}

public sealed class IntroService : IIntroService, IIntroStateStore
{
    private readonly IntroCatalog _catalog = IntroContent.Catalog;

    public event EventHandler? ShowRequested;

    public bool WelcomeSeen
    {
        get => AppSettings.IntroWelcomeSeen;
        set => AppSettings.IntroWelcomeSeen = value;
    }

    public string LastSeenVersion
    {
        get => AppSettings.IntroLastSeenVersion;
        set => AppSettings.IntroLastSeenVersion = value;
    }

    public IReadOnlyList<IntroDeck> GetPendingDecks()
        => IntroGate.GetPendingDecks(_catalog, AppVersionHelper.ResolveCurrentVersion(), this);

    public IntroDeck? GetReplayDeck()
        => _catalog.Find(IntroDeck.WhatsNewId(AppVersionHelper.ResolveCurrentVersion()))
           ?? _catalog.Find(IntroDeck.WelcomeId);

    public void MarkSeen(IntroDeck deck)
        => IntroGate.MarkSeen(deck, this, AppVersionHelper.ResolveCurrentVersion());

    public void RequestShow() => ShowRequested?.Invoke(this, EventArgs.Empty);
}
