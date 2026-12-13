using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

/// <summary>One row in the chat room list (summary + room).</summary>
public partial class ChatRoomListItem : ObservableObject
{
    public ChatRoomListItem(SnChatRoom room, ChatSummaryResponse? summary, DysonFileImageLoader imageLoader, Guid? currentAccountId = null)
    {
        Room = room;
        RoomId = room.Id;
        Name = ResolveName(room);
        AvatarUrl = CloudFileUrlHelper.ResolveRoomAvatar(room, currentAccountId);
        HasAvatar = !string.IsNullOrWhiteSpace(AvatarUrl);
        Description = room.Description;

        // GPU path: FastWin2DImage loads AvatarUrl. Initials stay underneath until paint.
        _ = imageLoader;
        InitialsOpacity = 1.0;
        AvatarOpacity = 0.0;

        if (summary?.LastMessage is { } last)
        {
            // Encrypted previews are not decrypted on the list path yet (Phase 6: BLOB in SQLite).
            LastMessagePreview = last.IsEncrypted
                ? "[加密消息]"
                : string.IsNullOrWhiteSpace(last.Content)
                    ? (last.Type is null or "text" ? "（消息）" : $"[{last.Type}]")
                    : last.Content;
            LastMessageTime = FormatTime(last.CreatedAt);
            PreviewSequence = last.RoomSequence;
            PreviewAt = MessageStamp(last);
        }
        else
        {
            LastMessagePreview = "暂无消息";
            LastMessageTime = string.Empty;
        }

        ApplyUnread(summary?.UnreadCount ?? 0);
    }

    internal long PreviewSequence { get; private set; }

    internal DateTimeOffset? PreviewAt { get; private set; }

    internal long ReadThroughSequence { get; private set; }

    internal int ReadMarkVersion { get; private set; }

    internal DateTimeOffset? ReadMarkedAt { get; private set; }

    public SnChatRoom Room { get; private set; }

    internal void RefreshRoom(SnChatRoom room) => Room = room;

    public Guid RoomId { get; }

    public string Name { get; }

    public string? AvatarUrl { get; }

    public bool HasAvatar { get; }

    public double InitialsOpacity { get; private set; }

    public double AvatarOpacity { get; private set; }

    [ObservableProperty]
    public partial BitmapImage? AvatarImage { get; set; }

    public string? Description { get; }

    [ObservableProperty]
    public partial string LastMessagePreview { get; set; } = "暂无消息";

