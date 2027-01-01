using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace SolarWin.Views;

public sealed partial class PostDetailPage : Page
{
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private CancellationTokenSource? _thumbnailLoadCts;
    private int _navigationVersion;
    private int _layoutBucket = -1;

    public PostDetailViewModel ViewModel { get; }

    public PostDetailPage()
    {
        ViewModel = App.Services.GetRequiredService<PostDetailViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        _imageLoader = App.Services.GetRequiredService<DysonFileImageLoader>();
        InitializeComponent();
        ViewModel.NavigateToUserProfile += OnNavigateToUserProfile;
        SizeChanged += OnPageSizeChanged;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Interlocked.Increment(ref _navigationVersion);
        ResetThumbnailLoads();
        UpdateResponsiveLayout(ActualWidth);

        if (e.Parameter is PostDetailRequest request)
        {
            ViewModel.Initialize(request.Item);
            if (request.FocusReply)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    ReplyTextBox.Focus(FocusState.Programmatic);
                });
            }
        }
        else if (e.Parameter is PostItemViewModel item)
        {
            ViewModel.Initialize(item);
        }

        ViewModel.RefreshAiAvailability();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Interlocked.Increment(ref _navigationVersion);
        CancelThumbnailLoads();
        // Cancel in-flight API/image work and clear media bindings before the visual tree tears down.
        ViewModel.Cleanup();
        base.OnNavigatedFrom(e);
    }

    private void AwardsExpander_OnExpanding(Expander sender, ExpanderExpandingEventArgs args)
        => ViewModel.EnsureAwardsLoaded();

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
        HeaderContainer.Padding = compact ? new Thickness(12, 10, 12, 6) : new Thickness(20, 12, 20, 8);
        DetailHeaderStack.Padding = compact ? new Thickness(12, 2, 12, 8) : new Thickness(20, 2, 20, 8);
    }

    private void CopyPostContent_OnClick(object sender, RoutedEventArgs e)
    {
        var text = ViewModel.CopyableText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            _toast.Success("已复制帖子内容");
        }
        catch
        {
            _toast.Error("复制失败");
        }
    }

    private void ReplyTextBox_OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (!ctrl.HasFlag(CoreVirtualKeyStates.Down) || !ViewModel.CanReply)
        {
            return;
        }

        e.Handled = true;
        if (ViewModel.SendReplyCommand.CanExecute(null))
        {
            ViewModel.SendReplyCommand.Execute(null);
        }
    }

    private async void PostImage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string url } || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var gallery = ImagePreviewLayout.BuildGalleryItems(ViewModel.ImageUrls, ViewModel.ImageUrls);
        if (gallery.Count == 0)
        {
            await ImagePreviewHelper.ShowAsync(
                XamlRoot,
                imageUrl: url,
                title: "图片预览",
                fullResUrl: url,
                imageLoader: _imageLoader).ConfigureAwait(true);
            return;
        }

        var clickedIndex = 0;
        for (var i = 0; i < gallery.Count; i++)
        {
            if (string.Equals(gallery[i].FullUrl, url.Trim(), StringComparison.Ordinal)
                || string.Equals(gallery[i].SeedUrl, url.Trim(), StringComparison.Ordinal))
            {
                clickedIndex = i;
                break;
            }
        }

        await ImagePreviewHelper.ShowGalleryAsync(
            XamlRoot,
            gallery,
            initialIndex: clickedIndex,
            imageLoader: _imageLoader).ConfigureAwait(true);
    }

    private async void ReplyImage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PostItemViewModel reply })
        {
            return;
        }

        var gallery = reply.GalleryImages.Count > 0
            ? reply.GalleryImages
            : ImagePreviewLayout.BuildGalleryItems(reply.ImageUrls, reply.FullImageUrls);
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

    private async void ReplyImageTile_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PostImagePreviewItem tile })
        {
            return;
        }

        var gallery = tile.GalleryImages.Count > 0
            ? tile.GalleryImages
            : (ImagePreviewGalleryItem[])[new ImagePreviewGalleryItem(tile.ThumbnailUrl, tile.FullUrl)];
        await ImagePreviewHelper.ShowGalleryAsync(
            XamlRoot,
            gallery,
            initialIndex: tile.Index,
            imageLoader: _imageLoader).ConfigureAwait(true);
    }

    private async void PostVideo_OnLoaded(object sender, RoutedEventArgs e)
    {
        var sourceKey = ViewModel.VideoSourceKey;
        var postIdText = ViewModel.PostIdText;
        if (sender is not FrameworkElement element
            || string.IsNullOrWhiteSpace(sourceKey)
            || !string.IsNullOrWhiteSpace(ViewModel.VideoThumbnailPath)) return;

        var videoName = ViewModel.VideoName;
        var videoMimeType = ViewModel.VideoMimeType;
        var expectedNavVersion = Volatile.Read(ref _navigationVersion);
        var pageToken = _thumbnailLoadCts?.Token ?? new CancellationToken(canceled: true);
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(pageToken);
        void CancelRequest(object sender, RoutedEventArgs args) => requestCancellation.Cancel();
        element.Unloaded += CancelRequest;
        try
        {
            var cache = App.Services.GetRequiredService<VideoMediaCache>();
            var thumbnailPath = await cache.GetThumbnailAsync(
                sourceKey,
                videoName,
                videoMimeType,
                960,
                540,
                requestCancellation.Token).ConfigureAwait(true);
            if (!requestCancellation.IsCancellationRequested
                && expectedNavVersion == Volatile.Read(ref _navigationVersion)
                && XamlRoot is not null
                && string.Equals(ViewModel.PostIdText, postIdText, StringComparison.Ordinal)
                && string.Equals(ViewModel.VideoSourceKey, sourceKey, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(thumbnailPath))
            {
                ViewModel.VideoThumbnailPath = thumbnailPath;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the page is left.
        }
        catch
        {
            // Keep the play overlay when thumbnail extraction fails.
        }
        finally
        {
            element.Unloaded -= CancelRequest;
        }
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

    private async void PostVideo_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ViewModel.VideoSourceKey)) return;
        var cache = App.Services.GetRequiredService<VideoMediaCache>();
        if (!await VideoPreviewHelper.ShowAsync(
                XamlRoot,
                ViewModel.VideoSourceKey,
                ViewModel.VideoName,
                ViewModel.VideoMimeType,
                cache).ConfigureAwait(true))
        {
            _toast.Error("视频暂时无法播放");
        }
    }

    private void BackButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
        else
        {
            Frame?.Navigate(typeof(PostsPage));
        }
    }

    private void ReplyList_OnContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        // FastWin2DImage owns reply-avatar load / lease release via EffectiveViewport + Unloaded.
    }

    private void ReplyAuthorAvatar_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            OpenReplyAuthor(item);
        }
    }

    private void ReplyAuthorName_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            OpenReplyAuthor(item);
        }
    }

    private async void TranslateReply_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel reply })
        {
            await ViewModel.ToggleReplyTranslateAsync(reply, forceRefresh: false).ConfigureAwait(true);
        }
    }

    private async void RetranslateReply_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel reply })
        {
            await ViewModel.ToggleReplyTranslateAsync(reply, forceRefresh: true).ConfigureAwait(true);
        }
    }

    private void OpenReplyAuthor(PostItemViewModel item)
    {
        var args = item.TryCreateAuthorProfileArgs();
        if (args is null)
        {
            _toast.Warning("无法打开主页：缺少用户名");
            return;
        }

        Frame?.Navigate(typeof(UserProfilePage), args);
    }

    private void OnNavigateToUserProfile(object? sender, UserProfileNavArgs args)
    {
        Frame?.Navigate(typeof(UserProfilePage), args);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelThumbnailLoads();
        SizeChanged -= OnPageSizeChanged;
        Unloaded -= OnUnloaded;
        ViewModel.NavigateToUserProfile -= OnNavigateToUserProfile;
        // Safety net if navigated-from was skipped (rare frame edge cases).
        ViewModel.Cleanup();
    }
}
