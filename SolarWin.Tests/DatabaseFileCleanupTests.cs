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
}
