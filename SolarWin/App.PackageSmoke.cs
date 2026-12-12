using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SolarWin.Data;
using SolarWin.Data.Entities;

namespace SolarWin;

public partial class App
{
    private static async Task<int> RunPackageSmokeAsync()
    {
        var outputDirectory = Environment.GetEnvironmentVariable("SOLARWIN_PACKAGE_SMOKE_DIRECTORY");
        if (outputDirectory is null || !Directory.Exists(outputDirectory)) return 1;

        string? sqliteVersion = null;
        string? error = null;
        try
        {
            Window = new MainWindow();
            DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (WindowHandle == 0)
            {
                throw new InvalidOperationException("WinUI did not create the main window.");
            }

            Window.Activate();

            var databasePath = Path.Combine(outputDirectory, $"smoke-{Guid.NewGuid():N}.db");
            var options = new DbContextOptionsBuilder<SolarWinDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString())
                .AddInterceptors(new SqliteWalConnectionInterceptor())
                .Options;
            var messageId = Guid.NewGuid();
            const string content = "package smoke message";
            await using (var db = new SolarWinDbContext(options))
            {
                await db.Database.MigrateAsync().ConfigureAwait(false);
                db.Messages.Add(new ChatMessageEntity
                {
                    RowId = Guid.NewGuid(), MessageId = messageId, RoomId = Guid.NewGuid(), RoomSequence = 1,
                    Type = "text", Content = content, SenderId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow,
                    SyncedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            await using var reader = new SolarWinDbContext(options);
            var stored = await reader.Messages.AsNoTracking().SingleAsync(row => row.MessageId == messageId).ConfigureAwait(false);
            if (stored.Content != content)
            {
                throw new InvalidOperationException("SQLite read-back did not match the saved message.");
            }
            var indexed = await reader.Database.SqlQueryRaw<long>("""
                SELECT count(*) AS Value FROM chat_messages_fts WHERE chat_messages_fts MATCH 'package'
                """).SingleAsync().ConfigureAwait(false);
            if (indexed != 1)
            {
                throw new InvalidOperationException("The packaged SQLite engine did not index the message.");
            }
            sqliteVersion = await reader.Database.SqlQueryRaw<string>("SELECT sqlite_version() AS Value")
                .SingleAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        await using var result = new FileStream(Path.Combine(outputDirectory, "result.json"), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(result, new
        {
            success = error is null,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            sqliteVersion,
            error,
        }).ConfigureAwait(false);
        return error is null ? 0 : 1;
    }
}
