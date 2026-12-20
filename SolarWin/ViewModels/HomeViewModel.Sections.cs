using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class HomeViewModel
{
    private const int HomePageSize = 20;
    private int _publicRealmOffset;
    private int _ticketOffset;
    private Guid? _openedTicketId;

    [ObservableProperty] public partial bool HasMorePublicRealms { get; set; }
    [ObservableProperty] public partial bool HasMoreTickets { get; set; }
    [ObservableProperty] public partial string TicketDetailTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string TicketReplyText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CanReplyToTicket { get; set; }
    public ObservableCollection<SocialListItemViewModel> TicketMessages { get; } = [];

    private async Task AppendPublicRealmsAsync(bool replace = false)
    {
        var session = _authSession.Version;
        var offset = replace ? 0 : _publicRealmOffset;
        var cacheKey = replace ? HomeCacheKey(HomeCacheKeys.PublicRealms) : null;
        var pageTask = StartFetch(() => _api.GetPublicRealmsAsync(offset: offset, take: HomePageSize));
        if (replace && PublicRealms.Count == 0)
        {
            await TryApplyCachedAsync<List<SnRealm>>(cacheKey, session, pageTask, cached =>
            {
                if (PublicRealms.Count == 0) PublicRealms.ReplaceAll(cached.Select(MapPublicRealm).ToArray());
            });
        }

        var page = await pageTask;
        _authSession.ThrowIfChanged(session);

        var existing = replace ? new HashSet<string>() : PublicRealms.Select(item => item.Id).ToHashSet();
        var items = page.Where(realm => existing.Add(realm.Id.ToString("D")))
            .Select(MapPublicRealm)
            .ToArray();
        if (replace)
        {
            PublicRealms.ReplaceAll(items);
            SaveCached(cacheKey, page);
        }
        else
            PublicRealms.AddRange(items);
        _publicRealmOffset = offset + page.Count;
        HasMorePublicRealms = page.Count == HomePageSize && items.Length > 0;
    }

    private static SocialListItemViewModel MapPublicRealm(SnRealm realm)
        => new(realm.Id.ToString("D"), realm.Name ?? realm.Slug ?? "领域",
            realm.Description ?? realm.Slug ?? string.Empty, $"Boost Lv{realm.BoostLevel}", realm) { Slug = realm.Slug };

    [RelayCommand]
    private Task LoadMorePublicRealmsAsync() => RunHomeActionAsync(async () =>
    {
        if (HasMorePublicRealms) await AppendPublicRealmsAsync();
    });

    private async Task LoadRealmPreviewAsync(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        await RunHomeActionAsync(async () =>
        {
            SelectedRealmSlug = slug;
            SelectedRealmMembers.Clear();
            SelectedRealmPermissions.Clear();
            await FillListAsync(3, () => _api.GetRealmMembersAsync(slug), SelectedRealmMembers,
                member => new SocialListItemViewModel(member.AccountId.ToString("D"),
                    member.Nick ?? member.Account?.Nick ?? member.Account?.Name ?? member.AccountId.ToString("D"),
                    member.Account?.Name ?? string.Empty, member.Role.ToString(), member));
            await FillListAsync(3, () => _api.GetRealmRolePermissionsAsync(slug), SelectedRealmPermissions,
                permission => new SocialListItemViewModel(permission.Id.ToString("D"), $"角色等级 {permission.RoleLevel}",
                    string.Join(" · ", new (bool Enabled, string Label)[]
                    {
                        (permission.CanChat, "聊天"), (permission.CanPost, "发帖"),
                        (permission.CanComment, "评论"), (permission.CanUploadMedia, "上传媒体"),
                        (permission.CanModeratePosts, "管理帖子"), (permission.CanModerateChat, "管理聊天"),
                        (permission.CanManageMembers, "管理成员"), (permission.CanManageRealm, "管理领域"),
                    }.Where(flag => flag.Enabled).Select(flag => flag.Label)), payload: permission));
        });
    }

    private async Task<string?> ResolveInviteSlugAsync(SocialListItemViewModel? item)
    {
        if (item is null) return null;
        if (!string.IsNullOrWhiteSpace(item.Slug)) return item.Slug;
        if (item.Payload is SnRealmMember { RealmId: var id } && id != Guid.Empty)
        {
            var known = MyRealms.Concat(PublicRealms).FirstOrDefault(realm =>
                realm.Payload is SnRealm candidate && candidate.Id == id && !string.IsNullOrWhiteSpace(candidate.Slug));
            if (known is not null) return known.Slug;

            try
            {
                var realm = await _api.GetRealmAsync(id.ToString("D"));
                if (realm.Id == id && !string.IsNullOrWhiteSpace(realm.Slug)) return realm.Slug;
            }
            catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest)
            {
            }
        }
        _toast.Warning("邀请缺少领域标识，暂时无法处理。请刷新邀请后重试。");
        return null;
    }

    private async Task AppendTicketsAsync(bool replace = false)
    {
        var session = _authSession.Version;
        var offset = replace ? 0 : _ticketOffset;
        var cacheKey = replace ? HomeCacheKey(HomeCacheKeys.Tickets) : null;
        var pageTask = StartFetch(() => _api.GetMyTicketsAsync(offset: offset, take: HomePageSize));
        if (replace && Tickets.Count == 0)
        {
            await TryApplyCachedAsync<List<SnTicket>>(cacheKey, session, pageTask, cached =>
            {
                if (Tickets.Count == 0) Tickets.ReplaceAll(cached.Select(MapTicket).ToArray());
            });
        }

        var page = await pageTask;
        _authSession.ThrowIfChanged(session);

        var existing = replace ? new HashSet<string>() : Tickets.Select(item => item.Id).ToHashSet();
        var items = page.Where(ticket => existing.Add(ticket.Id.ToString("D")))
            .Select(MapTicket)
            .ToArray();
        if (replace)
        {
            Tickets.ReplaceAll(items);
            SaveCached(cacheKey, page);
        }
        else
            Tickets.AddRange(items);
        _ticketOffset = offset + page.Count;
        HasMoreTickets = page.Count == HomePageSize && items.Length > 0;
    }

    private static SocialListItemViewModel MapTicket(SnTicket ticket)
        => new(ticket.Id.ToString("D"), ticket.Title ?? "工单",
            $"{ticket.Type} · {ticket.Priority}", ticket.Status.ToString(), ticket);

    [RelayCommand]
    private Task LoadMoreTicketsAsync() => RunHomeActionAsync(async () =>
    {
        if (HasMoreTickets) await AppendTicketsAsync();
    });

    [RelayCommand]
    private Task OpenTicketAsync(SocialListItemViewModel? item) => RunHomeActionAsync(async () =>
    {
        if (item?.Payload is not SnTicket ticket) return;
        _openedTicketId = null;
        CanReplyToTicket = false;
        TicketDetailTitle = "正在加载工单…";
        TicketMessages.Clear();
        TicketReplyText = string.Empty;
        try
        {
            var detail = await _api.GetTicketAsync(ticket.Id);
            if (detail.Id != ticket.Id) throw new SolarApiException("返回的工单与所选工单不一致。");
            TicketDetailTitle = detail.Title ?? item.Title;
            foreach (var message in detail.Messages ?? []) AddTicketMessage(message);
            _openedTicketId = detail.Id;
            CanReplyToTicket = detail.Status is not (TicketStatus.Closed or TicketStatus.Cancelled);
        }
        finally
        {
            if (_openedTicketId is null) TicketDetailTitle = "工单详情暂不可用";
        }
    });

    [RelayCommand]
    private Task ReplyToTicketAsync() => RunHomeActionAsync(async () =>
    {
        if (!CanReplyToTicket || _openedTicketId is not { } ticketId) return;
        var content = TicketReplyText.Trim();
        if (content.Length == 0) return;
        var message = await _api.AddTicketMessageAsync(ticketId, new AddTicketMessageRequest { Content = content });
        if (message is not null) AddTicketMessage(message);
        if (TicketReplyText.Trim() == content) TicketReplyText = string.Empty;
        _toast.Success("已发送回复");
    });

    private void AddTicketMessage(SnTicketMessage message) =>
        TicketMessages.Add(new SocialListItemViewModel(message.Id.ToString("D"),
            message.Sender?.Nick ?? message.Sender?.Name ?? "回复", message.Content ?? string.Empty,
            message.CreatedAt?.ToLocalTime().ToString("g") ?? string.Empty, message));

    private Task ReloadSectionAfterActionAsync(int sectionIndex) =>
        RunHomeActionAsync(() => LoadSectionCoreAsync(sectionIndex));

    private async Task RunHomeActionAsync(Func<Task> action)
    {
        var accountId = _authService.CurrentAccount?.Id;
        await _loadGate.WaitAsync();
        try
        {
            if (accountId == _authService.CurrentAccount?.Id)
                await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _toast.Error(ex.Message);
        }
        finally { _loadGate.Release(); }
    }
}
