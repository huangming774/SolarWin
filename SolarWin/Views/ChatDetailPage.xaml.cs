using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace SolarWin.Views;

public sealed partial class ChatDetailPage : Page
{
    private readonly IToastService _toast;
    private ScrollViewer? _messageScrollViewer;
    private bool _scrollHooked;
    private bool _windowActivationHooked;
    private bool _windowWasInactive;
    private bool _followNewMessages = true;
    private bool _bottomScrollQueued;
    private bool _forceBottomScroll;
    private MessageItemViewModel? _historyAnchor;
    private double _historyAnchorY;
    private bool _anchorScrollRequested;
    private readonly DispatcherTimer _hideActions = new() { Interval = TimeSpan.FromMilliseconds(130) };
    private FrameworkElement? _hoveredRow;
    private Button[]? _hoverButtons;
    private readonly Windows.Foundation.Size[] _hoverSizeCache = new Windows.Foundation.Size[16];
    private CancellationTokenSource? _thumbnailLoadCts;

    public ChatDetailViewModel ViewModel { get; }

    public ChatDetailPage()
    {
        ViewModel = App.Services.GetRequiredService<ChatDetailViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        InitializeComponent();
        _ = new SolarWin.Controls.ListImagePrefetch(MessageList, ViewModel.Messages, App.Services.GetRequiredService<DysonFileImageLoader>());
        _hideActions.Tick += HideActions_OnTick;
        ViewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
        ViewModel.IncomingMessageScrollRequested += OnIncomingMessageScrollRequested;
        ViewModel.OlderMessagesInserting += OnOlderMessagesInserting;
        ViewModel.OlderMessagesLoaded += OnOlderMessagesLoaded;
        ViewModel.OpenImageRequested += OnOpenImageRequested;
        ViewModel.JumpToMessageRequested += OnJumpToMessageRequested;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ResetThumbnailLoads();

        if (e.Parameter is ChatMessageNavArgs msgNav)
        {
            // Jump-to-message path: skip LoadInitial (which would paint the newest page and
            // cover our work) and load a window centred on the target instead.
            ViewModel.Initialize(msgNav.RoomId, null);
            _ = ViewModel.LoadAroundMessageAsync(msgNav.MessageId);
        }
        else
        {
            if (e.Parameter is ChatRoomListItem item)
            {
                ViewModel.Initialize(item.Room);
            }
            else if (e.Parameter is Guid roomId)
            {
                ViewModel.Initialize(roomId, null);
            }

            if (ViewModel.LoadInitialCommand.CanExecute(null))
            {
                ViewModel.LoadInitialCommand.Execute(null);
            }
        }

        ViewModel.StartPolling();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        StopAndDisposeVoicePlayer();
        ViewModel.SetCallVideoPreviewVisible(false);
        CancelThumbnailLoads();
        ViewModel.StopPolling();
        ViewModel.CancelPendingLoads();
        ViewModel.Unhook();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        TryHookScrollViewer();
        if (!_windowActivationHooked)
        {
            _windowActivationHooked = true;
            App.Window.Activated += Window_OnActivated;
        }
    }

