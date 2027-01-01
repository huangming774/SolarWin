using CommunityToolkit.Mvvm.ComponentModel;
using SolarWin.Models;

namespace SolarWin.ViewModels;

public partial class ChatMemberItemViewModel : ObservableObject
{
    public ChatMemberItemViewModel(SnChatMember member)
    {
        Member = member;
        MemberId = member.Id;
        AccountId = member.AccountId;
        DisplayName = member.Nick
            ?? member.Username
            ?? member.Account?.Nick
            ?? member.Account?.Name
            ?? member.AccountId.ToString("D")[..8];
        NotifyText = member.Notify switch
        {
            ChatMemberNotify.Mentions => "仅提及",
            ChatMemberNotify.None => "关闭",
            _ => "全部",
        };
        IsTimedOut = member.TimeoutUntil is { } t && t > DateTimeOffset.UtcNow;
        TimeoutText = IsTimedOut && member.TimeoutUntil is { } until
            ? $"禁言至 {until.ToLocalTime():MM-dd HH:mm}"
            : string.Empty;
    }

    public SnChatMember Member { get; }

    public Guid MemberId { get; }

    public Guid AccountId { get; }

    public string DisplayName { get; }

    public string NotifyText { get; }

    public bool IsTimedOut { get; }

    public string TimeoutText { get; }

    [ObservableProperty]
    public partial bool IsOnline { get; private set; }

    [ObservableProperty]
    public partial string PresenceText { get; private set; } = "离线";

    [ObservableProperty]
    public partial string LastSeenText { get; private set; } = string.Empty;

    public void ApplyPresence(bool online, SnAccountStatus? status)
    {
        IsOnline = online;
        if (online)
        {
            PresenceText = status?.IsIdle == true ? "空闲" : status?.Attitude == StatusAttitude.DoNotDisturb ? "勿扰" : "在线";
        }
        else
        {
            PresenceText = status?.IsIdle == true ? "空闲" : "离线";
        }

        LastSeenText = status?.Account?.Profile?.LastSeenAt is { } accountSeen
            ? FormatLastSeen(accountSeen)
            : Member.Account?.Profile?.LastSeenAt is { } profileSeen
                ? FormatLastSeen(profileSeen)
                : string.Empty;
    }

    private static string FormatLastSeen(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date) return $"最后在线 {local:HH:mm}";
        if (local.Year == now.Year) return $"最后在线 {local:MM-dd HH:mm}";
        return $"最后在线 {local:yyyy-MM-dd}";
    }
}
