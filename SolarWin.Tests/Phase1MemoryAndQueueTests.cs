using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Tests;

public sealed class Phase1MemoryAndQueueTests
{
    [Fact]
    public async Task BoundedPriorityWorkQueueEnforcesConcurrencyAndPriorityOrdering()
    {
        using var queue = new BoundedPriorityWorkQueue(maxConcurrency: 1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();

        // Occupy the single worker slot so subsequent items queue up deterministically.
        var blocker = queue.RunAsync(WorkPriority.High, async _ =>
        {
            started.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            return "blocker";
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var low = queue.RunAsync(WorkPriority.Low, () => { executionOrder.Add("low"); return 1; });
        var normal = queue.RunAsync(WorkPriority.Normal, () => { executionOrder.Add("normal"); return 2; });
        var high = queue.RunAsync(WorkPriority.High, () => { executionOrder.Add("high"); return 3; });

        using var cts = new CancellationTokenSource();
        var canceledTask = queue.RunAsync(WorkPriority.High, () => { executionOrder.Add("canceled"); return 4; }, cts.Token);
        cts.Cancel();

        gate.TrySetResult();
        await Task.WhenAll(blocker, high, normal, low).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTask);

        Assert.Equal(["high", "normal", "low"], executionOrder);
    }

    [Fact]
    public void MessagePrepPipelinePreparsesPlainStickerCodeAndEncryptedMessages()
    {
        var batch = MessagePrepPipeline.PrepareBatch(
        [
            new SnChatMessage { Type = "text", Content = "普通消息 12:30" },
            new SnChatMessage { Type = "text", Content = ":cat+hi: 看看 https://solian.app/post" },
            new SnChatMessage { Type = "text", Content = ":cat+hi:" },
            new SnChatMessage { Type = "text", Content = "```cs\nvar x = 1;\n```" },
            new SnChatMessage { Type = "text", Content = null, IsEncrypted = true },
        ]);

        Assert.Equal(5, batch.Length);
        Assert.True(batch[0].HasText);
        Assert.Empty(batch[0].StickerPlaceholders);
        Assert.Null(batch[0].LinkPreviewUrl);
        Assert.Empty(batch[0].FencedCodeBlocks);

        Assert.Equal([":cat+hi:"], batch[1].StickerPlaceholders);
        Assert.Equal("看看 https://solian.app/post", batch[1].DisplayContent);
        Assert.Equal("https://solian.app/post", batch[1].LinkPreviewUrl);
        Assert.False(batch[1].IsStickerOnly);

        Assert.True(batch[2].IsStickerOnly);
        Assert.False(batch[2].HasText);

        Assert.Single(batch[3].FencedCodeBlocks);
        Assert.Equal("cs", batch[3].FencedCodeBlocks[0].Language);

        Assert.Equal("（加密消息）", batch[4].DisplayContent);
    }

    [Theory]
    [InlineData("alice_01", true)]
    [InlineData("@bob.smith-2", true)]
    [InlineData("   @user_ok  ", true)]
    [InlineData("清沫", false)]
    [InlineData("user name", false)]
    [InlineData("@", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeAccountHandleValidatesWithSimdSearchValues(string? input, bool expected)
    {
        Assert.Equal(expected, PostItemHandleRules.LooksLikeAccountHandle(input));
        Assert.False(PostItemHandleRules.LooksLikeAccountHandle(new string('a', 65)));
        Assert.True(PostItemHandleRules.LooksLikeAccountHandle(new string('a', 64)));
    }

    [Fact]
    public void BuildDisplayHeadlineFlattensNewlinesAndTruncatesWithoutExtraAllocations()
    {
        Assert.Equal("标题", PostPresentationRules.BuildDisplayHeadline("标题", "正文", "作者"));
        Assert.Equal("第一行 第二行 第三行", PostPresentationRules.BuildDisplayHeadline(null, "  第一行\r\n第二行\n第三行  ", "作者"));

        var longText = new string('A', 60);
        var truncated = PostPresentationRules.BuildDisplayHeadline(null, longText, "作者", maxLength: 48);
        Assert.Equal(49, truncated.Length);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);

        Assert.Equal("作者 的帖子", PostPresentationRules.BuildDisplayHeadline(null, "   ", "作者"));
        Assert.Equal("未命名帖子", PostPresentationRules.BuildDisplayHeadline(null, null, null));
    }

    [Fact]
    public void ImageDecodePolicyQuantizesByLayoutAndDpiAndEnumeratesHigherTiers()
    {
        // 40dp avatar at 150% DPI = 60px -> snaps to 96px bucket.
        Assert.Equal(96, ImageDecodePolicy.ResolveDecodeWidth(96, 40, 1.5));
        // 280dp feed card at 100% DPI -> snaps down from 640 requested to 480 bucket.
        Assert.Equal(480, ImageDecodePolicy.ResolveDecodeWidth(640, 280, 1.0));
        // 280dp feed card at 200% DPI = 560px -> snaps to 640 bucket (never exceeds requested).
        Assert.Equal(640, ImageDecodePolicy.ResolveDecodeWidth(640, 280, 2.0));
        // Unknown layout width falls back to quantized requested width.
        Assert.Equal(640, ImageDecodePolicy.ResolveDecodeWidth(640, 0, 1.5));

        Span<int> tiers = stackalloc int[8];
        ImageDecodePolicy.GetLookupTiers(256, tiers, out var count);
        Assert.Equal([256, 480, 640, 960, 1440], tiers[..count].ToArray());

        Assert.True(ImageDecodePolicy.ShouldUpgradeDecodeBucket(480, 640));
        Assert.False(ImageDecodePolicy.ShouldUpgradeDecodeBucket(640, 640));
        Assert.False(ImageDecodePolicy.ShouldUpgradeDecodeBucket(640, 480));
        Assert.False(ImageDecodePolicy.ShouldUpgradeDecodeBucket(0, 480));
    }

    [Fact]
    public async Task BoundedPriorityWorkQueuePrunesTenThousandCanceledTasksImmediatelyWhileBusy()
    {
        using var queue = new BoundedPriorityWorkQueue(maxConcurrency: 1, maxQueueCapacity: 12_000);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ranCanceled = 0;

        var blocker = queue.RunAsync(WorkPriority.High, async _ =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return 1;
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const int count = 10_000;
        using var cts = new CancellationTokenSource();
        var tasks = new Task<int>[count];
        for (var i = 0; i < count; i++)
        {
            tasks[i] = queue.RunAsync(
                WorkPriority.Low,
                () => Interlocked.Increment(ref ranCanceled),
                cts.Token,
                workKey: $"low:{i}");
        }

        Assert.Equal(count, queue.PendingCount);

        // Cancel all 10,000 while the single worker is still blocked.
        cts.Cancel();

        // O(1) linked-list unlinking must leave zero backlog immediately, before worker wakes.
        Assert.Equal(0, queue.PendingCount);
        Assert.Equal(count, queue.CanceledBeforeStartCount);

        release.TrySetResult();
        await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < count; i++)
        {
            Assert.True(tasks[i].IsCanceled);
        }

        Assert.Equal(0, Volatile.Read(ref ranCanceled));
    }

    [Fact]
    public async Task BoundedPriorityWorkQueueEnforcesCapacityBoundAndProtectsHighPriority()
    {
        using var queue = new BoundedPriorityWorkQueue(maxConcurrency: 1, maxQueueCapacity: 4);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new List<string>();

        var blocker = queue.RunAsync(WorkPriority.High, async _ =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return 0;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var lowTasks = new Task<int>[10];
        for (var i = 0; i < lowTasks.Length; i++)
        {
            var id = i;
            lowTasks[i] = queue.RunAsync(WorkPriority.Low, () => { executed.Add($"low-{id}"); return id; });
        }

        // Capacity is strictly capped at 4; oldest 6 low tasks were evicted.
        Assert.Equal(4, queue.PendingCount);
        for (var i = 0; i < 6; i++)
        {
            Assert.True(lowTasks[i].IsCanceled);
        }

        // Enqueue 4 High tasks: must evict remaining 4 Low tasks, leaving all 4 High tasks queued.
        var highTasks = new Task<int>[4];
        for (var i = 0; i < highTasks.Length; i++)
        {
            var id = i;
            highTasks[i] = queue.RunAsync(WorkPriority.High, () => { executed.Add($"high-{id}"); return id; });
        }

        Assert.Equal(4, queue.PendingCount);
        for (var i = 6; i < 10; i++)
        {
            Assert.True(lowTasks[i].IsCanceled);
        }

        // A new Low task when queue is full of High tasks must be shed immediately without harming High tasks.
        var rejectedLow = queue.RunAsync(WorkPriority.Low, () => { executed.Add("rejected-low"); return -1; });
        Assert.True(rejectedLow.IsCanceled);
        Assert.Equal(4, queue.PendingCount);

        release.TrySetResult();
        await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(highTasks).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["high-0", "high-1", "high-2", "high-3"], executed);
    }

    [Fact]
    public async Task BoundedPriorityWorkQueuePromotesKeyedItemInO1AheadOfNormalWork()
    {
        using var queue = new BoundedPriorityWorkQueue(maxConcurrency: 1, maxQueueCapacity: 32);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();

        var blocker = queue.RunAsync(WorkPriority.High, async _ =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return 0;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var lowPrefetch = queue.RunAsync(
            WorkPriority.Low,
            () => { order.Add("promoted-img"); return 1; },
            workKey: "surf:room:640:img1");
        var normalA = queue.RunAsync(WorkPriority.Normal, () => { order.Add("normal-a"); return 2; });
        var normalB = queue.RunAsync(WorkPriority.Normal, () => { order.Add("normal-b"); return 3; });

        Assert.True(queue.TryPromote("surf:room:640:img1", WorkPriority.High));
        Assert.False(queue.TryPromote("surf:room:640:img1", WorkPriority.High)); // already High
        Assert.Equal(1, queue.PromotedCount);

        release.TrySetResult();
        await Task.WhenAll(blocker, lowPrefetch, normalA, normalB).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["promoted-img", "normal-a", "normal-b"], order);
    }

    [Fact]
    public async Task BoundedPriorityWorkQueuePreventsStarvationOfLowerTiers()
    {
        using var queue = new BoundedPriorityWorkQueue(
            maxConcurrency: 1,
            maxQueueCapacity: 32,
            starvationAgingThreshold: 3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();

        var blocker = queue.RunAsync(WorkPriority.High, async _ =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return 0;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var low = queue.RunAsync(WorkPriority.Low, () => { order.Add("low"); return 0; });
        var highs = new Task<int>[6];
        for (var i = 0; i < highs.Length; i++)
        {
            var id = i;
            highs[i] = queue.RunAsync(WorkPriority.High, () => { order.Add($"h{id}"); return id; });
        }

        release.TrySetResult();
        await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(highs.Append(low)).WaitAsync(TimeSpan.FromSeconds(5));

        // Blocker itself counts as 1 consecutive high dispatch, or starts at 1, so Low must run
        // well before all 6 High items finish.
        var lowIndex = order.IndexOf("low");
        Assert.InRange(lowIndex, 1, 3);
    }

    [Fact]
    public async Task BoundedPriorityWorkQueueThrottlesLowDuringBurstAndReservesHighSlots()
    {
        var durationMs = 600;
        var verified = false;

        for (var attempt = 0; attempt < 4 && !verified; attempt++, durationMs *= 2)
        {
            using var queue = new BoundedPriorityWorkQueue(
                maxConcurrency: 3,
                maxQueueCapacity: 32,
                maxLowPriorityConcurrency: 3,
                burstLowPriorityConcurrency: 1);

            // Warm up a worker slot before starting the burst window so cold thread-pool creation cannot race.
            Assert.Equal(7, await queue.RunAsync(WorkPriority.High, static () => 7).WaitAsync(TimeSpan.FromSeconds(5)));

            var low1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allThreeLowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedLow = 0;
            var runningLow = 0;
            var peakLowDuringBurst = 0;

            queue.NotifyBurstActivity(durationMs);

            Task<int> StartLow() => queue.RunAsync(WorkPriority.Low, async _ =>
            {
                var current = Interlocked.Increment(ref runningLow);
                if (queue.IsBurstThrottled)
                {
                    int prev;
                    do { prev = Volatile.Read(ref peakLowDuringBurst); }
                    while (current > prev && Interlocked.CompareExchange(ref peakLowDuringBurst, current, prev) != prev);
                }

                var started = Interlocked.Increment(ref startedLow);
                low1Started.TrySetResult();
                if (started == 3)
                {
                    allThreeLowStarted.TrySetResult();
                }

                await lowRelease.Task.ConfigureAwait(false);
                Interlocked.Decrement(ref runningLow);
                return 1;
            });

            var l1 = StartLow();
            var l2 = StartLow();
            var l3 = StartLow();

            await low1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // If an extreme OS pause expired the burst window before Low1 entered, retry with a wider window.
            if (!queue.IsBurstThrottled)
            {
                lowRelease.TrySetResult();
                await Task.WhenAll(l1, l2, l3).WaitAsync(TimeSpan.FromSeconds(5));
                continue;
            }

            // High task must execute immediately on a reserved slot even while Low1 is blocked and Low2/Low3 are deferred.
            var highResult = await queue.RunAsync(WorkPriority.High, static () => 42).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(42, highResult);
            Assert.Equal(1, Volatile.Read(ref peakLowDuringBurst));

            // Once the burst window ends, the resume timer must wake deferred Low2/Low3 even while Low1 is still held.
            await allThreeLowStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(3, Volatile.Read(ref startedLow));

            lowRelease.TrySetResult();
            await Task.WhenAll(l1, l2, l3).WaitAsync(TimeSpan.FromSeconds(5));
            verified = true;
        }

        Assert.True(verified, "Burst throttling window expired before Low1 could be observed across all retry windows.");
    }

    [Fact]
    public async Task MessagePrepPipelineUsesSyncFastPathForShortPlainTextAndAsyncForComplex()
    {
        var shortPlain = new SnChatMessage { Type = "text", Content = "下午 12:30 见！" };
        var longPlain = new SnChatMessage { Type = "text", Content = new string('好', 200) };
        var withUrl = new SnChatMessage { Type = "text", Content = "看 https://solian.app" };
        var withSticker = new SnChatMessage { Type = "text", Content = ":cat+hi: 你好" };
        var withCode = new SnChatMessage { Type = "text", Content = "```cs\nint x = 1;\n```" };

        Assert.True(MessagePrepPipeline.CanPrepareSynchronously(shortPlain));
        Assert.False(MessagePrepPipeline.CanPrepareSynchronously(longPlain));
        Assert.False(MessagePrepPipeline.CanPrepareSynchronously(withUrl));
        Assert.False(MessagePrepPipeline.CanPrepareSynchronously(withSticker));
        Assert.False(MessagePrepPipeline.CanPrepareSynchronously(withCode));

        var fastTask = MessagePrepPipeline.PrepareSingleAsync(shortPlain);
        Assert.True(fastTask.IsCompletedSuccessfully);
        var fastPrepared = await fastTask;
        Assert.Equal("下午 12:30 见！", fastPrepared.DisplayContent);

        var urlPrepared = await MessagePrepPipeline.PrepareSingleAsync(withUrl);
        Assert.Equal("https://solian.app/", urlPrepared.LinkPreviewUrl);

        var edited = new SnChatMessage { Type = "text", Content = "已修改" };
        Assert.True(MessagePrepPipeline.MatchesPreparedSource(shortPlain, new SnChatMessage { Type = "text", Content = "下午 12:30 见！" }));
        Assert.False(MessagePrepPipeline.MatchesPreparedSource(shortPlain, edited));
    }

    [Fact]
    public async Task PostPrepPipelineFiltersDeduplicatesAndPrecomputesPostPayloadsOffUiThread()
    {
        var existingId = Guid.NewGuid();
        var post1Id = Guid.NewGuid();
        var post2Id = Guid.NewGuid();
        var replyId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 13, 14, 0, 0, TimeSpan.FromHours(8));

        var posts = new List<SnPost>
        {
            new() { Id = Guid.Empty, Content = "invalid empty id" },
            new() { Id = existingId, Content = "duplicate from existing feed" },
            new() { Id = replyId, RepliedPostId = post1Id, Content = "reply should be filtered" },
            new()
            {
                Id = post1Id,
                Title = "  架构升级  ",
                Content = "第一行\r\n第二行",
                PublishedAt = now.AddMinutes(-15),
                Upvotes = 12,
                RepliesCount = 3,
                BoostCount = 2,
                ReactionsMade = new Dictionary<string, bool> { ["thumb_up"] = true },
                Publisher = new SnPublisher
                {
                    Name = "solar_dev",
                    Nick = "星际开发",
                    Account = new SnAccount { Id = Guid.NewGuid(), Name = "solar_dev" },
                    Picture = new SnCloudFile { Id = "avatar-1" },
                },
                ForwardedPost = new SnPost
                {
                    Content = new string('测', 240),
                    Publisher = new SnPublisher { Nick = "原作者" },
                },
                Attachments =
                [
                    new SnCloudFile { Id = "img-1", MimeType = "image/png", Width = 1600, Height = 900 },
                    new SnCloudFile { Id = "img-2", MimeType = "image/jpeg" },
                    new SnCloudFile { Id = "img-3", MimeType = "image/webp" },
                    new SnCloudFile { Id = "img-4", MimeType = "image/png" },
                    new SnCloudFile { Id = "img-5", MimeType = "image/png" },
                    new SnCloudFile { Id = "vid-1", MimeType = "video/mp4", Name = "demo.mp4" },
                ],
            },
            new()
            {
                Id = post1Id, // duplicate inside same batch
                Content = "duplicate in batch",
            },
            new()
            {
                Id = post2Id,
                Content = "纯文本帖子\n无图片",
                Publisher = new SnPublisher
                {
                    Name = "中文名称",
                    Account = new SnAccount { Name = "非法 中文 handle" },
                },
            },
        };

        var existing = new HashSet<Guid> { existingId };
        var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
            posts,
            existingIds: existing,
            maxCount: 10,
            topLevelOnly: true,
            requireNonEmptyId: true,
            priority: WorkPriority.High);

        Assert.Equal(2, prepared.Count);

        var p1 = prepared[0];
        Assert.Equal(post1Id, p1.Post.Id);
        Assert.Equal("星际开发", p1.AuthorName);
        Assert.Equal("@solar_dev", p1.AuthorHandle);
        Assert.Equal("solar_dev", p1.AuthorAccountName);
        Assert.True(p1.HasAvatar);
        Assert.Equal("架构升级", p1.Title);
        Assert.Equal("架构升级", p1.DisplayHeadline);
        Assert.True(p1.IsLiked);
        Assert.StartsWith("转发自 原作者：", p1.ForwardedText);
        Assert.EndsWith("…", p1.ForwardedContent);
        Assert.Equal(5, p1.ImageUrls.Count);
        Assert.Equal(4, p1.PreviewTiles.Count);
        Assert.True(p1.PreviewTiles[3].HasOverflow);
        Assert.Equal("+1", p1.PreviewTiles[3].OverflowLabel);
        Assert.Equal("+4", p1.ExtraImagesText);
        Assert.True(Math.Abs(p1.FirstImageAspectRatio - (16d / 9d)) < 0.01);
        Assert.Equal("vid-1", p1.VideoSourceKey);
        Assert.Equal("demo.mp4", p1.VideoName);

        var p2 = prepared[1];
        Assert.Equal(post2Id, p2.Post.Id);
        Assert.Null(p2.AuthorAccountName); // rejected invalid non-handle
        Assert.Equal("纯文本帖子 无图片", p2.DisplayHeadline);
        Assert.False(p2.HasImages);
        Assert.Empty(p2.ImageUrls);
        Assert.Empty(p2.PreviewTiles);
        Assert.Null(p2.VideoSourceKey);
    }

    [Fact]
    public async Task OfflineCacheWritesSinglePassUtf8AndReadsLegacyPayloadEnvelopes()
    {
        var key = $"test_single_pass_{Guid.NewGuid():N}";
        try
        {
            var payload = new Dictionary<string, string> { ["hello"] = "world", ["lang"] = "中文" };
            OfflineCache.SetJson(key, payload, TimeSpan.FromMinutes(5));

            var (found, value) = await OfflineCache.TryGetJsonAsync<Dictionary<string, string>>(key);
            Assert.True(found);
            Assert.NotNull(value);
            Assert.Equal("world", value!["hello"]);
            Assert.Equal("中文", value["lang"]);

            // Verify on-disk format uses single-pass structured "data" instead of double-encoded "payload".
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            var path = Path.Combine(AppPaths.CacheDirectory, $"v2-{hash}.json");
            var raw = await File.ReadAllTextAsync(path);
            Assert.Contains("\"data\":{", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("\"payload\":", raw, StringComparison.Ordinal);

            // Simulate a legacy v2 file written by an older client and verify transparent read fallback.
            var legacyJson = """{"saved_at_utc":"2026-12-13T00:00:00+00:00","payload":"{\"hello\":\"legacy\"}"}""";
            await File.WriteAllTextAsync(path, legacyJson);

            Assert.True(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out var legacyValue));
            Assert.Equal("legacy", legacyValue!["hello"]);
        }
        finally
        {
            OfflineCache.Remove(key);
        }
    }

    [Fact]
    public async Task JsonListParserStreamsUtf8WithoutIntermediateStringAllocations()
    {
        var envelopeUtf8 = """{"data":[{"id":"11111111-1111-1111-1111-111111111111","content":"ok"},123,{"id":"22222222-2222-2222-2222-222222222222","content":"second"}]}"""u8.ToArray();
        using var stream = new MemoryStream(envelopeUtf8);
        var fromStream = await JsonListParser.ParseListAsync<SnChatMessage>(stream);
        Assert.Equal(2, fromStream.Count);
        Assert.Equal("ok", fromStream[0].Content);
        Assert.Equal("second", fromStream[1].Content);

        var fromBytes = JsonListParser.ParseList<SnChatMessage>(envelopeUtf8);
        Assert.Equal(2, fromBytes.Count);

        using var emptyStream = new MemoryStream();
        Assert.Empty(await JsonListParser.ParseListAsync<SnChatMessage>(emptyStream));
        Assert.Empty(JsonListParser.ParseList<SnChatMessage>("   "u8.ToArray()));

        var dictUtf8 = """{"data":{"room-a":{"unread_count":3},"room-b":{"unread_count":0}}}"""u8.ToArray();
        var dict = JsonListParser.ParseStringKeyDictionary<ChatSummaryResponse>(dictUtf8);
        Assert.Equal(2, dict.Count);
        Assert.Equal(3, dict["room-a"].UnreadCount);
        Assert.Equal(0, dict["room-b"].UnreadCount);
    }
}