    [ObservableProperty]
    public partial string LastMessageTime { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    [NotifyPropertyChangedFor(nameof(UnreadOpacity))]
    [NotifyPropertyChangedFor(nameof(UnreadVisibility))]
    [NotifyPropertyChangedFor(nameof(UnreadBadge))]
    public partial int UnreadCount { get; set; }

    internal event Action<int>? UnreadDelta;
    partial void OnUnreadCountChanged(int oldValue, int newValue) => UnreadDelta?.Invoke(newValue - oldValue);

    public bool HasUnread => UnreadCount > 0;

    public double UnreadOpacity => HasUnread ? 1.0 : 0.0;

    public Microsoft.UI.Xaml.Visibility UnreadVisibility =>
        HasUnread ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string UnreadBadge => UnreadCount > 99 ? "99+" : (UnreadCount > 0 ? UnreadCount.ToString() : string.Empty);

    public void ApplyUnread(int count)
    {
        UnreadCount = Math.Max(0, count);
    }

    public int MarkReadLocal()
    {
        ApplyUnread(0);
        ReadMarkVersion++;
        ReadMarkedAt = DateTimeOffset.UtcNow;
        if (PreviewSequence > 0)
        {
            ReadThroughSequence = Math.Max(ReadThroughSequence, PreviewSequence);
        }

        return ReadMarkVersion;
    }

    /// <summary>
    /// Drop the total-unread guard only for the read attempt the server just confirmed.
    /// A newer local mark keeps its version and is not cleared by an older response.
    /// </summary>
    internal void ClearReadMark(int version)
    {
        if (version != ReadMarkVersion)
        {
            return;
        }

        ReadMarkedAt = null;
    }

    internal void ApplyConfirmedRead(long sequence, int version, DateTimeOffset requestedAt)
    {
        ReadThroughSequence = Math.Max(ReadThroughSequence, sequence);
        if (ReadMarkVersion != version) return;
        ClearReadMark(version);
        if (PreviewSequence <= sequence && (PreviewAt is not { } at || at <= requestedAt))
        {
            ApplyUnread(0);
        }
    }

    /// <summary>Keep the newer preview and do not reopen a local read with an older snapshot.</summary>
    internal void MergeSnapshotFrom(ChatRoomListItem incoming)
    {
        var incomingAt = incoming.PreviewAt;
        if (ComparePreview(incoming.PreviewSequence, incomingAt, PreviewSequence, PreviewAt) > 0)
        {
            LastMessagePreview = incoming.LastMessagePreview;
            LastMessageTime = incoming.LastMessageTime;
            PreviewSequence = incoming.PreviewSequence;
            PreviewAt = incomingAt;
        }

        if (!ShouldKeepUnread(incoming.UnreadCount, incoming.PreviewSequence, incomingAt))
        {
            ApplyUnread(incoming.UnreadCount);
        }
    }

    /// <summary>Copy a local read forward when the row object itself is replaced.</summary>
    internal void KeepLocalStateFrom(ChatRoomListItem previous)
    {
        ReadThroughSequence = Math.Max(ReadThroughSequence, previous.ReadThroughSequence);
        ReadMarkVersion = Math.Max(ReadMarkVersion, previous.ReadMarkVersion);
        if (previous.ReadMarkedAt is { } marked && (ReadMarkedAt is null || marked > ReadMarkedAt))
        {
            ReadMarkedAt = marked;
        }

        var incomingUnread = UnreadCount;
        var incomingSeq = PreviewSequence;
        var incomingAt = PreviewAt;
        if (ComparePreview(previous.PreviewSequence, previous.PreviewAt, incomingSeq, incomingAt) > 0)
        {
            LastMessagePreview = previous.LastMessagePreview;
            LastMessageTime = previous.LastMessageTime;
            PreviewSequence = previous.PreviewSequence;
            PreviewAt = previous.PreviewAt;
        }

        if (ShouldKeepUnread(incomingUnread, incomingSeq, incomingAt))
        {
            ApplyUnread(previous.UnreadCount);
        }
    }

    /// <returns>Whether the preview text or the unread count changed.</returns>
    internal (bool Preview, bool Unread) ApplySync(SnChatMessage? message, int unread, DateTimeOffset? changedAt)
    {
        var stamp = Latest(changedAt, MessageStamp(message));
        var sequence = message?.RoomSequence ?? 0;
        var preview = false;
        if (message is not null && ComparePreview(sequence, stamp, PreviewSequence, PreviewAt) > 0)
        {
            var text = message.IsEncrypted
                ? "[加密消息]"
                : string.IsNullOrWhiteSpace(message.Content)
                    ? (message.Type is null or "text" ? "（消息）" : $"[{message.Type}]")
                    : message.Content;
            UpdatePreview(text, message.CreatedAt ?? stamp);
            if (sequence > PreviewSequence)
            {
                PreviewSequence = sequence;
            }

            if (stamp is { } at && (PreviewAt is null || at > PreviewAt))
            {
                PreviewAt = at;
            }

            preview = true;
        }

        if (ShouldKeepUnread(unread, sequence, stamp))
        {
            return (preview, false);
        }

        var unreadChanged = UnreadCount != Math.Max(0, unread);
        if (unreadChanged)
        {
            ApplyUnread(unread);
        }

        return (preview, unreadChanged);
    }

    internal bool ShouldKeepUnread(int incomingUnread, long incomingSequence, DateTimeOffset? incomingAt)
    {
        if (incomingUnread <= 0)
        {
            if (incomingSequence > 0 && PreviewSequence > incomingSequence)
            {
                return true;
            }

            if (incomingAt is { } at && PreviewAt is { } current && at < current)
            {
                return true;
            }

            return false;
        }

        if (ReadThroughSequence > 0 && incomingSequence > 0 && incomingSequence <= ReadThroughSequence)
        {
            return true;
        }

        if (ReadMarkedAt is { } marked && (incomingAt is null || incomingAt <= marked))
        {
            return true;
        }

        if (incomingSequence > 0 && PreviewSequence > incomingSequence)
        {
            return true;
        }

        return false;
    }

    private static int ComparePreview(long leftSeq, DateTimeOffset? leftAt, long rightSeq, DateTimeOffset? rightAt)
    {
        if (leftSeq > 0 && rightSeq > 0 && leftSeq != rightSeq)
        {
            return leftSeq > rightSeq ? 1 : -1;
        }

        if (leftAt is { } left && rightAt is { } right && left != right)
        {
            return left > right ? 1 : -1;
        }

        if (leftSeq > rightSeq && leftSeq > 0)
        {
            return 1;
        }

        if (rightSeq > leftSeq && rightSeq > 0)
        {
            return -1;
        }

        if (leftAt is not null && rightAt is null)
        {
            return 1;
        }

        if (rightAt is not null && leftAt is null)
        {
            return -1;
        }

        return 0;
    }

    private static DateTimeOffset? MessageStamp(SnChatMessage? message)
    {
        if (message is null)
        {
            return null;
        }

        DateTimeOffset? stamp = message.CreatedAt;
        if (message.UpdatedAt is { } updated && (stamp is null || updated > stamp))
        {
            stamp = updated;
        }

        if (message.EditedAt is { } edited && (stamp is null || edited > stamp))
        {
            stamp = edited;
        }

        return stamp;
    }

    private static DateTimeOffset? Latest(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left > right ? left : right;
    }

    public void UpdatePreview(string? preview, DateTimeOffset? time)
    {
        if (!string.IsNullOrWhiteSpace(preview))
        {
            LastMessagePreview = preview!;
        }

        if (time is not null)
        {
            LastMessageTime = FormatTime(time);
        }
    }

    public string Initials
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "?";
            }

