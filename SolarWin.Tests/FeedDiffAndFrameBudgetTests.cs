using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class FeedDiffAndFrameBudgetTests
{
    private sealed class FeedRow(Guid id, string label)
    {
        internal Guid Id { get; } = id;
        internal string Label { get; } = label;
    }

    private sealed class CountingSyncContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        internal int PostCount { get; private set; }
        internal bool Immediate { get; set; } = true;

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            if (Immediate)
            {
                d(state);
                return;
            }
            _queue.Enqueue((d, state));
        }

        internal void Drain()
        {
            while (_queue.Count > 0)
            {
                var (callback, state) = _queue.Dequeue();
                callback(state);
            }
        }
    }

    [Fact]
    public void PostWindowDiffEmitsNoNotificationsWhenReferencesAndOrderMatch()
    {
        var rows = new[]
        {
            new FeedRow(Guid.NewGuid(), "a"),
            new FeedRow(Guid.NewGuid(), "b"),
            new FeedRow(Guid.NewGuid(), "c"),
        };
        var items = new ObservableCollection<FeedRow>(rows);
        var events = 0;
        items.CollectionChanged += (_, _) => events++;

        var yielded = PostWindowDiff.Apply(items, rows, static r => r.Id).ToList();

        Assert.Empty(yielded);
        Assert.Equal(0, events);
        Assert.Equal(rows, items);
    }

    [Fact]
    public void PostWindowDiffReconcilesRemoveMoveReplaceAndInsertWithoutReset()
    {
        var a = new FeedRow(Guid.NewGuid(), "a");
        var b = new FeedRow(Guid.NewGuid(), "b");
        var c = new FeedRow(Guid.NewGuid(), "c");
        var d = new FeedRow(Guid.NewGuid(), "d");
        var items = new ObservableCollection<FeedRow> { a, b, c, d };

        var head = new FeedRow(Guid.NewGuid(), "head");
        var bUpdated = new FeedRow(b.Id, "b-updated");
        var tail = new FeedRow(Guid.NewGuid(), "tail");
        var next = new[] { head, c, bUpdated, tail };

        var actions = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => actions.Add(e.Action);

        var yielded = PostWindowDiff.Apply(items, next, static r => r.Id).ToList();

        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal(actions.Count, yielded.Count);
        Assert.Equal(next.Length, items.Count);
        Assert.Same(head, items[0]);
        Assert.Same(c, items[1]);
        Assert.Same(bUpdated, items[2]);
        Assert.Same(tail, items[3]);
    }

    [Fact]
    public void PostWindowDiffRemovesOverlappingDuplicateRowsFromPreviousOffsetPage()
    {
        var a = new FeedRow(Guid.NewGuid(), "a");
        var b1 = new FeedRow(Guid.NewGuid(), "b1");
        var b2 = new FeedRow(b1.Id, "b2-dup");
        var c = new FeedRow(Guid.NewGuid(), "c");
        var items = new ObservableCollection<FeedRow> { a, b1, b2, c };
        var next = new[] { a, b1, c };

        var actions = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => actions.Add(e.Action);

        var yielded = PostWindowDiff.Apply(items, next, static r => r.Id).ToList();

        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal(actions.Count, yielded.Count);
        Assert.Equal([a, b1, c], items);
    }

    [Fact]
    public void PostWindowDiffHandlesEmptyIdsAndCooperativeStopMidDiff()
    {
        var emptyOld = new FeedRow(Guid.Empty, "empty-old");
        var keep = new FeedRow(Guid.NewGuid(), "keep");
        var drop = new FeedRow(Guid.NewGuid(), "drop");
        var emptyNew = new FeedRow(Guid.Empty, "empty-new");
        var added = new FeedRow(Guid.NewGuid(), "added");
        var items = new ObservableCollection<FeedRow> { emptyOld, keep, drop };

        // Full reconcile with Guid.Empty items.
        var fullTarget = new[] { emptyNew, keep, added };
        _ = PostWindowDiff.Apply(items, fullTarget, static r => r.Id).ToList();
        Assert.Equal([emptyNew, keep, added], items);

        // Cooperative stop after the first notification leaves collection consistent.
        var freshTarget = new[] { new FeedRow(Guid.NewGuid(), "x"), new FeedRow(Guid.NewGuid(), "y") };
        var notifications = 0;
        items.CollectionChanged += (_, _) => notifications++;
        foreach (var _ in PostWindowDiff.Apply(items, freshTarget, static r => r.Id))
            break;
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task UiFrameBudgetRunsSevenFastStepsSynchronouslyThenYieldsAndResets()
    {
        // Warm up JIT before measuring the 2 ms frame slice.
        var warmup = new UiFrameBudget();
        for (var i = 0; i < 8; i++)
            await warmup.YieldIfNeededAsync(CancellationToken.None);

        var previous = SynchronizationContext.Current;
        try
        {
            // Re-sample if an external OS quantum preemption / GC pause exceeded the 2 ms slice
            // during the sub-microsecond 7-step synchronous loop on a loaded CI runner.
            var verifiedCleanRun = false;
            for (var attempt = 0; attempt < 25; attempt++)
            {
                var context = new CountingSyncContext { Immediate = true };
                SynchronizationContext.SetSynchronizationContext(context);

                var burstStart = Stopwatch.GetTimestamp();
                var budget = new UiFrameBudget();
                var firstSevenSync = true;
                for (var i = 0; i < 7; i++)
                {
                    var step = budget.YieldIfNeededAsync(CancellationToken.None);
                    if (!step.IsCompletedSuccessfully)
                    {
                        firstSevenSync = false;
                    }

                    await step;
                }

                if (Stopwatch.GetElapsedTime(burstStart) >= TimeSpan.FromMilliseconds(1.5))
                {
                    continue;
                }

                Assert.True(firstSevenSync);
                Assert.Equal(0, context.PostCount);

                await budget.YieldIfNeededAsync(CancellationToken.None);
                Assert.Equal(1, context.PostCount);

                // Counter reset after yield: next 7 fast steps stay synchronous, 8th yields again.
                var secondBurstStart = Stopwatch.GetTimestamp();
                var secondSevenSync = true;
                for (var i = 0; i < 7; i++)
                {
                    var step = budget.YieldIfNeededAsync(CancellationToken.None);
                    if (!step.IsCompletedSuccessfully)
                    {
                        secondSevenSync = false;
                    }

                    await step;
                }

                if (Stopwatch.GetElapsedTime(secondBurstStart) >= TimeSpan.FromMilliseconds(1.5))
                {
                    continue;
                }

                Assert.True(secondSevenSync);
                Assert.Equal(1, context.PostCount);

                await budget.YieldIfNeededAsync(CancellationToken.None);
                Assert.Equal(2, context.PostCount);
                verifiedCleanRun = true;
                break;
            }

            Assert.True(verifiedCleanRun, "Unable to complete a 7-step burst within 1.5 ms across 25 attempts.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task UiFrameBudgetYieldsWhenTimeSliceElapsedBeforeEightSteps()
    {
        var previous = SynchronizationContext.Current;
        var context = new CountingSyncContext { Immediate = true };
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var budget = new UiFrameBudget();
            WaitUntilFrameSliceElapsed();

            await budget.YieldIfNeededAsync(CancellationToken.None);
            Assert.Equal(1, context.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task UiFrameBudgetHonorsCancellationBeforeAndAfterYield()
    {
        var previous = SynchronizationContext.Current;
        var context = new CountingSyncContext { Immediate = false };
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var budget = new UiFrameBudget();
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await budget.YieldIfNeededAsync(new CancellationToken(canceled: true)));
            Assert.Equal(0, context.PostCount);

            // Exceed the 2 ms slice so the very next call posts to the sync context,
            // then cancel before the queued continuation resumes.
            using var stop = new CancellationTokenSource();
            WaitUntilFrameSliceElapsed();
            var pending = budget.YieldIfNeededAsync(stop.Token).AsTask();
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, context.PostCount);

            stop.Cancel();
            context.Drain();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void WaitUntilFrameSliceElapsed()
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(5))
        {
            Thread.Sleep(2);
        }
    }
}
