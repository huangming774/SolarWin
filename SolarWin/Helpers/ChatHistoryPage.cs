using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>Merge SQLite keyset pages with newest-first REST pages before building row objects.</summary>
internal static class ChatHistoryPage
{
    internal static int Compare(SnChatMessage a, SnChatMessage b)
    {
        int result = a.RoomSequence.CompareTo(b.RoomSequence);
        if (result == 0 && a.RoomSequence == 0)
            result = Nullable.Compare(a.CreatedAt, b.CreatedAt);
        return result != 0 ? result : a.Id.CompareTo(b.Id);
    }

    internal static List<SnChatMessage> Older(IEnumerable<SnChatMessage> candidates,
        SnChatMessage? boundary, IReadOnlySet<Guid> displayed)
    {
        var unique = new Dictionary<Guid, SnChatMessage>();
        foreach (var message in candidates)
        {
            if (message.Id == Guid.Empty || displayed.Contains(message.Id)) continue;
            // IDs disappear from the visible set when the newest end is trimmed. The
            // sequence boundary still excludes these newer rows on a stale REST offset.
            if (boundary is not null && (message.RoomSequence != 0 || boundary.RoomSequence != 0
                || message.CreatedAt.HasValue && boundary.CreatedAt.HasValue)
                && Compare(message, boundary) >= 0) continue;
            unique[message.Id] = message;
        }

        var ordered = unique.Values.ToList();
        ordered.Sort(Compare);
        return ordered;
    }
}
