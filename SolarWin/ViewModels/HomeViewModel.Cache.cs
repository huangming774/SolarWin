using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

/// <summary>
/// Disk snapshots for the Home hub: show the last known data instantly on cold start,
/// then replace it with the network result (stale-while-revalidate).
/// </summary>
public partial class HomeViewModel
{
    private readonly int[] _sectionLiveEpoch = new int[7];
    private readonly bool[] _sectionHasLiveData = new bool[7];
    private long _cacheSessionVersion = -1;

    private void EnsureCacheSession(long session)
    {
        if (_cacheSessionVersion == session)
        {
            return;
        }

        _cacheSessionVersion = session;
        Array.Clear(_sectionHasLiveData);
        for (var i = 0; i < _sectionLiveEpoch.Length; i++)
        {
            Interlocked.Increment(ref _sectionLiveEpoch[i]);
        }
    }

    private void MarkSectionLiveStarted(int sectionIndex)
    {
        if ((uint)sectionIndex < (uint)_sectionLiveEpoch.Length)
        {
            Interlocked.Increment(ref _sectionLiveEpoch[sectionIndex]);
        }
    }

    private void MarkSectionLiveArrived(int sectionIndex)
    {
        if ((uint)sectionIndex < (uint)_sectionLiveEpoch.Length)
        {
            _sectionHasLiveData[sectionIndex] = true;
            Interlocked.Increment(ref _sectionLiveEpoch[sectionIndex]);
        }
    }

    private bool HasLiveSectionData(int sectionIndex)
        => (uint)sectionIndex < (uint)_sectionHasLiveData.Length && _sectionHasLiveData[sectionIndex];

    private string? HomeCacheKey(string name)
        => _authService.CurrentAccount?.Id is { } accountId ? HomeCacheKeys.For(accountId, name) : null;

