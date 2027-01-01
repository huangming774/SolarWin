namespace SolarWin.Data.Entities;

/// <summary>
/// Cold 1:1 sidecar table (<c>chat_message_payloads</c>) holding the ~11 KB wire JSON snapshot
/// so the hot <c>chat_messages</c> B-Tree remains narrow (~180 bytes/row, ~60x higher page density)
/// for keyset pagination, FTS joins, analytics scans, and retention eviction.
/// </summary>
public sealed class ChatMessagePayloadEntity
{
    public Guid RowId { get; set; }

    public string? PayloadJson { get; set; }
}
