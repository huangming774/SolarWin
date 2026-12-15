using System.Net.WebSockets;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class WebSocketReconnectRegressionTests
{
    [Fact]
    public async Task RetriesMoreThanOnceAndExplicitDisconnectCancelsBackoff()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ws = new ChatWebSocketService(new AuthRefreshRegressionTests.Tokens(),
            (_, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new WebSocketException("test network unavailable");
            },
            async (delay, token) =>
            {
                delays.Add(delay);
                if (attempts < 3) return;
                waiting.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            });
        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync());
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ws.DisconnectAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, attempts);
        Assert.Equal(new[] { 1.5, 3.0, 6.0 }, delays.Select(x => x.TotalSeconds));
        Assert.Equal(ChatWsConnectionState.Disconnected, ws.State);
    }

    [Fact]
    public async Task DisconnectCancelsInFlightConnectInsteadOfWaitingForNetworkTimeout()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ws = new ChatWebSocketService(new AuthRefreshRegressionTests.Tokens(),
            async (_, _, token) => { entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); },
            Task.Delay);
        var connect = ws.ConnectAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ws.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Equal(ChatWsConnectionState.Disconnected, ws.State);
    }

    [Fact]
    public async Task ReconnectLoopExitsWithoutIdlePollingOnceConnected()
    {
        var attempts = 0;
        var delayCalls = 0;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpectedSecondDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var ws = new ChatWebSocketService(new AuthRefreshRegressionTests.Tokens(),
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new WebSocketException("transient disconnect");
                }

                reconnected.TrySetResult();
                return Task.CompletedTask;
            },
            (delay, _) =>
            {
                if (Interlocked.Increment(ref delayCalls) > 1)
                {
                    unexpectedSecondDelay.TrySetResult();
                }

                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync());
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(120);

        Assert.Equal(ChatWsConnectionState.Connected, ws.State);
        Assert.Equal(2, attempts);
        Assert.Equal(1, delayCalls);
        Assert.False(unexpectedSecondDelay.Task.IsCompleted);
    }
}
