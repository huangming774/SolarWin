using SolarWin.Helpers;

namespace SolarWin.Tests;

public class OfflineCacheTests
{
    [Fact]
    public void DistinctKeysThatPreviouslySanitizedIdenticallyDoNotCollide()
    {
        var prefix = Guid.NewGuid().ToString("N");
        var first = prefix + "/account";
        var second = prefix + "_account";
        try
        {
            OfflineCache.SetJson(first, "first", TimeSpan.FromMinutes(1));
            OfflineCache.SetJson(second, "second", TimeSpan.FromMinutes(1));
            Assert.True(OfflineCache.TryGetJson<string>(first, out var a));
            Assert.True(OfflineCache.TryGetJson<string>(second, out var b));
            Assert.Equal("first", a);
            Assert.Equal("second", b);
        }
        finally { OfflineCache.Remove(first); OfflineCache.Remove(second); }
    }
    [Fact]
    public void SetGet_RoundTrip()
    {
        var key = "test_" + Guid.NewGuid().ToString("N");
        try
        {
            OfflineCache.SetJson(key, new { HelloWorld = "world" }, TimeSpan.FromMinutes(5));
            Assert.True(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out var dict));
            Assert.NotNull(dict);
            Assert.Equal("world", dict!["hello_world"]);

            OfflineCache.Remove(key);
            Assert.False(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out _));

            OfflineCache.SetJson(key, new Dictionary<string, string> { ["a"] = "1" }, TimeSpan.FromHours(1));
            Assert.True(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out var got));
            Assert.NotNull(got);
            Assert.Equal("1", got!["a"]);
        }
        finally
        {
            OfflineCache.Remove(key);
        }
    }

    [Fact]
    public void Expired_NotReturnedUnlessAllowed()
    {
        var key = "exp_" + Guid.NewGuid().ToString("N");
        try
        {
            OfflineCache.SetJson(key, new Dictionary<string, string> { ["k"] = "v" }, TimeSpan.FromSeconds(-5));
            Assert.False(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out _));
            Assert.True(OfflineCache.TryGetJson<Dictionary<string, string>>(key, out var expired, allowExpired: true));
            Assert.NotNull(expired);
            Assert.Equal("v", expired!["k"]);
        }
        finally
        {
            OfflineCache.Remove(key);
        }
    }

    [Fact]
    public void StaleGenerationWriteAfterRemove_DoesNotRepublishDeletedEntry()
    {
        var key = "stale_gen_" + Guid.NewGuid().ToString("N");
        try
        {
            OfflineCache.SetJson(key, "initial", TimeSpan.FromMinutes(5));
            Assert.True(OfflineCache.TryGetJson<string>(key, out var initial));
            Assert.Equal("initial", initial);

            var generationBeforeRemove = OfflineCache.Generation;
            OfflineCache.Remove(key);
            Assert.False(OfflineCache.TryGetJson<string>(key, out _, allowExpired: true));

            // Simulate an in-flight background SetJson that captured the generation before Remove(key).
            OfflineCache.SetJson(key, "stale-after-remove", TimeSpan.FromMinutes(5), generationBeforeRemove);
            Assert.False(OfflineCache.TryGetJson<string>(key, out _, allowExpired: true));

            // Subsequent fresh writes at the new generation still publish normally.
            OfflineCache.SetJson(key, "fresh", TimeSpan.FromMinutes(5));
            Assert.True(OfflineCache.TryGetJson<string>(key, out var fresh));
            Assert.Equal("fresh", fresh);
        }
        finally
        {
            OfflineCache.Remove(key);
        }
    }
}