            return Name.Length >= 1 ? Name[..1].ToUpperInvariant() : "?";
        }
    }

    public void SetAuthenticatedAvatar(BitmapImage? image)
    {
        if (image is null)
        {
            return;
        }

        AvatarImage = image;
        InitialsOpacity = 0.0;
        AvatarOpacity = 1.0;
        OnPropertyChanged(nameof(InitialsOpacity));
        OnPropertyChanged(nameof(AvatarOpacity));
    }

    private static string ResolveName(SnChatRoom room)
    {
        if (!string.IsNullOrWhiteSpace(room.Name))
        {
            return room.Name!;
        }

        if (room.Members is { Count: > 0 } members)
        {
            string? first = null;
            string? second = null;
            string? third = null;
            var count = 0;
            for (var i = 0; i < members.Count && count < 3; i++)
            {
                var m = members[i];
                var n = m.Nick ?? m.Username ?? m.Account?.Nick ?? m.Account?.Name;
                if (string.IsNullOrWhiteSpace(n))
                {
                    continue;
                }

                if (count == 0) first = n;
                else if (count == 1) second = n;
                else third = n;
                count++;
            }

            if (count == 1) return first!;
            if (count == 2) return $"{first}、{second}";
            if (count == 3) return $"{first}、{second}、{third}";
        }

        return "未命名会话";
    }

    private static string FormatTime(DateTimeOffset? time)
    {
        if (time is null)
        {
            return string.Empty;
        }

        var local = time.Value.ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm");
        }

        if (local.Year == now.Year)
        {
            return local.ToString("MM-dd HH:mm");
        }

        return local.ToString("yyyy-MM-dd");
    }
}
