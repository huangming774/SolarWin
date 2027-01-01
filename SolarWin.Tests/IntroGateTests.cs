using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class IntroGateTests
{
    private sealed class MemoryIntroState : IIntroStateStore
    {
        public bool WelcomeSeen { get; set; }

        public string LastSeenVersion { get; set; } = string.Empty;
    }

    private static IntroSlide Slide(string title = "标题") => new("Home", title, "描述");

    private static IntroDeck Deck(string id, params IntroSlide[] slides) => new(id, id, slides);

    private static IntroCatalog Catalog(params IntroDeck[] decks) => new(decks);

    [Fact]
    public void FirstRunShowsWelcomeDeck()
    {
        var welcome = Deck(IntroDeck.WelcomeId, Slide());

        var pending = IntroGate.GetPendingDecks(Catalog(welcome), "2.0.7", new MemoryIntroState());

        Assert.Same(welcome, Assert.Single(pending));
    }

    [Fact]
    public void FirstRunWithVersionDeckQueuesWelcomeBeforeWhatsNew()
    {
        var welcome = Deck(IntroDeck.WelcomeId, Slide());
        var whatsNew = Deck(IntroDeck.WhatsNewId("2.0.7"), Slide());

        var pending = IntroGate.GetPendingDecks(Catalog(welcome, whatsNew), "2.0.7", new MemoryIntroState());

        Assert.Equal(new[] { welcome, whatsNew }, pending);
    }

    [Fact]
    public void NothingPendingWhenWelcomeSeenAndVersionUnchanged()
    {
        var state = new MemoryIntroState { WelcomeSeen = true, LastSeenVersion = "2.0.7" };
        var catalog = Catalog(
            Deck(IntroDeck.WelcomeId, Slide()),
            Deck(IntroDeck.WhatsNewId("2.0.7"), Slide()));

        Assert.Empty(IntroGate.GetPendingDecks(catalog, "2.0.7", state));
    }

    [Fact]
    public void VersionChangeShowsDeckForCurrentVersionOnly()
    {
        var state = new MemoryIntroState { WelcomeSeen = true, LastSeenVersion = "2.0.6" };
        var older = Deck(IntroDeck.WhatsNewId("2.0.6"), Slide());
        var current = Deck(IntroDeck.WhatsNewId("2.0.7"), Slide());
        var newer = Deck(IntroDeck.WhatsNewId("2.0.8"), Slide());

        var pending = IntroGate.GetPendingDecks(Catalog(older, current, newer), "2.0.7", state);

        Assert.Same(current, Assert.Single(pending));
    }

    [Fact]
    public void VersionChangeWithoutDeckShowsNothing()
    {
        var state = new MemoryIntroState { WelcomeSeen = true, LastSeenVersion = "2.0.6" };

        var pending = IntroGate.GetPendingDecks(Catalog(Deck(IntroDeck.WelcomeId, Slide())), "2.0.7", state);

        Assert.Empty(pending);
    }

    [Fact]
    public void MissingLastSeenVersionCountsAsChanged()
    {
        var state = new MemoryIntroState { WelcomeSeen = true };
        var whatsNew = Deck(IntroDeck.WhatsNewId("2.0.7"), Slide());

        var pending = IntroGate.GetPendingDecks(Catalog(whatsNew), "2.0.7", state);

        Assert.Same(whatsNew, Assert.Single(pending));
    }

    [Fact]
    public void MissingCurrentVersionNeverQueuesWhatsNew()
    {
        var state = new MemoryIntroState { WelcomeSeen = true, LastSeenVersion = "2.0.6" };
        var catalog = Catalog(Deck(IntroDeck.WhatsNewId("2.0.7"), Slide()));

        Assert.Empty(IntroGate.GetPendingDecks(catalog, null, state));
        Assert.Empty(IntroGate.GetPendingDecks(catalog, "  ", state));
    }

    [Fact]
    public void WelcomeDeckIsNotQueuedWhenMissingFromCatalog()
    {
        var state = new MemoryIntroState();

        Assert.Empty(IntroGate.GetPendingDecks(Catalog(), "2.0.7", state));
    }

    [Fact]
    public void SkippingWelcomeMarksItSeenWithoutTouchingVersion()
    {
        var state = new MemoryIntroState { LastSeenVersion = "2.0.6" };

        IntroGate.MarkSeen(Deck(IntroDeck.WelcomeId, Slide()), state, "2.0.7");

        Assert.True(state.WelcomeSeen);
        Assert.Equal("2.0.6", state.LastSeenVersion);
    }

    [Fact]
    public void FinishingWhatsNewRecordsCurrentVersionAndStopsRepeating()
    {
        var state = new MemoryIntroState { WelcomeSeen = true, LastSeenVersion = "2.0.6" };
        var whatsNew = Deck(IntroDeck.WhatsNewId("2.0.7"), Slide());
        var catalog = Catalog(whatsNew);

        IntroGate.MarkSeen(whatsNew, state, "2.0.7");

        Assert.Equal("2.0.7", state.LastSeenVersion);
        Assert.Empty(IntroGate.GetPendingDecks(catalog, "2.0.7", state));
    }

    [Fact]
    public void CatalogLookupIgnoresCase()
    {
        var catalog = Catalog(Deck("WhatsNew-2.0.7", Slide()));

        Assert.NotNull(catalog.Find(IntroDeck.WhatsNewId("2.0.7")));
        Assert.Null(catalog.Find("missing"));
    }

    [Fact]
    public void DeckIdHelpersProduceStableIds()
    {
        Assert.Equal("welcome", IntroDeck.WelcomeId);
        Assert.Equal("whatsnew-2.0.7", IntroDeck.WhatsNewId("2.0.7"));
        Assert.True(Deck(IntroDeck.WelcomeId, Slide()).IsWelcome);
        Assert.False(Deck(IntroDeck.WhatsNewId("2.0.7"), Slide()).IsWelcome);
    }
}

public sealed class IntroContentTests
{
    [Fact]
    public void WelcomeDeckExistsWithSlides()
    {
        var welcome = IntroContent.Catalog.Find(IntroDeck.WelcomeId);

        Assert.NotNull(welcome);
        Assert.NotEmpty(welcome!.Slides);
    }

    [Fact]
    public void EveryDeckHasCompleteSlides()
    {
        Assert.NotEmpty(IntroContent.Catalog.Decks);

        foreach (var deck in IntroContent.Catalog.Decks)
        {
            Assert.False(string.IsNullOrWhiteSpace(deck.Id));
            Assert.False(string.IsNullOrWhiteSpace(deck.Title));
            Assert.NotEmpty(deck.Slides);

            foreach (var slide in deck.Slides)
            {
                Assert.False(string.IsNullOrWhiteSpace(slide.IconSymbol));
                Assert.False(string.IsNullOrWhiteSpace(slide.Title));
                Assert.False(string.IsNullOrWhiteSpace(slide.Description));
            }
        }
    }

    [Fact]
    public void DeckIdsAreUnique()
    {
        var ids = IntroContent.Catalog.Decks.Select(deck => deck.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void CurrentReleaseHasWhatsNewDeck()
    {
        // 每次发版都要补一份对应版本的介绍；缺失时这个测试会提醒补上。
        Assert.NotNull(IntroContent.Catalog.Find(IntroDeck.WhatsNewId("2.0.10")));
    }
}
