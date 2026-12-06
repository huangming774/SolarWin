using SolarWin.Data;

namespace SolarWin.Tests;

public sealed class WritePumpFailureRegressionTests
{
    [Fact]
    public async Task AccountRebindWhileBatchWaitsCannotWriteToNewDatabase()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await fixture.PrepareAsync(first);
        await fixture.PrepareAsync(second);
        fixture.Bind(first);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockReady(entered);
        await using var pump = new ChatWritePump(fixture);
        await pump.EnqueueAsync(new DeleteRoomMessagesOp(Guid.NewGuid()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Bind(second);
        await pump.CompleteAndDrainAsync();
        Assert.Equal(0, pump.BatchesSucceeded);
        Assert.True(pump.BatchesFailed > 0);
    }
    [Fact]
    public async Task MigrationFailureIsCountedAsFailedAndDropped()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        fixture.Bind(Guid.NewGuid());
        fixture.FailReady();
        await using var pump = new ChatWritePump(fixture);
        await pump.EnqueueAsync(new DeleteRoomMessagesOp(Guid.NewGuid()));
        await pump.CompleteAndDrainAsync();
        Assert.Equal(0, pump.BatchesSucceeded);
        Assert.True(pump.BatchesFailed > 0);
        Assert.True(pump.DroppedTotal > 0);
    }

    [Fact]
    public async Task UnboundBatchIsFailedAndDroppedInsteadOfSuccessful()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        await using var pump = new ChatWritePump(fixture);
        await pump.EnqueueAsync(new DeleteRoomMessagesOp(Guid.NewGuid()));
        await pump.CompleteAndDrainAsync();
        Assert.Equal(0, pump.BatchesSucceeded);
        Assert.Equal(1, pump.BatchesFailed);
        Assert.Equal(1, pump.DroppedTotal);
        Assert.Equal(1, pump.BatchFailureRate);
    }

    [Fact]
    public async Task DisposedPumpCannotRestartFromLateProducer()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var pump = new ChatWritePump(fixture);
        await pump.DisposeAsync();
        await pump.EnqueueAsync(new DeleteRoomMessagesOp(Guid.NewGuid()));
        Assert.Equal(0, pump.EnqueuedTotal);
        Assert.Equal(1, pump.DroppedTotal);
        Assert.Equal(0, pump.QueueDepth);
    }
}
