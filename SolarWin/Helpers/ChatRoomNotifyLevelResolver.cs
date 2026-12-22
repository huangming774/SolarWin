using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>My membership in one chat room: server notify level + my member id.</summary>
public readonly record struct ChatRoomMembership(ChatMemberNotify Notify, Guid MemberId);

/// <summary>
/// Finds my member record for a room from the sources available on the notification path:
/// WS payload room members → cached room list members → cached per-room member list.
/// The level lives on the member record (rooms have no notify field).
/// </summary>
public static class ChatRoomNotifyLevelResolver
{
    public static ChatRoomMembership? Resolve(
        Guid accountId,
        IEnumerable<ChatMemberTransmissionObject>? payloadMembers,
        IEnumerable<ChatMemberTransmissionObject>? cachedRoomMembers,
        IEnumerable<SnChatMember>? cachedMembers)
    {
        if (accountId == Guid.Empty)
        {
            return null;
        }

        var projection = FindProjection(payloadMembers, accountId)
                         ?? FindProjection(cachedRoomMembers, accountId);
        if (projection is not null)
        {
            return new ChatRoomMembership(projection.Notify, projection.Id);
        }

        if (cachedMembers is null)
        {
            return null;
        }

        foreach (var member in cachedMembers)
        {
            if (member.AccountId == accountId)
            {
                return new ChatRoomMembership(member.Notify, member.Id);
            }
        }

        return null;
    }

    private static ChatMemberTransmissionObject? FindProjection(
        IEnumerable<ChatMemberTransmissionObject>? members,
        Guid accountId)
    {
        if (members is null)
        {
            return null;
        }

        foreach (var member in members)
        {
            if (member.AccountId == accountId)
            {
                return member;
            }
        }

        return null;
    }
}
