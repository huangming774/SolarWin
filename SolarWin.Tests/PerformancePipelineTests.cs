using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class PerformancePipelineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task LastWaiterCanRebindWithoutAwaitingCanceledDecode()
    {
        var registry = new ImageLoadRegistry();
        using var cancel = new CancellationTokenSource();
        var draining = Gate();
        var ready = Gate();
        var starts = 0;
        ImageLoadRegistry.Operation? previous = null;
        var old = registry.RunAsync("pic", WorkPriority.Low, async op =>
        {
            previous = op;
            await draining.Task;
            return true;
        }, cancel.Token);

        async Task<bool> Next(ImageLoadRegistry.Operation op)
        {
            starts++;
            await ready.Task;
            return !op.Token.IsCancellationRequested;
        }

        cancel.Cancel();
        var rebound = registry.RunAsync("pic", WorkPriority.High, Next, default);
        Assert.Equal(1, starts);
        Assert.True(previous!.Token.IsCancellationRequested);
        draining.SetResult();
        Assert.False(await previous.Completion.Task.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        var follower = registry.RunAsync("pic", WorkPriority.Normal, Next, default);
        ready.SetResult();
        Assert.True(await rebound.WaitAsync(Timeout));
        Assert.True(await follower.WaitAsync(Timeout));
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task CancelingPrefetchLeavesVisibleWaiterAndPromotesLaterStages()
    {
        var registry = new ImageLoadRegistry();
        using var first = new BoundedPriorityWorkQueue(1, maxLowPriorityConcurrency: 0);
        using var next = new BoundedPriorityWorkQueue(1, maxLowPriorityConcurrency: 0);
        using var prefetch = new CancellationTokenSource();
        var finish = Gate();
        var starts = 0;
        async Task<bool> Load(ImageLoadRegistry.Operation op)
        {
            starts++;
            await op.RunStageAsync(first, _ => Task.FromResult(1));
            await finish.Task;
            return await op.RunStageAsync(next, ct => Task.FromResult(!ct.IsCancellationRequested));
        }

        var offscreen = registry.RunAsync("row", WorkPriority.Low, Load, prefetch.Token);
        Assert.Equal(1, first.PendingCount);
        var visible = registry.RunAsync("row", WorkPriority.High, Load, default);
        prefetch.Cancel();
        finish.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => offscreen);
        Assert.True(await visible.WaitAsync(Timeout));
        Assert.Equal(1, first.PromotedCount);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task CancelAllRetiresWorkEvenWhenDecoderIgnoresItsToken()
    {
        var registry = new ImageLoadRegistry();
        var end = Gate();
        var first = registry.RunAsync("key", WorkPriority.High, async _ =>
        {
            await end.Task;
            return true;
        }, default);
        registry.CancelAll();
        Assert.True(await registry.RunAsync("key", WorkPriority.High, _ => Task.FromResult(true), default));
        end.SetResult();
        Assert.False(await first.WaitAsync(Timeout));
    }

    [Fact]
    public async Task BlockedDownloadDoesNotHoldDecodeOrUploadWorker()
    {
        var registry = new ImageLoadRegistry();
        using var download = new BoundedPriorityWorkQueue(1);
        using var decode = new BoundedPriorityWorkQueue(1);
        using var upload = new BoundedPriorityWorkQueue(1);
        var started = Gate();
        var finish = Gate();
        var network = registry.RunAsync("uncached", WorkPriority.High, op =>
            op.RunStageAsync(download, async _ =>
            {
                started.SetResult();
                await finish.Task;
                return true;
            }), default);
        await started.Task.WaitAsync(Timeout);
        var cached = registry.RunAsync("cached", WorkPriority.High, async op =>
        {
            var pixels = await op.RunStageAsync(decode, _ => Task.FromResult(42));
            return await op.RunStageAsync(upload, _ => Task.FromResult(pixels == 42));
        }, default);
        try
        {
            Assert.True(await cached.WaitAsync(Timeout));
            Assert.False(network.IsCompleted);
        }
        finally { finish.TrySetResult(); }
        Assert.True(await network.WaitAsync(Timeout));
    }

    [Fact]
    public void SimpleTextScanKeepsRichContentAndEmptyPlaceholders()
    {
        static PreparedMessageText Prepare(string raw, string type = "text")
            => MessagePrepPipeline.PrepareSingle(new SnChatMessage { Content = raw, Type = type });

        var ordinary = Prepare("  欢迎 + 1 🚀  ");
        Assert.Equal("  欢迎 + 1 🚀  ", ordinary.DisplayContent);
        Assert.True(ordinary.HasText);
        Assert.Empty(ordinary.StickerPlaceholders);
        Assert.Empty(ordinary.FencedCodeBlocks);
        Assert.Null(ordinary.LinkPreviewUrl);
        Assert.Single(Prepare("内容 :demo+smile:").StickerPlaceholders);
        Assert.NotNull(Prepare("https://example.com").LinkPreviewUrl);
        Assert.Single(Prepare("```cs\nvar x = 1;\n```").FencedCodeBlocks);
        Assert.True(Prepare("", "sticker").IsStickerOnly);
        Assert.False(Prepare(" ", "image").HasText);
    }

    [Fact]
    public void FitProtectsTallImagesAndNeverEnlarges()
    {
        Assert.Equal((300u, 240u), ImageDecodePolicy.Fit(300, 240, 640));
        Assert.Equal((640u, 480u), ImageDecodePolicy.Fit(1600, 1200, 640));
        Assert.Throws<InvalidDataException>(() => ImageDecodePolicy.Fit(0, 1, 640));
        uint[] lengths = [1, 37, 640, 1153, 4096, 8192, 150000, uint.MaxValue];
        foreach (var w in lengths)
        foreach (var h in lengths)
        {
            var (x, y) = ImageDecodePolicy.Fit(w, h, 1440);
            Assert.InRange(x, 1u, Math.Min(w, 1440u));
            Assert.InRange(y, 1u, Math.Min(h, (uint)ImageDecodePolicy.MaxSide));
            Assert.InRange((long)x * y, 1L, (long)ImageDecodePolicy.MaxPixels);
        }
    }

    [Fact]
    public void PredictionSkipsJitterCapsDistanceAndCancelsReversalAndJumps()
    {
        var p = new ScrollPrediction();
        p.Reset(0, 0);
        Assert.Equal(default, p.Sample(14, 600, 0, 12, 50));
        Assert.Equal((1, 16, false), p.Sample(400, 600, 7, 20, 100));
        Assert.Equal(default, p.Sample(420, 600, 7, 20, 155));
        Assert.Equal((-1, 16, true), p.Sample(120, 600, 2, 14, 210));
        Assert.Equal((0, 0, true), p.Sample(5200, 600, 82, 88, 280));
        Assert.Equal((1, 1, false), p.Sample(5600, 600, 89, 91, 340));
    }

    [Fact]
    public async Task EchoesAreImmediateWhileNetworkIsSerializedAcrossFailure()
    {
        var queue = new RoomSendQueue();
        var key = new RoomSendQueue.Key(Guid.NewGuid(), 1, Guid.NewGuid());
        var started = Gate();
        var release = Gate();
        var echoes = new List<int>();
        var submissions = new List<int>();
        Task Enqueue(int n)
        {
            Assert.True(queue.TryEnqueue(key, () =>
            {
                echoes.Add(n);
                return Task.CompletedTask;
            }, async () =>
            {
                submissions.Add(n);
                if (n == 1) { started.SetResult(); await release.Task; }
                if (n == 2) throw new InvalidOperationException();
            }, out var done));
            return done;
        }

        var a = Enqueue(1);
        var b = Enqueue(2);
        var c = Enqueue(3);
        await started.Task.WaitAsync(Timeout);
        Assert.Equal([1, 2, 3], echoes);
        Assert.Equal([1], submissions);
        release.SetResult();
        await a.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.WaitAsync(Timeout));
        await c.WaitAsync(Timeout);
        Assert.Equal([1, 2, 3], submissions);
    }

    [Fact]
    public async Task QueueLimitOnlyBlocksTheSameAccountSessionAndRoom()
    {
        var queue = new RoomSendQueue(1);
        var key = new RoomSendQueue.Key(Guid.NewGuid(), 1, Guid.NewGuid());
        var held = Gate();
        static Task NoOp() => Task.CompletedTask;
        Assert.True(queue.TryEnqueue(key, NoOp, () => held.Task, out var first));
        Assert.False(queue.TryEnqueue(key, () => throw new Exception(), NoOp, out _));
        foreach (var other in new[] { key with { Session = 2 }, key with { Account = Guid.NewGuid() },
                     key with { Room = Guid.NewGuid() } })
        {
            Assert.True(queue.TryEnqueue(other, NoOp, NoOp, out var separate));
            await separate.WaitAsync(Timeout);
        }
        held.SetResult();
        await first.WaitAsync(Timeout);
        Assert.True(queue.TryEnqueue(key, NoOp, NoOp, out var last));
        await last.WaitAsync(Timeout);
    }
}