    /// <summary>
    /// Reads a snapshot off the UI thread and applies it only while the network request has not
    /// succeeded yet, no fresh live data has arrived for the section, and the auth session is unchanged.
    /// </summary>
    private async Task TryApplyCachedAsync<T>(
        string? key,
        long session,
        Task pending,
        Action<T> apply,
        int? sectionIndex = null)
    {
        if (key is null) return;
        EnsureCacheSession(session);
        if (sectionIndex is { } idx && HasLiveSectionData(idx))
        {
            return;
        }

        var expectedEpoch = sectionIndex is { } s && (uint)s < (uint)_sectionLiveEpoch.Length
            ? Volatile.Read(ref _sectionLiveEpoch[s])
            : 0;

        try
        {
            var (found, cached) = await OfflineCache.TryGetJsonAsync<T>(key).ConfigureAwait(true);
            if (!found || cached is null || pending.IsCompletedSuccessfully
                || session != _authSession.Version || _authSession.IsTransitioning)
            {
                return;
            }

            if (sectionIndex is { } sec && (uint)sec < (uint)_sectionLiveEpoch.Length
                && (_sectionHasLiveData[sec] || Volatile.Read(ref _sectionLiveEpoch[sec]) != expectedEpoch))
            {
                return;
            }

            apply(cached);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A corrupt or incompatible snapshot must never block the live request.
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private static void SaveCached<T>(string? key, T value)
    {
        if (key is not null) OfflineCache.SetJsonInBackground(key, value, HomeCacheKeys.Ttl);
    }

    private static Task<T> StartFetch<T>(Func<Task<T>> fetch)
    {
        try
        {
            return fetch();
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <summary>
    /// Fills a not-yet-loaded section from disk before the (gated) network load runs.
    /// Each list is only written while still empty and the section has not started or completed a live load.
    /// </summary>
    private async Task PrimeSectionFromCacheAsync(int sectionIndex, long session)
    {
        if (_authService.CurrentAccount?.Id is null) return;
        EnsureCacheSession(session);
        if ((uint)sectionIndex >= (uint)_sectionLiveEpoch.Length || _sectionHasLiveData[sectionIndex])
        {
            return;
        }

        var expectedEpoch = Volatile.Read(ref _sectionLiveEpoch[sectionIndex]);
        try
        {
            switch (sectionIndex)
            {
                case 2:
                    await Task.WhenAll(
                        PrimeListAsync<SnAccountRelationship>(2, session, expectedEpoch, HomeCacheKeys.FriendRequests, FriendRequests, MapFriendRequest),
                        PrimeListAsync<HomeFriendCacheEntry>(2, session, expectedEpoch, HomeCacheKeys.Friends, Friends, MapFriend),
                        PrimeListAsync<SnAccount>(2, session, expectedEpoch, HomeCacheKeys.CloseFriends, CloseFriends, MapCloseFriend)).ConfigureAwait(true);
                    if (Friends.Count + FriendRequests.Count + CloseFriends.Count > 0 && CanApplyPrimed(2, session, expectedEpoch))
                        UpdateFriendsSummary();
                    break;
                case 3:
                    await Task.WhenAll(
                        PrimeListAsync<SnRealm>(3, session, expectedEpoch, HomeCacheKeys.MyRealms, MyRealms, MapMyRealm),
                        PrimeListAsync<SnRealmMember>(3, session, expectedEpoch, HomeCacheKeys.RealmInvites, RealmInvites, MapRealmInvite),
                        PrimeListAsync<SnRealm>(3, session, expectedEpoch, HomeCacheKeys.PublicRealms, PublicRealms, MapPublicRealm),
                        PrimeValueAsync<RealmQuotaResponse>(3, session, expectedEpoch, HomeCacheKeys.RealmQuota, quota =>
                        {
                            if (string.IsNullOrEmpty(RealmQuotaText)) RealmQuotaText = FormatRealmQuota(quota);
                        })).ConfigureAwait(true);
                    break;
                case 4:
                    await Task.WhenAll(
                        PrimeListAsync<SnAccountBadge>(4, session, expectedEpoch, HomeCacheKeys.Badges, Badges, MapBadge),
                        PrimeListAsync<SnAccountBoardItem>(4, session, expectedEpoch, HomeCacheKeys.Board, BoardItems, MapBoardItem),
                        PrimeListAsync<SnExperienceRecord>(4, session, expectedEpoch, HomeCacheKeys.Leveling, LevelingRecords, MapLevelingRecord),
                        PrimeListAsync<SnSocialCreditRecord>(4, session, expectedEpoch, HomeCacheKeys.Credits, CreditRecords, MapCreditRecord),
                        PrimeListAsync<ProgressionAchievementState>(4, session, expectedEpoch, HomeCacheKeys.Achievements, Achievements, MapAchievement),
                        PrimeListAsync<ProgressionQuestState>(4, session, expectedEpoch, HomeCacheKeys.Quests, Quests, MapQuest),
                        PrimeListAsync<SnProgressRewardGrant>(4, session, expectedEpoch, HomeCacheKeys.Grants, Grants, MapGrant),
                        PrimeListAsync<SnActionLog>(4, session, expectedEpoch, HomeCacheKeys.Actions, ActionLogs, MapActionLog)).ConfigureAwait(true);
                    break;
                case 5:
                    await Task.WhenAll(
                        PrimeListAsync<EventCountdownItem>(5, session, expectedEpoch, HomeCacheKeys.Countdown, CountdownItems, MapCountdown),
                        PrimeValueAsync<DailyEventResponse>(5, session, expectedEpoch, HomeCacheKeys.CalendarDay, day =>
                        {
                            // Notable days are date specific: only reuse a snapshot taken today.
                            if (day.Date?.ToLocalTime().Date != DateTime.Today || NotableDays.Count > 0) return;
                            ApplyCalendarDay(day);
                            if (day.UserEvents is { Count: > 0 } events && CalendarEvents.Count == 0)
                                CalendarEvents.ReplaceAll(events.Select(ToEventItem).ToArray());
                        })).ConfigureAwait(true);
                    await PrimeListAsync<SnUserCalendarEvent>(5, session, expectedEpoch, HomeCacheKeys.CalendarEvents, CalendarEvents, ToEventItem).ConfigureAwait(true);
                    break;
                case 6:
                    await PrimeListAsync<SnTicket>(6, session, expectedEpoch, HomeCacheKeys.Tickets, Tickets, MapTicket).ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private bool CanApplyPrimed(int sectionIndex, long session, int expectedEpoch)
        => !_loadedSections.Contains(sectionIndex)
           && !HasLiveSectionData(sectionIndex)
           && (uint)sectionIndex < (uint)_sectionLiveEpoch.Length
           && Volatile.Read(ref _sectionLiveEpoch[sectionIndex]) == expectedEpoch
           && session == _authSession.Version
           && !_authSession.IsTransitioning;

    private async Task PrimeListAsync<T>(
        int sectionIndex,
        long session,
        int expectedEpoch,
        string name,
        RangeObservableCollection<SocialListItemViewModel> target,
        Func<T, SocialListItemViewModel> map)
    {
        if (target.Count > 0 || !CanApplyPrimed(sectionIndex, session, expectedEpoch) || HomeCacheKey(name) is not { } key)
        {
            return;
        }

        var (found, cached) = await OfflineCache.TryGetJsonAsync<List<T>>(key).ConfigureAwait(true);
        if (found && cached is { Count: > 0 } && target.Count == 0 && CanApplyPrimed(sectionIndex, session, expectedEpoch))
        {
            target.ReplaceAll(cached.Select(map).ToArray());
        }
    }

    private async Task PrimeValueAsync<T>(int sectionIndex, long session, int expectedEpoch, string name, Action<T> apply)
    {
        if (!CanApplyPrimed(sectionIndex, session, expectedEpoch) || HomeCacheKey(name) is not { } key)
        {
            return;
        }

        var (found, cached) = await OfflineCache.TryGetJsonAsync<T>(key).ConfigureAwait(true);
        if (found && cached is not null && CanApplyPrimed(sectionIndex, session, expectedEpoch))
        {
            apply(cached);
        }
    }

    // ---- Row mappers shared by live loads and cache priming ----

    private SocialListItemViewModel MapFriendRequest(SnAccountRelationship relationship)
    {
        var other = PickOther(relationship);
        var display = other?.Nick ?? other?.Name ?? relationship.RelatedId.ToString("D")[..8];
        var otherId = other?.Id ?? (relationship.RelatedId == _me?.Id ? relationship.AccountId : relationship.RelatedId);
        return new SocialListItemViewModel(otherId.ToString("D"), display,
            other?.Name is { } name ? $"@{name}" : "好友请求",
            relationship.Status.ToString(), relationship) { AccountId = otherId };
    }

    private static SocialListItemViewModel MapCloseFriend(SnAccount account)
        => new(account.Id.ToString("D"), account.Nick ?? account.Name ?? "Close friend",
            account.Name is { } name ? $"@{name}" : "", "Close friend", account) { AccountId = account.Id };

    private static SocialListItemViewModel MapMyRealm(SnRealm realm)
        => new(realm.Id.ToString("D"), realm.Name ?? realm.Slug ?? "领域",
            realm.Slug is { } slug ? $"/{slug}" : "", realm.IsPublic ? "Public" : "Private", realm) { Slug = realm.Slug };

    private static SocialListItemViewModel MapRealmInvite(SnRealmMember invite)
    {
        var slug = invite.Realm?.Slug ?? invite.RealmId.ToString("D")[..8];
        return new SocialListItemViewModel(invite.RealmId.ToString("D"), invite.Realm?.Name ?? slug,
            $"Role {invite.Role}", "Invite", invite) { Slug = invite.Realm?.Slug };
    }

    private static SocialListItemViewModel MapBadge(SnAccountBadge b)
        => new(b.Id.ToString("D"), b.Label ?? b.Type ?? "Badge", b.Caption ?? "",
            b.ActivatedAt is null ? "Inactive" : "Active", b);

    private static SocialListItemViewModel MapBoardItem(SnAccountBoardItem b)
        => new(b.Id.ToString("D"), b.WidgetKey ?? b.Kind.ToString(), b.IsEnabled ? "Enabled" : "Disabled",
            $"order {b.Order}", b);

    private static SocialListItemViewModel MapLevelingRecord(SnExperienceRecord r)
        => new(r.Id.ToString("D"), r.Reason ?? r.ReasonType ?? "XP",
            $"d {r.Delta}" + (r.BonusMultiplier is > 0 and not 1 ? $" x{r.BonusMultiplier:0.##}" : ""),
            r.CreatedAt?.ToLocalTime().ToString("g") ?? "", r);

    private static SocialListItemViewModel MapCreditRecord(SnSocialCreditRecord r)
        => new(r.Id.ToString("D"), r.Reason ?? r.ReasonType ?? "Credits", $"d {r.Delta:0.##} | {r.Status}",
            r.CreatedAt?.ToLocalTime().ToString("g") ?? "", r);

    private static SocialListItemViewModel MapAchievement(ProgressionAchievementState a)
        => new(a.Identifier ?? Guid.NewGuid().ToString("N"), a.Title ?? a.Identifier ?? "Achievement", a.Summary ?? "",
            a.IsCompleted ? "Done" : $"{a.ProgressCount}/{Math.Max(1, a.TargetCount)}", a);

    private static SocialListItemViewModel MapQuest(ProgressionQuestState q)
        => new(q.Identifier ?? Guid.NewGuid().ToString("N"), q.Title ?? q.Identifier ?? "Quest", q.Summary ?? q.PeriodKey ?? "",
            q.IsCompleted ? "Done" : $"{q.ProgressCount}/{Math.Max(1, q.TargetCount)}", q);

    private static SocialListItemViewModel MapGrant(SnProgressRewardGrant g)
        => new(g.Id.ToString("D"), g.DefinitionTitle ?? g.DefinitionIdentifier ?? "Grant", g.DefinitionType ?? "",
            g.CreatedAt?.ToLocalTime().ToString("g") ?? "", g);

    private static SocialListItemViewModel MapActionLog(SnActionLog a)
        => new(a.Id.ToString("D"), a.Action ?? "Action", a.IpAddress ?? a.UserAgent ?? "",
            a.CreatedAt?.ToLocalTime().ToString("g") ?? "", a);

    private static SocialListItemViewModel MapCountdown(EventCountdownItem countdown)
        => new((countdown.EventId ?? Guid.NewGuid()).ToString("D"), countdown.Title ?? "Event",
            countdown.IsOngoing ? "Ongoing" : $"In {countdown.DaysRemaining}d {countdown.HoursRemaining}h",
            countdown.StartTime?.ToLocalTime().ToString("g") ?? "", countdown);

    /// <summary>Cacheable friend row: either a friends-overview entry or a relationship fallback.</summary>
    public sealed class HomeFriendCacheEntry
    {
        public FriendOverviewItem? Overview { get; set; }

        public SnAccountRelationship? Relationship { get; set; }
    }

    /// <summary>Overview header snapshot (level, credits, achievements).</summary>
    public sealed class HomeOverviewSnapshot
    {
        public SnAccount? Me { get; set; }

        public SnAccountProfile? Profile { get; set; }

        public ProgressionAchievementStats? Stats { get; set; }
    }
}
