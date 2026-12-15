using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class EncodedImageBudgetTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private static MemoryStream Bytes(int n) => new(new byte[n]);

    [Fact]
    public async Task PrefetchLeavesHeadroomAndPayloadStaysChargedUntilReleased()
    {
        var budget = new EncodedImageBudget(24, 8);
        using var low = new ImageLoadRegistry.Operation("ahead", WorkPriority.Low);
        using var high = new ImageLoadRegistry.Operation("visible", WorkPriority.High);
        using var first = await budget.ReadAsync(Bytes(8), 8, low, default);
        using var second = await budget.ReadAsync(Bytes(8), 8, low, default);
        var stalled = budget.ReadAsync(Bytes(1), 1, low, default);
        Assert.False(stalled.IsCompleted);
        using var visible = await budget.ReadAsync(Bytes(8), 8, high, default).WaitAsync(Timeout);
        Assert.NotNull(visible);
        first!.Dispose();
        first.Dispose();
        Assert.False(stalled.IsCompleted);
        second!.Dispose();
        using var ready = await stalled.WaitAsync(Timeout);
        Assert.NotNull(ready);
    }

    [Fact]
    public async Task CancelingABlockedReaderDoesNotChargeItOrReadFromItsStream()
    {
        var budget = new EncodedImageBudget(16, 8);
        using var low = new ImageLoadRegistry.Operation("ahead", WorkPriority.Low);
        using var held = await budget.ReadAsync(Bytes(8), 8, low, default);
        using var stop = new CancellationTokenSource();
        using var waiting = Bytes(8);
        var blocked = budget.ReadAsync(waiting, 8, low, stop.Token);
        Assert.False(blocked.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(Timeout));
        Assert.Equal(0, waiting.Position);
        held!.Dispose();
        using var next = await budget.ReadAsync(Bytes(8), 8, low, default).WaitAsync(Timeout);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task BadReadAndOversizeChunkedPayloadReturnTheirBudget()
    {
        var budget = new EncodedImageBudget(16, 8);
        using var low = new ImageLoadRegistry.Operation("ahead", WorkPriority.Low);
        await Assert.ThrowsAsync<EndOfStreamException>(() => budget.ReadAsync(Bytes(3), 8, low, default));
        Assert.Null(await budget.ReadAsync(Bytes(10), 10, low, default).WaitAsync(Timeout));
        Assert.Null(await budget.ReadAsync(Bytes(9), null, low, default).WaitAsync(Timeout));
        Assert.Null(await budget.ReadAsync(Bytes(0), null, low, default).WaitAsync(Timeout));
        using var next = await budget.ReadAsync(Bytes(5), null, low, default).WaitAsync(Timeout);
        Assert.NotNull(next);
        Assert.Equal(5, next.Memory.Length);
        using var stream = next.OpenStream();
        Assert.Equal(5, stream.Length);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task CancelingStalledBodyReleasesReservation()
    {
        var budget = new EncodedImageBudget(16, 8);
        using var low = new ImageLoadRegistry.Operation("ahead", WorkPriority.Low);
        using var stop = new CancellationTokenSource();
        using var stalled = new StalledStream();
        var reading = budget.ReadAsync(stalled, 8, low, stop.Token);
        var following = budget.ReadAsync(Bytes(8), 8, low, default);
        Assert.False(following.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Timeout));
        using var current = await following.WaitAsync(Timeout);
        Assert.NotNull(current);
    }

    [Fact]
    public async Task PromotionAppliesToTheNextAdmissionAttempt()
    {
        var budget = new EncodedImageBudget(16, 8);
        using var low = new ImageLoadRegistry.Operation("ahead", WorkPriority.Low);
        using var high = new ImageLoadRegistry.Operation("visible", WorkPriority.High);
        using var held = await budget.ReadAsync(Bytes(8), 8, high, default);
        using var visible = await budget.ReadAsync(Bytes(8), 8, high, default);
        var pending = budget.ReadAsync(Bytes(8), 8, low, default);
        Assert.False(pending.IsCompleted);
        low.Promote(WorkPriority.High);
        held!.Dispose();
        using var current = await pending.WaitAsync(Timeout);
        Assert.NotNull(current);
    }
}