    private void Window_OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _windowWasInactive = true;
            return;
        }

        if (!_windowWasInactive)
        {
            return;
        }

        _windowWasInactive = false;
        _ = ViewModel.CompensateAfterResumeAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_windowActivationHooked)
        {
            _windowActivationHooked = false;
            App.Window.Activated -= Window_OnActivated;
        }

        _windowWasInactive = false;
        StopAndDisposeVoicePlayer();
        HideActions();
        _hideActions.Tick -= HideActions_OnTick;
        CancelAnchorRestore();
        CancelThumbnailLoads();
        ViewModel.SetCallVideoPreviewVisible(false);
        ViewModel.StopPolling();
        ViewModel.CancelPendingLoads();
        ViewModel.Unhook();
        ViewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
        ViewModel.IncomingMessageScrollRequested -= OnIncomingMessageScrollRequested;
        ViewModel.OlderMessagesInserting -= OnOlderMessagesInserting;
        ViewModel.OlderMessagesLoaded -= OnOlderMessagesLoaded;
        ViewModel.OpenImageRequested -= OnOpenImageRequested;
        if (_messageScrollViewer is not null)
        {
            _messageScrollViewer.ViewChanged -= MessageScrollViewer_OnViewChanged;
            _messageScrollViewer = null;
            _scrollHooked = false;
        }

        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ViewModel.JumpToMessageRequested -= OnJumpToMessageRequested;
    }

    private async void OnJumpToMessageRequested(object? sender, Guid messageId)
    {
        var item = ViewModel.Messages.FirstOrDefault(m => m.MessageId == messageId);
        if (item is null)
        {
            return;
        }

        item.IsHighlighted = true;

        DispatcherQueue.TryEnqueue(() =>
        {
            TryHookScrollViewer();
            MessageList.ScrollIntoView(item);
        });

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5));
        }
        catch
        {
            // ignore — page may have unloaded while we were waiting
        }

        item.IsHighlighted = false;
    }

    private void ReplyPreview_OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageItemViewModel item })
        {
            return;
        }

        var repliedId = item.Message.RepliedMessageId;
        if (repliedId is { } rid && rid != Guid.Empty)
        {
            _ = ViewModel.JumpToMessageAsync(rid);
        }

        e.Handled = true;
    }

    private void BackButton_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.StopPolling();
        ViewModel.CancelPendingLoads();
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
        else
        {
            Frame?.Navigate(typeof(ChatPage));
        }
    }

    private void EncryptionSettings_OnClick(object sender, RoutedEventArgs e)
    {
        Frame?.Navigate(typeof(ChatEncryptionPage), ViewModel);
    }

    private void SenderAvatar_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageItemViewModel item })
        {
            return;
        }

        var args = item.TryCreateSenderProfileArgs();
        if (args is null)
        {
            _toast.Warning("无法打开主页：缺少用户名");
            return;
        }

        Frame?.Navigate(typeof(UserProfilePage), args);
    }

    private void MessageBubble_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border
            {
                Tag: MessageItemViewModel item,
                ActualWidth: > 0,
                ActualHeight: > 0,
            } bubble
            || !item.ConsumeSendAnimation())
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(bubble);
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3(
            item.IsMine ? (float)bubble.ActualWidth : 0f,
            (float)bubble.ActualHeight,
            0f);

        // XAML owns Offset during scrolling and container recycling.
        Vector3KeyFrameAnimation scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, new Vector3(0.97f, 0.97f, 1f));
        scale.InsertKeyFrame(1f, Vector3.One);
        scale.Duration = TimeSpan.FromMilliseconds(125);

        ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0.75f);
        fade.InsertKeyFrame(1f, (float)item.BubbleOpacity);
        fade.Duration = TimeSpan.FromMilliseconds(110);

        visual.StartAnimation(nameof(visual.Scale), scale);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    private void DraftBox_OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Autocomplete keyboard navigation
        if (ViewModel.HasSuggestions)
        {
            if (e.Key == VirtualKey.Up)
            {
                if (ViewModel.MoveSuggestionSelection(-1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == VirtualKey.Down)
            {
                if (ViewModel.MoveSuggestionSelection(1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key is VirtualKey.Tab)
            {
                if (ViewModel.TryApplySelectedSuggestion())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == VirtualKey.Escape)
            {
                if (ViewModel.DismissSuggestions())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == VirtualKey.Enter)
            {
                // Enter applies suggestion when popup is open
                if (ViewModel.TryApplySelectedSuggestion())
                {
                    e.Handled = true;
                    return;
                }
            }
        }
        else if (e.Key == VirtualKey.Escape && ViewModel.IsBotPanelOpen)
        {
            ViewModel.DismissSuggestions();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            // Shift + Enter inserts a newline; plain Enter sends.
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            if (shift.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                return;
            }

            if (ViewModel.SendCommand.CanExecute(null))
            {
                ViewModel.SendCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void ThreadDraftBox_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SendThreadReplyCommand.CanExecute(null))
        {
            ViewModel.SendThreadReplyCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void MessageRow_OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid { Tag: MessageItemViewModel item } row
            || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;

        Border? bubble = null;
        var rowChildren = row.Children;
        for (var i = 0; i < rowChildren.Count; i++)
        {
            if (rowChildren[i] is Border candidate && ReferenceEquals(candidate.Tag, item))
            {
                bubble = candidate;
                break;
            }
        }

        if (bubble is null) return;
        HideActions();
        _hoveredRow = row;
        row.Unloaded += HoveredRow_OnUnloaded;
        row.DataContextChanged += HoveredRow_OnDataContextChanged;

        var buttons = EnsureHoverButtons();
        for (var i = 0; i < buttons.Length; i++)
        {
            buttons[i].Tag = item;
        }

        var copyVis = item.CopyActionVisibility;
        var threadVis = item.IsMine ? Visibility.Visible : item.ThreadButtonVisibility;
        var pinVis = item.OtherChromeVisibility;
        var mineVis = item.MineChromeVisibility;

        HoverCopy.Visibility = copyVis;
        HoverThread.IsEnabled = item.CanOpenThread;
        HoverThread.Visibility = threadVis;
        HoverPin.Visibility = pinVis;
        HoverEdit.Visibility = HoverDelete.Visibility = mineVis;
        var wasHidden = HoverActions.Visibility != Visibility.Visible;
        HoverActions.Visibility = Visibility.Visible;

        var mask = (copyVis == Visibility.Visible ? 1 : 0)
            | (threadVis == Visibility.Visible ? 2 : 0)
            | (pinVis == Visibility.Visible ? 4 : 0)
            | (mineVis == Visibility.Visible ? 8 : 0);
        var size = _hoverSizeCache[mask];
        if (size.Width <= 0 || size.Height <= 0)
        {
            HoverActions.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            size = HoverActions.DesiredSize;
            _hoverSizeCache[mask] = size;
        }

        var position = bubble.TransformToVisual(ActionLayer).TransformPoint(default);
        var x = item.IsMine ? position.X - size.Width - 4 : position.X + bubble.ActualWidth + 4;
        var y = position.Y + (bubble.ActualHeight - size.Height) / 2;
        var maxX = Math.Max(0, ActionLayer.ActualWidth - size.Width - 4);
        if (x < 0 || x > maxX)
        {
            // On narrow windows prefer a toolbar above the bubble over covering its text.
            x = item.IsMine ? position.X + bubble.ActualWidth - size.Width : position.X;
            y = position.Y >= size.Height ? position.Y - size.Height : position.Y + bubble.ActualHeight;
        }
        Canvas.SetLeft(HoverActions, Math.Clamp(x, 0, maxX));
        Canvas.SetTop(HoverActions, Math.Clamp(y, 0, Math.Max(0, ActionLayer.ActualHeight - size.Height)));
        if (wasHidden)
        {
            CompositionMotion.ScaleFadeIn(HoverActions, fromScale: 0.92f, durationMs: 100);
        }
    }

    private void StickerPanel_OnLoaded(object sender, RoutedEventArgs e)
        => CompositionMotion.SlideFadeIn(sender as UIElement, fromX: 0f, fromY: 24f, durationMs: 180);

    private void RightSidePanel_OnLoaded(object sender, RoutedEventArgs e)
        => CompositionMotion.SlideFadeIn(sender as UIElement, fromX: 28f, fromY: 0f, durationMs: 200);

    private void CallPanel_OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.SetCallVideoPreviewVisible(true);
        CompositionMotion.SlideFadeIn(sender as UIElement, fromX: 28f, fromY: 0f, durationMs: 200);
    }

    private void CallPanel_OnUnloaded(object sender, RoutedEventArgs e)
        => ViewModel.SetCallVideoPreviewVisible(false);

    private Button[] EnsureHoverButtons()
    {
        if (_hoverButtons is not null)
        {
            return _hoverButtons;
        }

        var panel = (StackPanel)HoverActions.Child;
        var list = new List<Button>(panel.Children.Count);
        for (var i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is Button button)
            {
                list.Add(button);
            }
        }

        _hoverButtons = list.ToArray();
        return _hoverButtons;
    }

    private void MessageRow_OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _hoveredRow)) _hideActions.Start();
    }

    private void HoverActions_OnPointerEntered(object sender, PointerRoutedEventArgs e) => _hideActions.Stop();
    private void HoverActions_OnPointerExited(object sender, PointerRoutedEventArgs e) => _hideActions.Start();
    private void HideActions_OnTick(object? sender, object e) => HideActions();
    private void HoveredRow_OnUnloaded(object sender, RoutedEventArgs e) => HideActions();
    private void HoveredRow_OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) => HideActions();
    private void HistoryHost_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Array.Clear(_hoverSizeCache);
        HideActions();
    }

    private void HideActions()
    {
        _hideActions.Stop();
        if (_hoveredRow is null) return;
        _hoveredRow.Unloaded -= HoveredRow_OnUnloaded;
        _hoveredRow.DataContextChanged -= HoveredRow_OnDataContextChanged;
        _hoveredRow = null;
        HoverActions.Visibility = Visibility.Collapsed;
        if (_hoverButtons is not null)
        {
            for (var i = 0; i < _hoverButtons.Length; i++)
            {
                _hoverButtons[i].Tag = null;
            }
        }
    }

    private void Bubble_OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || sender is not FrameworkElement { Tag: MessageItemViewModel item } bubble) return;
        var menu = new MenuFlyout();
        void Add(string label, RoutedEventHandler handler)
        {
            var action = new MenuFlyoutItem { Text = label, Tag = item };
            action.Click += handler;
            menu.Items.Add(action);
        }

        if (item.HasCopyableText) Add("复制", CopyMessage_OnClick);
        Add("回复", ReplyMessage_OnClick);
        if (item.CanOpenThread) Add("打开消息线程", ThreadMessage_OnClick);
        Add("点赞", ReactMessage_OnClick);
        Add("置顶", PinMessage_OnClick);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("AI 摘要（前后各 20 条）", AiSummaryMessage_OnClick);
        Add("AI 翻译（前后各 20 条）", AiTranslateMessage_OnClick);
        if (item.IsMine)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("编辑", EditMessage_OnClick);
            Add("删除", DeleteMessage_OnClick);
        }
        HideActions();
        if (args.TryGetPosition(bubble, out var point)) menu.ShowAt(bubble, point);
        else menu.ShowAt(bubble);
        args.Handled = true;
    }

    private const int AiContextRadius = 20;

    private void AiSummaryMessage_OnClick(object sender, RoutedEventArgs e)
        => QueueAiQuickAction(sender, AiQuickActionKind.Summary);

    private void AiTranslateMessage_OnClick(object sender, RoutedEventArgs e)
        => QueueAiQuickAction(sender, AiQuickActionKind.Translate);

    /// <summary>Queue the hovered message ± 20 as a local transcript for the AI page, then jump there.</summary>
    private void QueueAiQuickAction(object sender, AiQuickActionKind kind)
    {
        if (sender is not FrameworkElement { Tag: MessageItemViewModel item })
        {
            return;
        }

        var ai = App.Services.GetRequiredService<AiViewModel>();
        if (!ai.CanUseLocalChat)
        {
            _toast.Show(ai.LocalChatStatusText);
            return;
        }

        var index = ViewModel.Messages.IndexOf(item);
        if (index < 0)
        {
            return;
        }

        var from = Math.Max(0, index - AiContextRadius);
        var to = Math.Min(ViewModel.Messages.Count, index + AiContextRadius + 1);
        var selfId = App.Services.GetRequiredService<IAuthService>().CurrentAccount?.Id;
        var messages = new List<AiContextMessage>(to - from);
        for (var i = from; i < to; i++)
        {
            messages.Add(AiContextMessageFactory.FromMessage(ViewModel.Messages[i].Message, selfId));
        }

        ai.QueueQuickAction(new AiQuickActionRequest(kind, ViewModel.RoomTitle, messages, null));
        HideActions();
        NavigateToAiPage();
    }

    private void NavigateToAiPage()
    {
        if (FindShell() is { } shell)
        {
            shell.NavigateToAi();
            return;
        }

        Frame?.Navigate(typeof(AiPage));
    }

    private ShellPage? FindShell()
    {
        DependencyObject? node = this;
        while (node is not null)
        {
            if (node is ShellPage shell)
            {
                return shell;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    private void RetryMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.RetryMessageCommand.CanExecute(item))
            ViewModel.RetryMessageCommand.Execute(item);
    }

    private void CopyMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageItemViewModel item }
            || string.IsNullOrWhiteSpace(item.Content))
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(item.Content);
            Clipboard.SetContent(package);
            _toast.Success("已复制消息");
        }
        catch
        {
            _toast.Error("复制失败");
        }
    }

    private void ScrollToBottom_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.FollowingLatest = _followNewMessages = true;
        ScrollToBottomButton.Visibility = Visibility.Collapsed;
        OnScrollToBottomRequested(this, EventArgs.Empty);
    }

    private void BotCommand_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChatBotCommandItem item
            && ViewModel.ApplyBotCommandCommand.CanExecute(item))
        {
            ViewModel.ApplyBotCommandCommand.Execute(item);
            DraftBox.Focus(FocusState.Programmatic);
        }
    }

    private async void PickImage_OnClick(object sender, RoutedEventArgs e)
    {
        Windows.Storage.StorageFile? file;
        try
        {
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
            picker.FileTypeFilter.Add(".mp4");
            picker.FileTypeFilter.Add(".mov");
            picker.FileTypeFilter.Add(".mkv");
            picker.FileTypeFilter.Add(".webm");
            picker.FileTypeFilter.Add(".avi");
            picker.FileTypeFilter.Add(".m4v");

            file = await picker.PickSingleFileAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
            return;
        }

        if (file is null)
        {
            return;
        }

        try
        {
            var props = await file.GetBasicPropertiesAsync();
            await using var stream = await file.OpenStreamForReadAsync();
            var contentType = ResolveMediaContentType(file.Name, file.ContentType);
            await ViewModel.AttachLocalMediaAsync(stream, file.Name, contentType, (long)props.Size);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
        }
    }

    private static string ResolveMediaContentType(string fileName, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType)
            && !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return contentType;
        }

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".avi" => "video/x-msvideo",
            _ => "image/jpeg",
        };
    }

    private void AttachmentImage_OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageAttachmentViewModel att })
        {
            ViewModel.RequestOpenImage(att);
            e.Handled = true;
        }
    }

    private async void AttachmentVideo_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageAttachmentViewModel att } element
            || !att.IsVideo
            || !string.IsNullOrWhiteSpace(att.VideoThumbnailPath)
            || string.IsNullOrWhiteSpace(att.VideoSourceKey)
            || att.File.Size > 128L * 1024 * 1024)
        {
            return;
        }

        var pageToken = _thumbnailLoadCts?.Token ?? new CancellationToken(canceled: true);
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(pageToken);
        void CancelRequest(object sender, RoutedEventArgs args) => requestCancellation.Cancel();
        element.Unloaded += CancelRequest;
        try
        {
            var cache = App.Services.GetRequiredService<VideoMediaCache>();
            var thumbnailPath = await cache.GetThumbnailAsync(
                att.VideoSourceKey, att.Name, att.MimeType, 640, 360, requestCancellation.Token).ConfigureAwait(true);
            if (!requestCancellation.IsCancellationRequested
                && element.XamlRoot is not null
                && !string.IsNullOrWhiteSpace(thumbnailPath))
            {
                att.VideoThumbnailPath = thumbnailPath;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the page is left or a recycled container no longer needs the result.
        }
        catch
        {
            // The play button remains available even when this codec has no thumbnail decoder.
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

    private async void AttachmentVideo_OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageAttachmentViewModel att }
            && !string.IsNullOrWhiteSpace(att.VideoSourceKey))
        {
            e.Handled = true;
            try
            {
                var cache = App.Services.GetRequiredService<VideoMediaCache>();
                if (!await VideoPreviewHelper.ShowAsync(
                        XamlRoot, att.VideoSourceKey, att.Name, att.MimeType, cache).ConfigureAwait(true))
                {
                    _toast.Error("视频下载或解码失败");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _toast.Error("视频预览失败：" + ex.Message);
            }
        }
    }

    private void StickerGrid_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is StickerPickItem item
            && ViewModel.SendStickerCommand.CanExecute(item))
        {
            ViewModel.SendStickerCommand.Execute(item);
        }
    }

    private void ReplyMessage_OnClick(object sender, RoutedEventArgs e)
    {
        MessageItemViewModel? item = null;
        if (sender is FrameworkElement { Tag: MessageItemViewModel tagged })
        {
            item = tagged;
        }
        else if (sender is MenuFlyoutItem { Tag: MessageItemViewModel menuItem })
        {
            item = menuItem;
        }

        if (item is not null && ViewModel.ReplyToMessageCommand.CanExecute(item))
        {
            ViewModel.ReplyToMessageCommand.Execute(item);
            // Focus composer for typing the reply
            DraftBox?.Focus(FocusState.Programmatic);
        }
    }

    private void ThreadMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.OpenThreadCommand.CanExecute(item))
        {
            ViewModel.OpenThreadCommand.Execute(item);
        }
    }

    private void ReactMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.ReactToMessageCommand.CanExecute(item))
        {
            ViewModel.ReactToMessageCommand.Execute(item);
        }
    }

    private void PinMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.PinMessageCommand.CanExecute(item))
        {
            ViewModel.PinMessageCommand.Execute(item);
        }
    }

    private void EditMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.EditMessageCommand.CanExecute(item))
        {
            ViewModel.EditMessageCommand.Execute(item);
        }
    }

    private void DeleteMessage_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MessageItemViewModel item }
            && ViewModel.DeleteMessageCommand.CanExecute(item))
        {
            ViewModel.DeleteMessageCommand.Execute(item);
        }
    }

    private void Suggestion_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChatSuggestionItem item
            && ViewModel.ApplySuggestionCommand.CanExecute(item))
        {
            ViewModel.ApplySuggestionCommand.Execute(item);
            DraftBox.Focus(FocusState.Programmatic);
        }
    }

    private void KickMember_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatMemberItemViewModel item }
            && ViewModel.KickMemberCommand.CanExecute(item))
        {
            ViewModel.KickMemberCommand.Execute(item);
        }
    }

    private void TimeoutMember_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatMemberItemViewModel item }
            && ViewModel.TimeoutMemberCommand.CanExecute(item))
        {
            ViewModel.TimeoutMemberCommand.Execute(item);
        }
    }

    private void ClearTimeout_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatMemberItemViewModel item }
            && ViewModel.ClearTimeoutMemberCommand.CanExecute(item))
        {
            ViewModel.ClearTimeoutMemberCommand.Execute(item);
        }
    }

    private void VideoTile_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CallVideoTile tile
            && ViewModel.FocusVideoTileCommand.CanExecute(tile))
        {
            ViewModel.FocusVideoTileCommand.Execute(tile);
        }
    }

    private void MicDevice_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.ApplyMicDeviceCommand.CanExecute(null))
        {
            ViewModel.ApplyMicDeviceCommand.Execute(null);
        }
    }

    private void SpeakerDevice_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.ApplySpeakerDeviceCommand.CanExecute(null))
        {
            ViewModel.ApplySpeakerDeviceCommand.Execute(null);
        }
    }

    private void CameraDevice_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.ApplyCameraDeviceCommand.CanExecute(null))
        {
            ViewModel.ApplyCameraDeviceCommand.Execute(null);
        }
    }

    private void MuteCall_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CallParticipantItemViewModel item }
            && ViewModel.MuteInCallCommand.CanExecute(item))
        {
            ViewModel.MuteInCallCommand.Execute(item);
        }
    }

    private void UnmuteCall_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CallParticipantItemViewModel item }
            && ViewModel.UnmuteInCallCommand.CanExecute(item))
        {
            ViewModel.UnmuteInCallCommand.Execute(item);
        }
    }

    private void KickCall_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CallParticipantItemViewModel item }
            && ViewModel.KickFromCallCommand.CanExecute(item))
        {
            ViewModel.KickFromCallCommand.Execute(item);
        }
    }

    private async void OnOpenImageRequested(object? sender, MessageAttachmentViewModel attachment)
    {
        var loader = App.Services.GetRequiredService<DysonFileImageLoader>();
        var key = attachment.ImageSourceKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            ViewModel.ErrorMessage = "无法加载图片。";
            return;
        }

        try
        {
            // Lightbox uses legacy BitmapImage path; single-dialog gate in ImagePreviewHelper.
            await ImagePreviewHelper.ShowAsync(
                XamlRoot,
                imageUrl: key,
                title: string.IsNullOrWhiteSpace(attachment.Name) ? "图片预览" : attachment.Name,
                fullResUrl: key,
                imageLoader: loader).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("图片预览失败：" + ex.Message);
        }
    }

    private void TryHookScrollViewer()
    {
        if (_scrollHooked)
        {
            return;
        }

        _messageScrollViewer = FindScrollViewer(MessageList);
        if (_messageScrollViewer is null)
        {
            return;
        }

        _messageScrollViewer.ViewChanged += MessageScrollViewer_OnViewChanged;
        _scrollHooked = true;
    }

    private void MessageScrollViewer_OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_messageScrollViewer is null)
        {
            return;
        }

        if (_hoveredRow is not null) HideActions();
        var distanceFromBottom =
            _messageScrollViewer.ScrollableHeight - _messageScrollViewer.VerticalOffset;
        ViewModel.FollowingLatest = _followNewMessages = distanceFromBottom <= 72 && !ViewModel.HasDetachedNewer;
        if (e.IsIntermediate) return;

        // Top → load older history.
        if (_historyAnchor is null && distanceFromBottom > 72 && _messageScrollViewer.VerticalOffset <= 48
            && ViewModel.LoadMoreCommand.CanExecute(null))
        {
            ViewModel.LoadMoreCommand.Execute(null);
        }

        // Bottom → Phase 5 rehydrate detached newer tail from L2.
        ScrollToBottomButton.Visibility = !_followNewMessages
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (distanceFromBottom <= 72 && ViewModel.HasDetachedNewer)
        {
            ViewModel.NotifyNearBottom();
        }
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
        => QueueBottomScroll(force: true);

    private void OnIncomingMessageScrollRequested(object? sender, EventArgs e)
        => QueueBottomScroll(force: false);

    private void QueueBottomScroll(bool force)
    {
        if (!force && (!_followNewMessages || ViewModel.HasDetachedNewer)) return;
        _forceBottomScroll |= force;
        if (_bottomScrollQueued) return;

        // Collapse a burst into one request for the latest row. Recheck follow mode in
        // case the reader started scrolling up while the dispatcher was busy.
        _bottomScrollQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _bottomScrollQueued = false;
            var forced = _forceBottomScroll;
            _forceBottomScroll = false;
            if (!IsLoaded || (!forced && (!_followNewMessages || ViewModel.HasDetachedNewer))) return;
            TryHookScrollViewer();

            // Phase 5: restore trimmed newest side from SQLite before scrolling.
            if (ViewModel.HasDetachedNewer)
            {
                ViewModel.NotifyNearBottom();
            }

            if (ViewModel.Messages.Count == 0)
            {
                return;
            }

            ViewModel.FollowingLatest = _followNewMessages = true;
            MessageList.ScrollIntoView(ViewModel.Messages[^1]);
        });
    }

    private void OnOlderMessagesInserting(object? sender, EventArgs e)
    {
        CancelAnchorRestore();
        if (_messageScrollViewer is null) return;
        var first = (MessageList.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? 0;
        for (var i = Math.Max(0, first); i < ViewModel.Messages.Count; i++)
        {
            if (MessageList.ContainerFromIndex(i) is not FrameworkElement container) continue;
            var y = container.TransformToVisual(_messageScrollViewer).TransformPoint(new Windows.Foundation.Point()).Y;
            if (y + container.ActualHeight <= 0) continue;
            _historyAnchor = ViewModel.Messages[i];
            _historyAnchorY = y;
            break;
        }
    }

    private void OnOlderMessagesLoaded(object? sender, EventArgs e)
    {
        // KeepItemsInView normally retains the row. Correct only the residual offset
        // after WinUI has measured it, without forcing a second synchronous layout.
        if (_historyAnchor is null || _messageScrollViewer is null) return;
        MessageList.LayoutUpdated += RestoreAnchorAfterLayout;
        MessageList.InvalidateArrange();
    }

    private void CancelAnchorRestore()
    {
        MessageList.LayoutUpdated -= RestoreAnchorAfterLayout;
        _historyAnchor = null;
        _anchorScrollRequested = false;
    }

    private void RestoreAnchorAfterLayout(object? sender, object e)
    {
        var anchor = _historyAnchor;
        var scroll = _messageScrollViewer;
        if (anchor is null || scroll is null || !IsLoaded || !ViewModel.Messages.Contains(anchor))
        {
            CancelAnchorRestore();
            return;
        }

        if (MessageList.ContainerFromItem(anchor) is not FrameworkElement container)
        {
            if (!_anchorScrollRequested)
            {
                _anchorScrollRequested = true;
                MessageList.ScrollIntoView(anchor);
                return;
            }
            CancelAnchorRestore();
            return;
        }

        var y = container.TransformToVisual(scroll).TransformPoint(default).Y;
        var delta = y - _historyAnchorY;
        CancelAnchorRestore();
        if (Math.Abs(delta) > 0.5) scroll.ChangeView(null, scroll.VerticalOffset + delta, null, true);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv)
        {
            return sv;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var result = FindScrollViewer(child);
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }
}
