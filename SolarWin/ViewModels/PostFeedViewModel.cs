using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// Filtered post list: tag / category / collection / publisher.
/// The navigation entry owns a short-lived window of rows. Leaving cancels requests;
/// returning to the same entry can reuse its rows without retaining the page or images.
/// </summary>
public partial class PostFeedViewModel : ObservableObject
{
    private const int PageSize = 20;
    private const int MaxFeedItems = 120;

    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly AuthSessionGate _session;
    private readonly IAuthService _auth;
    private readonly IPostTranslationService _translator;
    private readonly IStickerResolverService _stickerResolver;
    private long _version;
    private sealed record SavedWindow(long Version, Guid? Account, PostFeedWindow Window);
    private static readonly ConditionalWeakTable<PostFeedNavArgs, SavedWindow> History = new();
    private PostFeedWindow _window = new();
    internal PostFeedAnchor Anchor { get => _window.Anchor; set => _window.Anchor = value; }

    /// <summary>One CTS per page session; cancelled in <see cref="Cleanup"/>.</summary>
    private CancellationTokenSource? _sessionCts;

    private PostFeedNavArgs? _args;
    private int _offset;
    private bool _hasMore = true;

    public PostFeedViewModel(
        ISolarApiClient api,
        IToastService toast,
        DysonFileImageLoader imageLoader,
        AuthSessionGate session,
        IAuthService auth,
        IPostTranslationService translator,
        IStickerResolverService stickerResolver)
    {
        _api = api;
        _toast = toast;
        _imageLoader = imageLoader;
        _session = session;
        _auth = auth;
        _translator = translator;
        _stickerResolver = stickerResolver;
    }

