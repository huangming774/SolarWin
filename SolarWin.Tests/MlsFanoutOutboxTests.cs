using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class MlsFanoutOutboxTests
{
    [Fact]
    public async Task InterruptedFanoutResumesTheSameCiphertextAfterRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "solarwin-mls-outbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "member-add-outbox.json");
        var commit = new byte[] { 1, 2, 3, 9 };
        var welcome = new byte[] { 4, 5, 6 };
        var pending = new MlsFanoutOutbox.Pending
        {
            OperationId = "op-41",
            GroupId = "group-7",
            Epoch = 8,
            Commit = commit,
            Welcome = welcome,
            Targets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["11111111-1111-1111-1111-111111111111"] = ["device-b"],
            },
        };

        var first = new MlsFanoutOutbox(path);
        var attempts = 0;
        var kept = await first.SendOrKeepAsync(pending, (_, _) =>
        {
            attempts++;
            throw new HttpRequestException("network down after local commit");
        }, CancellationToken.None);

        Assert.False(kept);
        Assert.Equal(1, attempts);

        var restarted = new MlsFanoutOutbox(path);
        var resumed = restarted.FindByGroup("group-7");
        Assert.NotNull(resumed);
        Assert.Equal(commit, resumed!.Commit);
        Assert.Equal(welcome, resumed.Welcome);
        Assert.Equal("op-41", resumed.OperationId);

        byte[]? sentCommit = null;
        var delivered = await restarted.SendOrKeepAsync(resumed, (item, _) =>
        {
            sentCommit = item.Commit;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(delivered);
        Assert.Equal(commit, sentCommit);
        Assert.Null(new MlsFanoutOutbox(path).FindByGroup("group-7"));
        Directory.Delete(directory, recursive: true);
    }
}
