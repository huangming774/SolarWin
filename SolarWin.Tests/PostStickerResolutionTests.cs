using System.Net;
using System.Text;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class PostStickerResolutionTests
{
    [Fact]
    public void PostPrepPipeline_ExtractsAndStripsAdjacentNewStickersFromPostContent()
    {
        var post = new SnPost
        {
            Id = Guid.NewGuid(),
            Content = "solian周边到货了兄弟们（打结不太会打）\n非常喜欢:mi02+party::mi01+thumbUp:",
            Publisher = new SnPublisher { Name = "wlcl0101", Nick = "AzLight_1" },
            Attachments =
            [
                new SnCloudFile { Id = "01PHOTO001", MimeType = "image/jpeg", Width = 1200, Height = 900 },
            ],
        };

        var prepared = PostPrepPipeline.PrepareSingle(post);

        Assert.Equal([":mi02+party:", ":mi01+thumbUp:"], prepared.StickerPlaceholders);
        Assert.Equal("solian周边到货了兄弟们（打结不太会打）\n非常喜欢", prepared.ContentText);
        Assert.DoesNotContain(":mi02+party:", prepared.DisplayHeadline, StringComparison.OrdinalIgnoreCase);
        Assert.True(prepared.HasImages);
    }

    [Fact]
    public void PostPrepPipeline_HandlesStickerOnlyAndForwardedStickerPostsCleanly()
    {
        var post = new SnPost
        {
            Id = Guid.NewGuid(),
            Content = "  :horror+frozen_guy:  ",
            Publisher = new SnPublisher { Name = "Burat", Nick = "Burat" },
            ForwardedPost = new SnPost
            {
                Id = Guid.NewGuid(),
                Content = ":mi02+party:",
                Publisher = new SnPublisher { Name = "alice", Nick = "Alice" },
            },
        };

        var prepared = PostPrepPipeline.PrepareSingle(post);

        Assert.Equal([":horror+frozen_guy:"], prepared.StickerPlaceholders);
        Assert.Equal(string.Empty, prepared.ContentText);
        Assert.Equal("[贴纸]", prepared.DisplayHeadline);

        Assert.Equal([":mi02+party:"], prepared.ForwardedStickerPlaceholders);
        Assert.Equal(string.Empty, prepared.ForwardedContent);
        Assert.Equal("转发自 Alice：[贴纸]", prepared.ForwardedText);
    }

    [Fact]
    public void MessageTextScanner_PreservesCjkTextWithColonsAndInlineBackticks()
    {
        const string text = "注意:买一送一A+B超值:mi02+party: 示例 `:mi01+thumbUp:` 结束 :+:";

        var stickers = MessageTextScanner.ExtractStickerPlaceholders(text);
        Assert.Equal([":mi02+party:"], stickers);

        var stripped = MessageTextScanner.StripStickerPlaceholders(text);
        Assert.Equal("注意:买一送一A+B超值 示例 `:mi01+thumbUp:` 结束 :+:", stripped);
    }

    [Fact]
    public async Task LookupStickersBatchAsync_StripsOuterColonsAndFallsBackOnlyForMissingKeys()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        using var transport = new Transport(async request =>
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body));

            if (request.RequestUri.AbsolutePath == "/sphere/stickers/lookup/batch")
            {
                using var doc = JsonDocument.Parse(body);
                var sent = doc.RootElement
                    .GetProperty("placeholders")
                    .EnumerateArray()
                    .Select(e => e.GetString()!)
                    .ToArray();

                // Mirror real Sphere behavior: colon-wrapped placeholders return sticker: null!
                Assert.All(sent, key => Assert.False(key.StartsWith(':') || key.EndsWith(':')));

                return Json("""
                    [
                      {
                        "placeholder": "mi02+party",
                        "sticker": {
                          "id": "07969749-b779-4938-a58a-1d9e79a012b7",
                          "slug": "party",
                          "name": "庆祝",
                          "image": { "id": "01M08HF19VYM79NYYSMRJ4K9PF", "mime_type": "image/webp" }
                        }
                      },
                      {
                        "placeholder": "mi01+thumbUp",
                        "sticker": null
                      }
                    ]
                    """);
            }

            if (request.RequestUri.AbsolutePath == "/sphere/stickers/lookup/mi01%2BthumbUp"
                || request.RequestUri.AbsolutePath == "/sphere/stickers/lookup/mi01+thumbUp")
            {
                return Json("""
                    {
                      "id": "18e2aa83-5f0d-4455-aef6-3f3ef9542309",
                      "slug": "thumbUp",
                      "name": "赞",
                      "image": { "id": "IohO_a_U1CkrmM7pWk4re", "mime_type": "image/webp" }
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = CreateClient(transport);
        var hits = await client.LookupStickersBatchAsync([":mi02+party:", ":mi01+thumbUp:", ":MI02+PARTY:"]);

        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.Sticker?.Image?.Id == "01M08HF19VYM79NYYSMRJ4K9PF");
        Assert.Contains(hits, h => h.Sticker?.Image?.Id == "IohO_a_U1CkrmM7pWk4re");
        Assert.Equal(2, requests.Count); // 1 batch POST + 1 fallback GET for the null item only
    }

    [Fact]
    public async Task StickerResolverService_SeedsPacksCachesResultsAndAvoidsRepeated404Lookups()
    {
        StickerLookupCache.ClearForTests();
        var batchCalls = 0;

        using var transport = new Transport(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/sphere/stickers/lookup/batch")
            {
                Interlocked.Increment(ref batchCalls);
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var keys = doc.RootElement.GetProperty("placeholders")
                    .EnumerateArray()
                    .Select(e => e.GetString()!)
                    .ToArray();

                var items = keys.Select<string, object>(k =>
                    string.Equals(k, "mi02+party", StringComparison.OrdinalIgnoreCase)
                        ? new
                        {
                            placeholder = k,
                            sticker = (object?)new
                            {
                                id = Guid.NewGuid(),
                                slug = "party",
                                name = "庆祝",
                                image = new { id = "01M08HF19VYM79NYYSMRJ4K9PF" },
                            },
                        }
                        : new { placeholder = k, sticker = (object?)null });
                return Json(JsonSerializer.Serialize(items));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var resolver = new StickerResolverService(CreateClient(transport));
        resolver.RememberPack(
            new StickerPack { Id = Guid.NewGuid(), Prefix = "mi01", Name = "咩酱" },
            [
                new SnSticker
                {
                    Id = Guid.NewGuid(),
                    Slug = "thumbUp",
                    Name = "赞",
                    Image = new SnCloudFile { Id = "IohO_a_U1CkrmM7pWk4re" },
                },
            ]);

        Assert.True(resolver.TryGetCached(":mi01+thumbUp:", out var seeded));
        Assert.Equal("IohO_a_U1CkrmM7pWk4re", seeded.FileId);
        Assert.Equal("赞", seeded.Title);

        var first = await resolver.ResolveAsync([":mi01+thumbUp:", ":mi02+party:", ":unknown+missing:"]);
        Assert.Equal(2, first.Count);
        Assert.Equal("IohO_a_U1CkrmM7pWk4re", first["mi01+thumbUp"].FileId);
        Assert.Equal("01M08HF19VYM79NYYSMRJ4K9PF", first["mi02+party"].FileId);
        Assert.Equal("庆祝", first["mi02+party"].Title);
        Assert.Equal(1, batchCalls);

        // Second call hits positive cache for mi02+party and negative cooldown for unknown+missing -> 0 network calls!
        var second = await resolver.ResolveAsync([":mi02+party:", ":unknown+missing:"]);
        Assert.Single(second);
        Assert.Equal("01M08HF19VYM79NYYSMRJ4K9PF", second["mi02+party"].FileId);
        Assert.Equal(1, batchCalls);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json"),
    };

    private static SolarApiClient CreateClient(Transport transport) =>
        new(transport, new AuthRefreshRegressionTests.Tokens(), new Device(), new AuthSessionGate());

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
        {
            BaseAddress = new Uri(SolarApiClient.BaseUrl),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            respond(request);
    }

    private sealed class Device : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("test-device");
    }
}
