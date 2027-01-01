using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace SolarWin.Views;

public sealed partial class PostsPage : Page
{
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly SolarWin.Controls.PostFeedViewport _viewport;
    private CancellationTokenSource? _thumbnailLoadCts;
    private ScrollViewer? _feedScrollViewer;
    private bool _syncingSelectorBar;
    private bool? _lastCompact;

    public PostsViewModel ViewModel { get; }

    public PostsPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<PostsViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        _imageLoader = App.Services.GetRequiredService<DysonFileImageLoader>();
        InitializeComponent();
        _viewport = new SolarWin.Controls.PostFeedViewport(PostList, ViewModel.Items);
        _ = new SolarWin.Controls.ListImagePrefetch(PostList, ViewModel.Items, _imageLoader);
        SizeChanged += OnPageSizeChanged;
        Unloaded += OnPageUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ResetThumbnailLoads();
        ViewModel.RefreshAiAvailability();
        ViewModel.CaptureViewport = _viewport.Capture;
        ViewModel.RestoreViewport = _viewport.Restore;
        _viewport.Restore(ViewModel.Anchor);
        SyncFeedSelectorBar();
        UpdateResponsiveLayout(ActualWidth);
        if (ViewModel.NeedsInitialLoad && ViewModel.LoadCommand.CanExecute(null))
        {
            ViewModel.LoadCommand.Execute(null);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Anchor = _viewport.Capture();
        DetachViewport();
        CancelThumbnailLoads();
        base.OnNavigatedFrom(e);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        => UpdateResponsiveLayout(args.NewSize.Width);

    private void OnPageUnloaded(object sender, RoutedEventArgs args)
    {
        DetachViewport();
        DetachScrollViewer();
    }

    private void DetachViewport()
    {
        _viewport.Cancel();
        if (ReferenceEquals(ViewModel.CaptureViewport?.Target, _viewport))
        {
            ViewModel.CaptureViewport = null;
            ViewModel.RestoreViewport = null;
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var compact = width < 680;
        if (_lastCompact == compact)
        {
            return;
        }

        _lastCompact = compact;
        HeaderContainer.Padding = compact ? new Thickness(12, 12, 12, 8) : new Thickness(20, 16, 20, 8);
        Grid.SetRow(PostSearchBox, compact ? 1 : 0);
        Grid.SetColumn(PostSearchBox, compact ? 0 : 1);
        Grid.SetColumnSpan(PostSearchBox, compact ? 2 : 1);
        PostSearchBox.Width = compact ? double.NaN : 240;
        PostSearchBox.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    private void SyncFeedSelectorBar()
    {
        _syncingSelectorBar = true;
        try
        {
            FeedSelectorBar.SelectedItem = ViewModel.FeedModeIndex switch
            {
                1 => PublicTab,
                2 => BookmarksTab,
                _ => TimelineTab,
            };
        }
        finally
        {
            _syncingSelectorBar = false;
        }
    }

    private void FeedSelectorBar_OnSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSelectorBar || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        var nextIndex = item.Tag switch
        {
            "1" => 1,
            "2" => 2,
            _ => 0,
        };

        if (ViewModel.FeedModeIndex != nextIndex)
        {
            ViewModel.FeedModeIndex = nextIndex;
        }
    }

    private void PostSearchBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.SearchQuery = args.QueryText ?? string.Empty;
        if (ViewModel.SearchCommand.CanExecute(null))
        {
            ViewModel.SearchCommand.Execute(null);
        }
    }

    private void PostSearchBox_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput
            && string.IsNullOrWhiteSpace(sender.Text)
            && ViewModel.HasActiveSearch
            && ViewModel.ClearSearchCommand.CanExecute(null))
        {
            ViewModel.ClearSearchCommand.Execute(null);
        }
    }

    private void PostList_OnLoaded(object sender, RoutedEventArgs e)
    {
        DetachScrollViewer();
        _feedScrollViewer = FindDescendant<ScrollViewer>(PostList);
        if (_feedScrollViewer is not null)
        {
            _feedScrollViewer.ViewChanged += FeedScrollViewer_OnViewChanged;
            UpdateBackToTopVisibility();
        }
    }

    private void DetachScrollViewer()
    {
        if (_feedScrollViewer is not null)
        {
            _feedScrollViewer.ViewChanged -= FeedScrollViewer_OnViewChanged;
            _feedScrollViewer = null;
        }
    }

    private void FeedScrollViewer_OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        => UpdateBackToTopVisibility();

    private bool _backToTopVisible;

    private void UpdateBackToTopVisibility()
    {
        var show = (_feedScrollViewer?.VerticalOffset ?? 0) > 480;
        if (show == _backToTopVisible) return;
        _backToTopVisible = show;
        BackToTopButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BackToTop_OnClick(object sender, RoutedEventArgs e)
    {
        _feedScrollViewer?.ChangeView(null, 0, null);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private async void OpenComposer_OnClick(object sender, RoutedEventArgs e)
    {
        if (FindName(nameof(ComposerDialog)) is not ContentDialog dialog) return;
        dialog.XamlRoot = XamlRoot;
        await dialog.ShowSafeAsync();
    }

    private void ComposerDialog_OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ComposerTextBox.Focus(FocusState.Programmatic);
    }

    private async void ComposerTextBox_OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (!ctrl.HasFlag(CoreVirtualKeyStates.Down) || !ViewModel.CanPost)
        {
            return;
        }

        e.Handled = true;
        if (ViewModel.CreatePostCommand.CanExecute(null))
        {
            await ViewModel.CreatePostCommand.ExecuteAsync(null);
            if (!ViewModel.HasComposerDraft)
            {
                ComposerDialog.Hide();
            }
        }
    }

    private async void ComposerDialog_OnPrimaryButtonClick(
        ContentDialog sender,
        ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (!ViewModel.CreatePostCommand.CanExecute(null))
        {
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            await ViewModel.CreatePostCommand.ExecuteAsync(null);
            args.Cancel = ViewModel.HasComposerDraft;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void StickerPickerFlyout_OnOpened(object sender, object e)
    {
        try
        {
            await ViewModel.EnsurePostStickerPickerLoadedAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PostStickerGrid_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is StickerPickItem item && ViewModel.AddPostSticker(item))
        {
            StickerPickerFlyout.Hide();
            ComposerTextBox.Focus(FocusState.Programmatic);
            ComposerTextBox.SelectionStart = ComposerTextBox.Text.Length;
        }
    }

    private async void PickImage_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAddAttachments)
        {
            _toast.Warning($"每条帖子最多添加 {PostsViewModel.MaxPendingAttachments} 个附件");
            return;
        }

        var picker = new FileOpenPicker();
        var hwnd = WindowNative.GetWindowHandle(App.Window);
        InitializeWithWindow.Initialize(picker, hwnd);
        picker.ViewMode = PickerViewMode.Thumbnail;
        picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".gif");
        picker.FileTypeFilter.Add(".webp");
        picker.FileTypeFilter.Add(".bmp");
        picker.FileTypeFilter.Add(".heic");

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0)
        {
            return;
        }

        var availableSlots = PostsViewModel.MaxPendingAttachments - ViewModel.PendingAttachments.Count;
        if (availableSlots <= 0)
        {
            _toast.Warning($"每条帖子最多添加 {PostsViewModel.MaxPendingAttachments} 个附件");
            return;
        }

        if (files.Count > availableSlots)
        {
            _toast.Warning($"本次只添加前 {availableSlots} 个文件；每条帖子最多 {PostsViewModel.MaxPendingAttachments} 个附件");
        }

        var selected = files.Take(availableSlots)
            .Select(static file => new PostsViewModel.LocalImageUploadItem(
                FileName: file.Name,
                ContentType: string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType,
                OpenAsync: () => Task.Run(async () =>
                {
                    var props = await file.GetBasicPropertiesAsync().AsTask().ConfigureAwait(false);
                    var stream = await file.OpenStreamForReadAsync().ConfigureAwait(false);
                    return (stream, (long)props.Size);
                })))
            .ToList();

        await ViewModel.AttachLocalImagesBatchAsync(selected, maxConcurrency: 3);
    }

    private async void PickVideo_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAddAttachments)
        {
            _toast.Warning($"每条帖子最多添加 {PostsViewModel.MaxPendingAttachments} 个附件");
            return;
        }

        var picker = new FileOpenPicker();
        var hwnd = WindowNative.GetWindowHandle(App.Window);
        InitializeWithWindow.Initialize(picker, hwnd);
        picker.ViewMode = PickerViewMode.Thumbnail;
        picker.SuggestedStartLocation = PickerLocationId.VideosLibrary;
        foreach (var extension in new[] { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v" })
        {
            picker.FileTypeFilter.Add(extension);
        }

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        try
        {
            var properties = await file.GetBasicPropertiesAsync();
            await using var stream = await file.OpenStreamForReadAsync();
            var contentType = ResolveVideoContentType(file.Name, file.ContentType);
            await ViewModel.AttachLocalVideoAsync(stream, file.Name, contentType, (long)properties.Size);
        }
        catch (Exception ex)
        {
            _toast.Error($"添加视频失败：{ex.Message}");
        }
    }

    private static string ResolveVideoContentType(string fileName, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType)
            && contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return contentType;

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".avi" => "video/x-msvideo",
            _ => "video/mp4",
        };
    }

    private void RemovePending_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PendingPostAttachment item }
            && ViewModel.RemovePendingAttachmentCommand.CanExecute(item))
        {
            ViewModel.RemovePendingAttachmentCommand.Execute(item);
        }
    }

    private void PostList_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PostItemViewModel item)
        {
            Frame?.Navigate(typeof(PostDetailPage), item);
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

    private void AuthorAvatar_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            OpenAuthorProfile(item);
        }
    }

    private void AuthorName_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            OpenAuthorProfile(item);
        }
    }

    private async void PostImage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PostItemViewModel item })
        {
            await ShowPostImagePreviewAsync(item, initialIndex: 0).ConfigureAwait(true);
        }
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

    private async Task ShowPostImagePreviewAsync(PostItemViewModel item, int initialIndex = 0)
    {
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
            initialIndex: initialIndex,
            imageLoader: _imageLoader).ConfigureAwait(true);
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
        if (sender is not FrameworkElement { Tag: PostItemViewModel item }
            || string.IsNullOrWhiteSpace(item.VideoSourceKey)) return;

        var cache = App.Services.GetRequiredService<VideoMediaCache>();
        if (!await VideoPreviewHelper.ShowAsync(
                XamlRoot, item.VideoSourceKey, item.VideoName, item.VideoMimeType, cache).ConfigureAwait(true))
        {
            _toast.Error("视频暂时无法播放");
        }
    }

    private void OpenAuthorProfile(PostItemViewModel item)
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
