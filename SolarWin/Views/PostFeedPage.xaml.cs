using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;

namespace SolarWin.Views;

public sealed partial class PostFeedPage : Page
{
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly SolarWin.Controls.PostFeedViewport _viewport;
    private CancellationTokenSource? _thumbnailLoadCts;
    private int _layoutBucket = -1;

    public PostFeedViewModel ViewModel { get; }

    public PostFeedPage()
    {
        ViewModel = App.Services.GetRequiredService<PostFeedViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        _imageLoader = App.Services.GetRequiredService<DysonFileImageLoader>();
        InitializeComponent();
        _viewport = new SolarWin.Controls.PostFeedViewport(PostList, ViewModel.Items);
        _ = new SolarWin.Controls.ListImagePrefetch(PostList, ViewModel.Items, _imageLoader);
        ViewModel.OpenPost += OnOpenPost;
        SizeChanged += OnPageSizeChanged;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ResetThumbnailLoads();
        UpdateResponsiveLayout(ActualWidth);
        if (e.Parameter is PostFeedNavArgs args)
        {
            ViewModel.Initialize(args);
            ViewModel.RefreshAiAvailability();
            _viewport.Restore(ViewModel.Anchor);
        }
        else
        {
            ViewModel.RefreshAiAvailability();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Anchor = _viewport.Capture();
        _viewport.Cancel();
        CancelThumbnailLoads();
        ViewModel.Cleanup();
        base.OnNavigatedFrom(e);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        => UpdateResponsiveLayout(args.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var compact = width < 640;
        var bucket = compact ? 0 : 1;
        if (_layoutBucket == bucket)
        {
            return;
        }

        _layoutBucket = bucket;
        HeaderContainer.Padding = compact ? new Thickness(12, 12, 12, 8) : new Thickness(20, 16, 20, 8);
    }

    private void BackButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
        else
        {
            Frame?.Navigate(typeof(SphereExplorePage));
        }
    }

    private void PostList_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PostItemViewModel item)
        {
            ViewModel.OpenItemCommand.Execute(item);
        }
    }

    private void PostDetails_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            Frame?.Navigate(typeof(PostDetailPage), item);
        }
    }

    private void ReplyPost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            Frame?.Navigate(typeof(PostDetailPage), new PostDetailRequest(item, FocusReply: true));
        }
    }

    private async void LikePost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item } element)
        {
            CompositionMotion.SpringPulse(element, peakScale: 1.2f, durationMs: 160);
            await ViewModel.ToggleLikeAsync(item).ConfigureAwait(true);
        }
    }

    private async void BookmarkPost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item } element)
        {
            CompositionMotion.SpringPulse(element, peakScale: 1.2f, durationMs: 160);
            await ViewModel.ToggleBookmarkAsync(item).ConfigureAwait(true);
        }
    }

    private async void TranslatePost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            await ViewModel.ToggleTranslateAsync(item, forceRefresh: false).ConfigureAwait(true);
        }
    }

    private async void RetranslatePost_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            await ViewModel.ToggleTranslateAsync(item, forceRefresh: true).ConfigureAwait(true);
        }
    }

    private async void PostImage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PostItemViewModel item })
        {
            return;
        }

        var gallery = item.GalleryImages.Count > 0
            ? item.GalleryImages
            : ImagePreviewLayout.BuildGalleryItems(item.ImageUrls, item.FullImageUrls);
        if (gallery.Count == 0)
        {
            return;
        }

        await ImagePreviewHelper.ShowGalleryAsync(
            XamlRoot,
            gallery,
            initialIndex: 0,
            imageLoader: _imageLoader).ConfigureAwait(true);
    }

    private async void PostImageTile_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostImagePreviewItem tile })
        {
            var gallery = tile.GalleryImages.Count > 0
                ? tile.GalleryImages
                : (ImagePreviewGalleryItem[])[new ImagePreviewGalleryItem(tile.ThumbnailUrl, tile.FullUrl)];
            await ImagePreviewHelper.ShowGalleryAsync(
                XamlRoot,
                gallery,
                initialIndex: tile.Index,
                imageLoader: _imageLoader).ConfigureAwait(true);
        }
    }

    private async void PostVideo_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PostItemViewModel item } element
            || !item.HasVideo
            || !string.IsNullOrWhiteSpace(item.VideoThumbnailPath)
            || string.IsNullOrWhiteSpace(item.VideoSourceKey)) return;

        var pageToken = _thumbnailLoadCts?.Token ?? new CancellationToken(canceled: true);
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(pageToken);
        void CancelRequest(object sender, RoutedEventArgs args) => requestCancellation.Cancel();
        element.Unloaded += CancelRequest;
        try
        {
            var cache = App.Services.GetRequiredService<VideoMediaCache>();
            var thumbnailPath = await cache.GetThumbnailAsync(
                item.VideoSourceKey, item.VideoName, item.VideoMimeType, 640, 360, requestCancellation.Token).ConfigureAwait(true);
            if (!requestCancellation.IsCancellationRequested
                && element.XamlRoot is not null
                && !string.IsNullOrWhiteSpace(thumbnailPath))
            {
                item.VideoThumbnailPath = thumbnailPath;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the page is left.
        }
        catch
        {
            // Thumbnail is optional; the play overlay remains available.
        }
        finally
        {
            element.Unloaded -= CancelRequest;
        }
    }

    private async void PostVideo_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PostItemViewModel item }
            || string.IsNullOrWhiteSpace(item.VideoSourceKey)) return;

        var cache = App.Services.GetRequiredService<VideoMediaCache>();
        if (!await VideoPreviewHelper.ShowAsync(
                XamlRoot, item.VideoSourceKey, item.VideoName, item.VideoMimeType, cache).ConfigureAwait(true))
        {
            _toast.Error("视频暂时无法播放");
        }
    }

    private void AuthorName_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            var args = item.TryCreateAuthorProfileArgs();
            if (args is null)
            {
                _toast.Warning("无法打开主页：缺少用户名");
                return;
            }

            Frame?.Navigate(typeof(UserProfilePage), args);
        }
    }

    private void OnOpenPost(object? sender, PostItemViewModel item)
    {
        Frame?.Navigate(typeof(PostDetailPage), item);
    }

    private void ResetThumbnailLoads()
    {
        CancelThumbnailLoads();
        _thumbnailLoadCts = new CancellationTokenSource();
    }

    private void CancelThumbnailLoads()
    {
        var cancellation = Interlocked.Exchange(ref _thumbnailLoadCts, null);
        if (cancellation is null) return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewport.Cancel();
        CancelThumbnailLoads();
        SizeChanged -= OnPageSizeChanged;
        Unloaded -= OnUnloaded;
        ViewModel.OpenPost -= OnOpenPost;
        ViewModel.Cleanup();
    }
}
