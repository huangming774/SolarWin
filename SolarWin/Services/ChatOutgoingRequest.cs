using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// MLS wire requests must not carry the readable message body.
/// Thread replies and retries seal the encrypted result the same way as a normal send.
/// </summary>
internal static class ChatOutgoingRequest
{
    public static SendMessageRequest Seal(SendMessageRequest request, Guid? threadId, bool isThreadRoot)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Content = null;
        request.Nonce = null;
        request.ThreadId = threadId;
        request.IsThreadRoot = isThreadRoot;
        if (!string.IsNullOrEmpty(request.Content))
        {
            throw new InvalidOperationException("MLS request must not include plaintext content.");
        }

        if (request.EncryptionMeta?.Ciphertext is not { Length: > 0 })
        {
            throw new InvalidOperationException("MLS request is missing ciphertext.");
        }

        return request;
    }
}