    public RangeObservableCollection<PostItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial string Title { get; set; } = "帖子流";

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    [NotifyPropertyChangedFor(nameof(LoadMoreVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    [NotifyPropertyChangedFor(nameof(ShowToolbarBusy))]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    [NotifyPropertyChangedFor(nameof(EndOfFeedVisibility))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadMoreVisibility))]
    [NotifyPropertyChangedFor(nameof(EndOfFeedVisibility))]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSubscribed { get; set; }

    [ObservableProperty]
    public partial string SubscribeButtonText { get; set; } = "订阅";

    [ObservableProperty]
    public partial bool CanSubscribe { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsEmpty => !IsBusy && !HasError && Items.Count == 0;

    public bool ShowFullPageLoading => IsBusy && Items.Count == 0;

    public bool ShowFullPageError => !IsBusy && HasError && Items.Count == 0;

    public bool ShowInlineError => !IsBusy && HasError && Items.Count > 0;

    public bool ShowToolbarBusy => IsBusy && Items.Count > 0;

    public bool CanRefresh => !IsBusy;

    public Visibility EmptyVisibility => IsEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreVisibility => _hasMore && !IsBusy && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EndOfFeedVisibility => !_hasMore && !IsBusy && !IsLoadingMore && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public event EventHandler<PostItemViewModel>? OpenPost;

    public void Initialize(PostFeedNavArgs? args)
    {
        BeginSession();
        _args = args;
        IsBusy = IsLoadingMore = false;
        ErrorMessage = null;
        if (args is null || string.IsNullOrWhiteSpace(args.Key))
        {
            ErrorMessage = "缺少筛选条件";
            return;
        }

        Title = args.Title is { Length: > 0 } t
            ? t
            : args.Kind switch
            {
                PostFeedKind.Tag => $"标签 · {args.Key}",
                PostFeedKind.Category => $"分类 · {args.Key}",
                PostFeedKind.Collection => $"合集 · {args.Key}",
                PostFeedKind.Publisher => $"发布者 · {args.Key}",
                _ => args.Key,
            };

        Subtitle = args.Kind switch
        {
            PostFeedKind.Tag => $"tag:{args.Key}",
            PostFeedKind.Category => $"category:{args.Key}",
            PostFeedKind.Collection => $"{args.PublisherName}/{args.Key}",
            PostFeedKind.Publisher => $"@{args.Key}",
            _ => args.Key,
        };

        CanSubscribe = args.Kind is PostFeedKind.Tag or PostFeedKind.Category or PostFeedKind.Collection
            or PostFeedKind.Publisher;
        if (History.TryGetValue(args, out var saved) && saved.Version == _version &&
            saved.Account == _auth.CurrentAccount?.Id && !_session.IsTransitioning &&
            Environment.TickCount64 - saved.Window.LoadedAt < 5 * 60_000)
        {
            _window = saved.Window;
            Items.ReplaceAll(_window.Rows);
            _window.NotifyClearOrReplace();
            RefreshAiAvailability();
            _offset = _window.Offset;
            _hasMore = _window.HasMore;
            IsSubscribed = _window.Subscribed;
            SubscribeButtonText = IsSubscribed ? "已订阅" : "订阅";
            StatusText = Items.Count > 0 ? $"{Items.Count} 条" : string.Empty;
            NotifyFeedState();
            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, _window.Rows, SessionToken);
            return;
        }
        _window = new();
        _offset = 0;
        _hasMore = true;
        if (Items.Count > 0)
        {
            Items.Clear();
            _window.NotifyClearOrReplace();
        }

        _ = LoadAsync();
    }

    public void Cleanup()
    {
        if (_sessionCts is null) return;
        if (_args is not null && _window.LoadedAt != 0 && _version == _session.Version
            && !_session.IsTransitioning && !_sessionCts.IsCancellationRequested)
        {
            _window.Subscribed = IsSubscribed;
            History.AddOrUpdate(_args, new SavedWindow(_version, _auth.CurrentAccount?.Id, _window));
        }
        CancelSession();
        _args = null;
        IsBusy = IsLoadingMore = false;
    }

    private void BeginSession()
    {
        CancelSession();
        _version = _session.Version;
        _sessionCts = _session.LinkCancellation(_version, CancellationToken.None);
    }

    private void CancelSession()
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private CancellationToken SessionToken
        => _sessionCts?.Token ?? new CancellationToken(true);

    private void CommitPage(int nextOffset, bool more, bool initial)
    {
        _window.Rows = Items.ToArray();
        _window.Offset = _offset = nextOffset;
        _window.HasMore = _hasMore = more;
        if (initial) _window.LoadedAt = Environment.TickCount64;
        StatusText = Items.Count > 0 ? $"{Items.Count} 条" : string.Empty;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        if (IsBusy || IsLoadingMore) return;
        if (_args is null)
        {
            return;
        }

        var ct = SessionToken;
        var fetchStartMutationVersion = _window.MutationVersion;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            NotifyFeedState();
            ct.ThrowIfCancellationRequested();

            var (list, more) = await FetchPageAsync(0, ct);
            ct.ThrowIfCancellationRequested();
            var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
                list,
                existingIds: null,
                maxCount: MaxFeedItems,
                topLevelOnly: true,
                requireNonEmptyId: true,
                takeTailWhenOverMax: true,
                priority: WorkPriority.High,
                cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            await _window.RefreshAsync(Items, prepared, ct, fetchStartMutationVersion);
            ct.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(_version);
            CommitPage(list.Count, more, initial: true);
            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, _window.Rows, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ErrorMessage = ex.ApiMessage ?? ex.Message;
            if (Items.Count == 0)
            {
                StatusText = "加载失败";
            }

            _toast.Error(ErrorMessage);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ErrorMessage = ex.Message;
            if (Items.Count == 0)
            {
                StatusText = "加载失败";
            }

            _toast.Error(ErrorMessage);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsBusy = false;
                NotifyFeedState();
            }
        }
    }

    public void RefreshAiAvailability()
    {
        var configured = _translator.IsConfigured;
        for (var i = 0; i < Items.Count; i++)
        {
            Items[i].RefreshAiAvailability(configured);
        }
    }

    public async Task ToggleTranslateAsync(PostItemViewModel? item, bool forceRefresh = false)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await item.TranslateOrToggleAsync(_translator, forceRefresh, SessionToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!SessionToken.IsCancellationRequested)
            {
                _toast.Error($"翻译失败：{ex.Message}");
            }
        }
    }

    public async Task ToggleLikeAsync(PostItemViewModel? item)
    {
        if (item is null || item.IsInteractionBusy || item.Id == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            ct.ThrowIfCancellationRequested();
            item.IsInteractionBusy = true;
            var reaction = await _api.ReactToPostAsync(
                item.Id,
                new PostReactionRequest
                {
                    Symbol = PostItemViewModel.DefaultLikeSymbol,
                    Attitude = (int)PostReactionAttitude.Positive,
                },
                ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();

            if (reaction is null)
            {
                item.IsLiked = false;
                item.Upvotes = Math.Max(0, item.Upvotes - 1);
            }
            else
            {
                item.IsLiked = true;
                item.Upvotes++;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"点赞失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex)
        {
            _toast.Error($"点赞失败：{ex.Message}");
        }
        finally
        {
            item.IsInteractionBusy = false;
        }
    }

    public async Task ToggleBookmarkAsync(PostItemViewModel? item)
    {
        if (item is null || item.IsInteractionBusy || item.Id == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            ct.ThrowIfCancellationRequested();
            item.IsInteractionBusy = true;
            if (item.IsBookmarked)
            {
                await _api.UnbookmarkPostAsync(item.Id, ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                item.IsBookmarked = false;
                _toast.Success("已取消收藏");
            }
            else
            {
                await _api.BookmarkPostAsync(item.Id, ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                item.IsBookmarked = true;
                _toast.Success("已收藏");
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"收藏失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex)
        {
            _toast.Error($"收藏失败：{ex.Message}");
        }
        finally
        {
            item.IsInteractionBusy = false;
        }
    }

    private void NotifyFeedState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(LoadMoreVisibility));
        OnPropertyChanged(nameof(EndOfFeedVisibility));
        OnPropertyChanged(nameof(ShowFullPageLoading));
        OnPropertyChanged(nameof(ShowFullPageError));
        OnPropertyChanged(nameof(ShowInlineError));
        OnPropertyChanged(nameof(ShowToolbarBusy));
        OnPropertyChanged(nameof(CanRefresh));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreAsync()
    {
        if (_args is null || IsLoadingMore || IsBusy || !_hasMore)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            IsLoadingMore = true;
            var (list, more) = await FetchPageAsync(_offset, ct);
            ct.ThrowIfCancellationRequested();
            var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
                list,
                existingIds: Items.Select(static row => row.Id).ToHashSet(),
                maxCount: MaxFeedItems,
                topLevelOnly: true,
                requireNonEmptyId: true,
                takeTailWhenOverMax: false,
                priority: WorkPriority.Normal,
                cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            var added = MaterializeFeedItems(prepared).ToList();
            await Items.AppendWindowAsync(added, MaxFeedItems, ct);
            _window.BumpMutationVersion();
            ct.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(_version);
            CommitPage(_offset + list.Count, more, initial: false);
            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, added, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error(ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoadingMore = false;
                NotifyFeedState();
            }
        }
    }

    [RelayCommand]
    private void OpenItem(PostItemViewModel? item)
    {
        if (item is not null)
        {
            OpenPost?.Invoke(this, item);
        }
    }

    private IEnumerable<PostItemViewModel> MaterializeFeedItems(IReadOnlyList<PreparedPostData> prepared)
    {
        for (var i = 0; i < prepared.Count; i++)
        {
            yield return new PostItemViewModel(prepared[i], _imageLoader);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleSubscribeAsync()
    {
        if (_args is null || !CanSubscribe)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            if (IsSubscribed)
            {
                await UnsubscribeCurrentAsync(ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                IsSubscribed = false;
                SubscribeButtonText = "订阅";
                _toast.Success("已取消订阅");
            }
            else
            {
                await SubscribeCurrentAsync(ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                IsSubscribed = true;
                SubscribeButtonText = "已订阅";
                _toast.Success("已订阅");
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error(ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error(ex.Message);
            }
        }
    }

    private async Task<(List<SnPost> Rows, bool More)> FetchPageAsync(int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var args = _args!;
        var rows = args.Kind switch
        {
            PostFeedKind.Collection when string.IsNullOrWhiteSpace(args.PublisherName)
                => throw new SolarApiException("合集流需要 publisher name。"),
            PostFeedKind.Collection => await _api.GetCollectionPostsAsync(args.PublisherName!, args.Key, token),
            PostFeedKind.Tag => await _api.GetPostsAsync(offset, PageSize, token, tag: args.Key),
            PostFeedKind.Category => await _api.GetPostsAsync(offset, PageSize, token, category: args.Key),
            PostFeedKind.Publisher => await _api.GetPostsAsync(offset, PageSize, token, pub: args.Key),
            _ => new List<SnPost>(),
        };
        token.ThrowIfCancellationRequested();
        _session.ThrowIfChanged(_version);
        return (rows, args.Kind != PostFeedKind.Collection && rows.Count >= PageSize);
    }

    private Task SubscribeCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var args = _args!;
        return args.Kind switch
        {
            PostFeedKind.Tag => _api.SubscribeTagAsync(args.Key, cancellationToken),
            PostFeedKind.Category => _api.SubscribeCategoryAsync(args.Key, cancellationToken),
            PostFeedKind.Collection => _api.SubscribeCollectionAsync(args.PublisherName!, args.Key, cancellationToken),
            PostFeedKind.Publisher => _api.SubscribePublisherAsync(args.Key, cancellationToken),
            _ => Task.CompletedTask,
        };
    }

    private Task UnsubscribeCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var args = _args!;
        return args.Kind switch
        {
            PostFeedKind.Tag => _api.UnsubscribeTagAsync(args.Key, cancellationToken),
            PostFeedKind.Category => _api.UnsubscribeCategoryAsync(args.Key, cancellationToken),
            PostFeedKind.Collection => _api.UnsubscribeCollectionAsync(args.PublisherName!, args.Key, cancellationToken),
            PostFeedKind.Publisher => _api.UnsubscribePublisherAsync(args.Key, cancellationToken),
            _ => Task.CompletedTask,
        };
    }
}
