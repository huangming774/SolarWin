using SolarWin.Data;

namespace SolarWin.Tests;

public sealed class DatabaseFileCleanupTests
{
    [Fact]
    public void LockedDatabaseFileIsReportedAsStillPresent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "solarwin-db-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "account.db");
        File.WriteAllText(database, "sqlite-bytes");
        using (new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(DatabaseFileCleanup.TryDeleteAll(database, database + "-wal", database + "-shm"));
            Assert.True(File.Exists(database));
        }

        Assert.True(DatabaseFileCleanup.TryDeleteAll(database, database + "-wal", database + "-shm"));
        Assert.False(File.Exists(database));
        Directory.Delete(directory, recursive: true);
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public void LockedSidecarPreservesTheEntireDatabase(string lockedSuffix)
    {
        var directory = Path.Combine(Path.GetTempPath(), "solarwin-db-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "account.db");
        string[] paths = [database, database + "-wal", database + "-shm"];
        try
        {
            foreach (var path in paths) File.WriteAllText(path, Path.GetFileName(path));
            using (new FileStream(database + lockedSuffix, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(DatabaseFileCleanup.TryDeleteAll(paths));
                Assert.All(paths, path => Assert.True(File.Exists(path)));
            }
            foreach (var path in paths) Assert.Equal(Path.GetFileName(path), File.ReadAllText(path));

            Assert.True(DatabaseFileCleanup.TryDeleteAll(paths));
            Assert.All(paths, path => Assert.False(File.Exists(path)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
