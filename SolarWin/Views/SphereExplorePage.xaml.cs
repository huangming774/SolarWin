using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Views;

public sealed partial class SphereExplorePage : Page
{
    private int _layoutBucket = -1;

    public SphereExploreViewModel ViewModel { get; }

    public SphereExplorePage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<SphereExploreViewModel>();
        InitializeComponent();
        ExploreSelectorBar.SelectedItem = DiscoverTab;
        Loaded += OnLoaded;
        SizeChanged += OnPageSizeChanged;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToPublisher -= OnNavigateToPublisher;
        ViewModel.NavigateToPost -= OnNavigateToPost;
        ViewModel.NavigateToFeed -= OnNavigateToFeed;
        ViewModel.NavigateToPublisher += OnNavigateToPublisher;
        ViewModel.NavigateToPost += OnNavigateToPost;
        ViewModel.NavigateToFeed += OnNavigateToFeed;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateResponsiveLayout(ActualWidth);
        if (ViewModel.RefreshOnEntry.IsDue && ViewModel.LoadCommand.CanExecute(null))
        {
            ViewModel.LoadCommand.Execute(null);
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateResponsiveLayout(e.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var widthBucket = width < 640 ? 0 : width < 660 ? 1 : width < 720 ? 2 : width < 780 ? 3 : 4;
        var realizedMask = (PublishersContent is not null ? 1 : 0)
                           | (StickersContent is not null ? 2 : 0)
                           | (LibraryContent is not null ? 4 : 0)
                           | (SupportContent is not null ? 8 : 0)
                           | (MonetizeGrid is not null ? 16 : 0)
                           | (CreatePublisherGrid is not null ? 32 : 0);
        var stateKey = (widthBucket << 6) | realizedMask;
        if (_layoutBucket == stateKey)
        {
            return;
        }

        _layoutBucket = stateKey;
        var compact = widthBucket == 0;
        var horizontal = compact ? 14 : 24;
        HeaderContainer.Padding = new Thickness(horizontal, compact ? 12 : 16, horizontal, 10);
        var panelPadding = new Thickness(horizontal, 4, horizontal, 32);
        DiscoverContent.Padding = panelPadding;
        if (PublishersContent is not null) PublishersContent.Padding = panelPadding;
        if (StickersContent is not null) StickersContent.Padding = panelPadding;
        if (LibraryContent is not null) LibraryContent.Padding = panelPadding;
        if (SupportContent is not null) SupportContent.Padding = panelPadding;

        SetTwoColumnGrid(TagsCategoriesGrid, TagsCol, CategoriesCol, CategoriesCard, stack: widthBucket < 4);
        if (MonetizeGrid is not null) SetTwoColumnGrid(MonetizeGrid, AwardCol, SponsorCol, SponsorCard, stack: widthBucket < 3);

        if (CreatePublisherGrid is null) return;
        if (widthBucket < 2)
        {
            CreatePublisherGrid.ColumnSpacing = 0;
            CreatePubCol1.Width = new GridLength(0);
            CreatePubCol2.Width = new GridLength(0);
            Grid.SetColumn(NewPublisherNickBox, 0);
            Grid.SetRow(NewPublisherNickBox, 1);
            Grid.SetColumn(CreatePublisherBtn, 0);
            Grid.SetRow(CreatePublisherBtn, 2);
            CreatePublisherBtn.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            CreatePublisherGrid.ColumnSpacing = 10;
            CreatePubCol1.Width = new GridLength(1, GridUnitType.Star);
            CreatePubCol2.Width = GridLength.Auto;
            Grid.SetColumn(NewPublisherNickBox, 1);
            Grid.SetRow(NewPublisherNickBox, 0);
            Grid.SetColumn(CreatePublisherBtn, 2);
            Grid.SetRow(CreatePublisherBtn, 0);
            CreatePublisherBtn.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private static void SetTwoColumnGrid(
        Grid grid,
        ColumnDefinition firstCol,
        ColumnDefinition secondCol,
        FrameworkElement secondItem,
        bool stack)
    {
        if (stack)
        {
            grid.ColumnSpacing = 0;
            firstCol.Width = new GridLength(1, GridUnitType.Star);
            secondCol.Width = new GridLength(0);
            Grid.SetColumn(secondItem, 0);
            Grid.SetRow(secondItem, 1);
        }
        else
        {
            grid.ColumnSpacing = 16;
            firstCol.Width = new GridLength(1, GridUnitType.Star);
            secondCol.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(secondItem, 1);
            Grid.SetRow(secondItem, 0);
        }
    }

    private void ExploreSelectorBar_OnSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string ?? "0";
        var (tabIndex, section) = tag switch
        {
            "1" => (1, nameof(PublishersPanel)),
            "2" => (2, nameof(StickersPanel)),
            "3" => (3, nameof(LibraryPanel)),
            "4" => (4, nameof(SupportPanel)),
            _ => (0, nameof(DiscoverPanel)),
        };
        // FindName materializes this tab on first use. Keep its form fields and scroll position.
        if (FindName(section) is not ScrollViewer selected) return;
        foreach (var panel in new[] { DiscoverPanel, PublishersPanel, StickersPanel, LibraryPanel, SupportPanel })
        {
            if (panel is not null) panel.Visibility = ReferenceEquals(panel, selected)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateResponsiveLayout(ActualWidth);
        if (IsLoaded)
        {
            _ = ViewModel.EnsureTabLoadedAsync(tabIndex);
        }
    }

    private void ErrorInfoBar_OnCloseButtonClick(InfoBar sender, object args)
    {
        ViewModel.DismissErrorCommand.Execute(null);
    }

    private void PublisherSearchBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.PublisherSearchQuery = args.QueryText ?? string.Empty;
        ViewModel.SearchPublishersCommand.Execute(null);
    }

    private void PublisherSearchBox_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && string.IsNullOrWhiteSpace(sender.Text))
        {
            ViewModel.SearchPublishersCommand.Execute(null);
        }
    }

