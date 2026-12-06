using System.Net;
using System.Net.Http.Json;
using System.Text;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class ChatOutgoingRequestTests
{
    [Fact]
    public async Task MlsThreadReplyBodyDoesNotContainPlaintext()
    {
        const string plaintext = "thread-secret-should-not-leak";
        var request = ChatOutgoingRequest.Seal(new SendMessageRequest
        {
            Content = plaintext,
            ClientMessageId = "client-1",
            ThreadId = Guid.NewGuid(),
            EncryptionMeta = new SnChatEncryptionMeta
            {
                Ciphertext = Encoding.UTF8.GetBytes("mls-ciphertext-not-the-secret"),
                Scheme = "chat.mls.v2",
                Epoch = 3,
            },
        }, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), isThreadRoot: false);

        var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        using var response = await http.PostAsync(
            "http://mls.test/messager/chat/room/messages",
            JsonContent.Create(request, options: JsonDefaults.Options));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(plaintext, handler.Body, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("mls-ciphertext-not-the-secret")), handler.Body, StringComparison.Ordinal);
        Assert.Null(request.Content);
        Assert.Equal(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), request.ThreadId);
    }

    [Fact]
    public void MlsSealRejectsMissingCiphertext()
    {
        Assert.Throws<InvalidOperationException>(() => ChatOutgoingRequest.Seal(
            new SendMessageRequest { Content = "visible" },
            threadId: null,
            isThreadRoot: false));
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
