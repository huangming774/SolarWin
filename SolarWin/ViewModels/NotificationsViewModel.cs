using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class NotificationsViewModel : ObservableObject
{
    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly MainViewModel _main;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly NavigationRefresh _refresh = new(TimeSpan.FromSeconds(30));
    private int _lastBadge;

    internal bool NeedsRefresh => _refresh.IsDue || _main.UnreadNotificationCount != _lastBadge;

    public NotificationsViewModel(
        ISolarApiClient api,
        IToastService toast,
        MainViewModel main,
        DysonFileImageLoader imageLoader)
    {
        _api = api;
        _toast = toast;
        _main = main;
        _imageLoader = imageLoader;
    }

    public ObservableCollection<NotificationItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsEmpty => !IsBusy && !HasError && Items.Count == 0;

    public bool ShowFullPageLoading => IsBusy && Items.Count == 0;

    public bool ShowFullPageError => !IsBusy && HasError && Items.Count == 0;

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            ErrorMessage = null;

            var list = await _api.GetNotificationsAsync(offset: 0, take: 20).ConfigureAwait(true);
            var ordered = list.OrderByDescending(x => x.CreatedAt)
                .Select(n => new NotificationItemViewModel(n, _imageLoader)).ToList();
            ListReconciliation.Apply(Items, ordered, item => item.Id, (old, next) =>
                old.Title == next.Title && old.Subtitle == next.Subtitle && old.Content == next.Content
                && old.IsUnread == next.IsUnread && old.TimeText == next.TimeText && old.Topic == next.Topic
                && old.AvatarUrl == next.AvatarUrl && old.Initials == next.Initials);

            UnreadCount = Items.Count(i => i.IsUnread);
            StatusText = $"共 {Items.Count} 条 · 未读 {UnreadCount}";
            OnPropertyChanged(nameof(ShowFullPageLoading));
            await _main.RefreshNotificationBadgeAsync().ConfigureAwait(true);
            _lastBadge = _main.UnreadNotificationCount;
            _refresh.MarkLoaded();
        }
        catch (OperationCanceledException) { }
        catch (SolarApiException ex)
        {
            ErrorMessage = ex.Message;
            StatusText = Items.Count == 0 ? "加载失败" : "刷新失败，正在显示上次的通知";
            _toast.Error("通知加载失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            await _api.MarkAllNotificationsReadAsync().ConfigureAwait(true);

            foreach (var item in Items)
            {
                item.MarkReadLocal();
            }

            UnreadCount = 0;
            StatusText = $"共 {Items.Count} 条 · 未读 0";
            await _main.RefreshNotificationBadgeAsync().ConfigureAwait(true);
            _lastBadge = _main.UnreadNotificationCount;
            _toast.Success("已全部标为已读");
        }
        catch (OperationCanceledException) { }
        catch (SolarApiException ex)
        {
            ErrorMessage = ex.Message;
            _toast.Error("标记已读失败");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
