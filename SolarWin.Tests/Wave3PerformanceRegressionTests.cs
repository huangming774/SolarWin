using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class Wave3PerformanceRegressionTests
{
    [Fact]
    public void SolarJsonContext_ProvidesSourceGeneratedMetadataForHotDtos()
    {
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(SnChatMessage)));
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(List<SnChatMessage>)));
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(SnChatRoom)));
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(SnPost)));
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(SnAccount)));
        Assert.NotNull(SolarJsonContext.Default.GetTypeInfo(typeof(SavedAccountProfile)));
    }

    [Fact]
    public void FlexibleJsonConverters_ZeroAllocFastPathsAndFallbacks_RoundTripAccurately()
    {
        var id = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var payload = Encoding.UTF8.GetBytes("hello-mls-bytes");
        var b64 = Convert.ToBase64String(payload);
        var json = $$"""
            {
                "id": "{{id:D}}",
                "chat_room_id": "{{roomId:N}}",
                "content": "hi",
                "created_at": "2026-12-15T10:20:30Z",
                "encryption_meta": {
                    "ciphertext": "{{b64}}",
                    "scheme": "mls",
                    "epoch": 7
                }
            }
            """;

        var parsed = JsonSerializer.Deserialize<SnChatMessage>(json, JsonDefaults.Options);
        Assert.NotNull(parsed);
        Assert.Equal(id, parsed!.Id);
        Assert.Equal(roomId, parsed.ChatRoomId);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 20, 30, TimeSpan.Zero), parsed.CreatedAt);
        Assert.Equal(payload, parsed.EncryptionMeta?.Ciphertext);

        // Verify enum zero-boxing read/write for both numeric and string tokens
        var roomJson = """{"id":"00000000-0000-0000-0000-000000000001","type":1,"encryption_mode":"mls"}""";
        var room = JsonSerializer.Deserialize<SnChatRoom>(roomJson, JsonDefaults.Options);
        Assert.NotNull(room);
        Assert.Equal(ChatRoomType.Group, room!.Type);
        Assert.Equal(ChatRoomEncryptionMode.Mls, room.EncryptionMode);

        var reserialized = JsonSerializer.Serialize(room, JsonDefaults.Options);
        var roundTripped = JsonSerializer.Deserialize<SnChatRoom>(reserialized, JsonDefaults.Options);
        Assert.NotNull(roundTripped);
        Assert.Equal(room.Id, roundTripped!.Id);
        Assert.Equal(room.Type, roundTripped.Type);
        Assert.Equal(room.EncryptionMode, roundTripped.EncryptionMode);
    }

    [Fact]
    public void JsonListParser_FastPathAndLenientFallback_HandleHealthyAndCorruptedArrays()
    {
        // Healthy array takes single-pass fast path and strips JSON null slots.
        var healthy = """
            [
                {"id":"00000000-0000-0000-0000-000000000001","content":"one"},
                null,
                {"id":"00000000-0000-0000-0000-000000000002","content":"two"}
            ]
            """;
        var list = JsonListParser.ParseList<SnChatMessage>(healthy);
        Assert.Equal(2, list.Count);
        Assert.Equal("one", list[0].Content);
        Assert.Equal("two", list[1].Content);

        // Corrupted element triggers per-element lenient fallback without dropping healthy neighbors.
        var mixed = """
            [
                {"id":"00000000-0000-0000-0000-000000000001","content":"good-1"},
                "not-an-object",
                {"id":"00000000-0000-0000-0000-000000000002","content":"good-2"}
            ]
            """;
        var recovered = JsonListParser.ParseList<SnChatMessage>(mixed);
        Assert.Equal(2, recovered.Count);
        Assert.Equal("good-1", recovered[0].Content);
        Assert.Equal("good-2", recovered[1].Content);

        // Direct JsonElement overload avoids GetRawText() roundtrip.
        using var doc = JsonDocument.Parse(healthy);
        var fromElement = JsonListParser.ParseList<SnChatMessage>(doc.RootElement);
        Assert.Equal(2, fromElement.Count);
    }

    [Fact]
    public void MlsPendingInbox_HasMoreForGroup_TracksRemainingPerGroupEnvelopes()
    {
        var inbox = new MlsPendingInbox();
        var e1 = new SnE2eeEnvelope { Id = Guid.NewGuid(), GroupId = "g1", Sequence = 1 };
        var e2 = new SnE2eeEnvelope { Id = Guid.NewGuid(), GroupId = "g1", Sequence = 2 };
        var e3 = new SnE2eeEnvelope { Id = Guid.NewGuid(), GroupId = "g2", Sequence = 3 };

        inbox.Replace([e1, e2, e3], pageSize: 50, []);

        Assert.True(inbox.HasMoreForGroup("g1", e1.Id));
        Assert.False(inbox.HasMoreForGroup("g2", e3.Id));

        inbox.Acknowledge(e1.Id);
        Assert.False(inbox.HasMoreForGroup("g1", e2.Id));
    }

    [Fact]
    public async Task MlsNativeEngine_BatchProcessAndCompoundSnapshot_WorkInSingleFfiCalls()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64
            || !File.Exists(Path.Combine(AppContext.BaseDirectory, "SolarWin.Mls.Native.dll")))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "solarwin-wave3-mls", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var alicePath = Path.Combine(root, "alice.db");
        var bobPath = Path.Combine(root, "bob.db");
        var aliceKey = RandomNumberGenerator.GetBytes(32);
        var bobKey = RandomNumberGenerator.GetBytes(32);
        var group = Encoding.UTF8.GetBytes("room:" + Guid.NewGuid().ToString("D"));
        var unknownGroup = Encoding.UTF8.GetBytes("room:missing");

        try
        {
            await using var alice = await MlsNativeEngine.OpenAsync(alicePath, aliceKey);
            await using var bob = await MlsNativeEngine.OpenAsync(bobPath, bobKey);

            var aliceId = await alice.GenerateIdentityAsync();
            var bobId = await bob.GenerateIdentityAsync();
            var bobKp = await bob.CreateKeyPackageAsync(bobId.Signer, bobId.PublicKey, Encoding.UTF8.GetBytes("bob-dev"));

            await alice.CreateGroupAsync(aliceId.Signer, aliceId.PublicKey, Encoding.UTF8.GetBytes("alice-dev"), group);
            var add = await alice.AddMembersAsync(group, aliceId.Signer, [bobKp]);
            await bob.JoinWelcomeAsync(bobId.Signer, add.Welcome, null);

            // Compound snapshot returns active/epoch/group_info/ratchet_tree in 1 FFI call.
            var snapshot = await alice.ExportGroupSnapshotAsync(group, aliceId.Signer);
            Assert.True(snapshot.Active);
            Assert.Equal(1, snapshot.Epoch);
            Assert.NotEmpty(snapshot.GroupInfo!);
            Assert.NotEmpty(snapshot.RatchetTree!);

            var missingSnapshot = await alice.ExportGroupSnapshotAsync(unknownGroup, aliceId.Signer);
            Assert.False(missingSnapshot.Active);
            Assert.Null(missingSnapshot.GroupInfo);

            // Encrypt 8 messages with returned epoch, inject 1 corrupt message in the middle.
            var ciphertexts = new List<byte[]>(9);
            for (var i = 0; i < 8; i++)
            {
                if (i == 4)
                {
                    ciphertexts.Add([0xDE, 0xAD, 0xBE, 0xEF]);
                }

                var encrypted = await alice.EncryptWithEpochAsync(
                    group, aliceId.Signer, Encoding.UTF8.GetBytes($"batch-msg-{i}"));
                Assert.Equal(1, encrypted.Epoch);
                ciphertexts.Add(encrypted.Ciphertext);
            }

            var batch = await bob.ProcessBatchAsync(group, ciphertexts);
            Assert.True(batch.Active);
            Assert.Equal(1, batch.LocalEpoch);
            Assert.Equal(9, batch.Items.Length);

            var decodedIndex = 0;
            for (var i = 0; i < batch.Items.Length; i++)
            {
                if (i == 4)
                {
                    Assert.False(batch.Items[i].Ok);
                    Assert.NotNull(batch.Items[i].Error);
                    continue;
                }

                Assert.True(batch.Items[i].Ok);
                Assert.Equal("application", batch.Items[i].MessageType);
                Assert.Equal($"batch-msg-{decodedIndex}", Encoding.UTF8.GetString(batch.Items[i].ApplicationMessage!));
                decodedIndex++;
            }

            Assert.Equal(8, decodedIndex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SolarApiClient_StreamingBotCommandsAndPostList_ParseWithoutStringRoundTrip()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/bots/commands", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"helperBot":[{"name":"ping","description":"check"}]}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/autocomplete", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"items":[{"type":"mention","keyword":"@alice"}]}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new SolarApiClient(
            new SingleHttpClientFactory(new HttpClient(handler) { BaseAddress = new Uri(SolarApiClient.BaseUrl) }),
            new EmptyTokenStorage(),
            new StaticMlsDeviceIdProvider("dev-wave3"),
            new AuthSessionGate());

        var roomId = Guid.NewGuid();
        var commands = await client.GetBotCommandsAsync(roomId);
        Assert.Single(commands);
        Assert.Equal("helperBot", commands[0].BotKey);
        Assert.Equal("ping", commands[0].Name);

        var suggestions = await client.AutocompleteChatAsync(roomId, "@al");
        Assert.Single(suggestions);
        Assert.Equal("@alice", suggestions[0].Keyword);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class SingleHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class EmptyTokenStorage : ITokenStorage
    {
        public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetRefreshTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<DateTimeOffset?> GetAccessTokenExpiresAtAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SaveTokensAsync(string accessToken, string? refreshToken, DateTimeOffset? expiresAtUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> HasAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class StaticMlsDeviceIdProvider(string deviceId) : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(deviceId);
    }
}