    private void CollectionPublisherBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.CollectionPublisherName = args.QueryText ?? string.Empty;
        ViewModel.LoadCollectionsCommand.Execute(null);
    }

    private void StickerSearchBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.StickerSearchQuery = args.QueryText ?? string.Empty;
        ViewModel.SearchStickersCommand.Execute(null);
    }

    private void PostCard_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            ViewModel.OpenPostCommand.Execute(item);
        }
    }

    private void Unbookmark_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            ViewModel.UnbookmarkPostCommand.Execute(item);
        }
    }

    private void OpenTagFeed_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.OpenTagFeedCommand.Execute(item);
        }
    }

    private void SubscribeTag_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.SubscribeTagCommand.Execute(item);
        }
    }

    private void UnsubscribeTag_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.UnsubscribeTagCommand.Execute(item);
        }
    }

    private void OpenCategoryFeed_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.OpenCategoryFeedCommand.Execute(item);
        }
    }

    private void SubscribeCategory_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.SubscribeCategoryCommand.Execute(item);
        }
    }

    private void UnsubscribeCategory_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.UnsubscribeCategoryCommand.Execute(item);
        }
    }

    private void OpenPublisher_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.OpenPublisherCommand.Execute(item);
        }
    }

    private void AcceptInvite_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.AcceptPublisherInviteCommand.Execute(item);
        }
    }

    private void DeclineInvite_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.DeclinePublisherInviteCommand.Execute(item);
        }
    }

    private void UnsubscribePublisher_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.UnsubscribePublisherCommand.Execute(item);
        }
    }

    private void OpenCollectionFeed_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.OpenCollectionFeedCommand.Execute(item);
        }
    }

    private void SubscribeCollection_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.SubscribeCollectionCommand.Execute(item);
        }
    }

    private void OpenSubscribedPost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel item })
        {
            ViewModel.OpenSubscribedPostCommand.Execute(item);
        }
    }

    private void OpenStickerPack_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StickerPackItemViewModel item })
        {
            ViewModel.OpenStickerPackCommand.Execute(item);
        }
    }

    private void OwnStickerPack_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StickerPackItemViewModel item })
        {
            ViewModel.OwnStickerPackCommand.Execute(item);
        }
    }

    private void OpenStickerHit_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StickerItemViewModel item })
        {
            ViewModel.OpenPackFromStickerHit(item);
        }
    }

    private void OnNavigateToPublisher(object? sender, PublisherNavArgs args)
    {
        Frame?.Navigate(typeof(PublisherDetailPage), args);
    }

    private void OnNavigateToPost(object? sender, PostItemViewModel item)
    {
        Frame?.Navigate(typeof(PostDetailPage), item);
    }

    private void OnNavigateToFeed(object? sender, PostFeedNavArgs args)
    {
        Frame?.Navigate(typeof(PostFeedPage), args);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToPublisher -= OnNavigateToPublisher;
        ViewModel.NavigateToPost -= OnNavigateToPost;
        ViewModel.NavigateToFeed -= OnNavigateToFeed;
    }
}
