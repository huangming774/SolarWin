namespace SolarWin.Helpers;

/// <summary>
/// Per-account disk cache keys for the Home hub sections (stale-while-revalidate snapshots).
/// Kept in Helpers so account removal can purge them without referencing view models.
/// </summary>
public static class HomeCacheKeys
{
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(14);

    public const string Overview = "overview";
    public const string FriendRequests = "friend_requests";
    public const string Friends = "friends";
    public const string CloseFriends = "close_friends";
    public const string MyRealms = "my_realms";
    public const string RealmInvites = "realm_invites";
    public const string PublicRealms = "public_realms";
    public const string RealmQuota = "realm_quota";
    public const string Badges = "badges";
    public const string Board = "board";
    public const string Leveling = "leveling";
    public const string Credits = "credits";
    public const string Achievements = "achievements";
    public const string Quests = "quests";
    public const string Grants = "grants";
    public const string Actions = "actions";
    public const string CalendarDay = "calendar_day";
    public const string CalendarEvents = "calendar_events";
    public const string Countdown = "countdown";
    public const string Tickets = "tickets";

    public static readonly string[] All =
    [
        Overview, FriendRequests, Friends, CloseFriends, MyRealms, RealmInvites, PublicRealms, RealmQuota,
        Badges, Board, Leveling, Credits, Achievements, Quests, Grants, Actions,
        CalendarDay, CalendarEvents, Countdown, Tickets,
    ];

    public static string For(Guid accountId, string name) => $"home_v1_{accountId:N}_{name}";

    public static void RemoveAll(Guid accountId)
    {
        foreach (var name in All)
        {
            OfflineCache.Remove(For(accountId, name));
        }
    }
}
