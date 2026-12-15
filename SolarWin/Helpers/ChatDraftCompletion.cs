using SolarWin.Models;

namespace SolarWin.Helpers;

internal static class ChatDraftCompletion
{
    // Return only the active token. Never include the preceding sentence, command arguments
    // or a URL, even if the draft also contains a valid trigger elsewhere.
    internal static string? ActiveToken(string? draft)
    {
        if (string.IsNullOrEmpty(draft)) return null;
        var start = draft.Length;
        while (start > 0 && !char.IsWhiteSpace(draft[start - 1]))
        {
            if (draft.Length - start == 64) return null;
            start--;
        }
        if (start == draft.Length || draft[start] is not ('@' or '/' or ':')) return null;
        if (draft[start] == '/' && !draft.AsSpan(0, start).IsWhiteSpace()) return null;
        foreach (var c in draft.AsSpan(start + 1))
            if (!char.IsLetterOrDigit(c) && c is not ('_' or '-' or '.' or '+')) return null;
        return draft[start..];
    }

    internal static bool AllowsRemote(bool known, ChatRoomEncryptionMode? mode)
        => known && mode == ChatRoomEncryptionMode.None;
}
