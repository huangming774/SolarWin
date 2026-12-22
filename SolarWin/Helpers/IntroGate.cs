namespace SolarWin.Helpers;

/// <summary>
/// Decides which intro decks still have to be shown, and records them as seen.
/// Pure logic: no UI, no storage — the caller supplies the catalog, version and state.
/// </summary>
public static class IntroGate
{
    /// <summary>
    /// Decks to play now, in order: the welcome tour while it has never been seen,
    /// then the current version's "what's new" deck when the version changed.
    /// Only the current version is considered — older decks are never backfilled.
    /// </summary>
    public static IReadOnlyList<IntroDeck> GetPendingDecks(IntroCatalog catalog, string? currentVersion, IIntroStateStore state)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(state);

        var pending = new List<IntroDeck>();

        if (!state.WelcomeSeen && catalog.Find(IntroDeck.WelcomeId) is { } welcome)
        {
            pending.Add(welcome);
        }

        var version = Normalize(currentVersion);
        if (version.Length > 0
            && !string.Equals(Normalize(state.LastSeenVersion), version, StringComparison.OrdinalIgnoreCase)
            && catalog.Find(IntroDeck.WhatsNewId(version)) is { } whatsNew)
        {
            pending.Add(whatsNew);
        }

        return pending;
    }

    /// <summary>
    /// Records one deck as seen. Finishing or skipping counts the same way.
    /// The welcome deck only flips its own flag; a release deck stores the current version.
    /// </summary>
    public static void MarkSeen(IntroDeck deck, IIntroStateStore state, string? currentVersion)
    {
        ArgumentNullException.ThrowIfNull(deck);
        ArgumentNullException.ThrowIfNull(state);

        if (deck.IsWelcome)
        {
            state.WelcomeSeen = true;
            return;
        }

        var version = Normalize(currentVersion);
        if (version.Length > 0)
        {
            state.LastSeenVersion = version;
        }
    }

    private static string Normalize(string? raw) => raw?.Trim() ?? string.Empty;
}
