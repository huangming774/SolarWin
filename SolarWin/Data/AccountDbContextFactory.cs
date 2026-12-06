using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SolarWin.Helpers;

namespace SolarWin.Data;

/// <summary>
/// Builds per-account SQLite options, migrates on Bind/Switch, opens with WAL (design v1.0).
/// </summary>
public sealed class AccountDbContextFactory : IAccountDbContextFactory
{
    private readonly object _gate = new();
    private readonly SqliteWalConnectionInterceptor _walInterceptor = new();

    private Guid? _boundAccountId;
    private int _bindGeneration;
    private TaskCompletionSource _ready = CreateReadyTcs(alreadyFailed: true);

    public Guid? BoundAccountId
    {
        get
        {
            lock (_gate)
            {
                return _boundAccountId;
            }
        }
    }

    public AccountDbBinding? CaptureBinding()
    {
        lock (_gate)
        {
            return _boundAccountId is { } id ? new AccountDbBinding(id, GetDatabasePath(id), _ready.Task) : null;
        }
    }

    public void EnsureCurrentBinding(AccountDbBinding binding)
    {
        lock (_gate)
        {
            if (_boundAccountId != binding.AccountId || !ReferenceEquals(_ready.Task, binding.Ready))
            {
                throw new OperationCanceledException("The bound chat database changed.");
            }
        }
    }

    public string? BoundDatabasePath
    {
        get
        {
            lock (_gate)
            {
                return _boundAccountId is { } id ? GetDatabasePath(id) : null;
            }
        }
    }

    public void Bind(Guid accountId)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("accountId must be non-empty.", nameof(accountId));
        }

        AppPaths.EnsureDirectories();

        int generation;
        lock (_gate)
        {
            // Same account already ready or migrate in flight — do not reset the gate.
            if (_boundAccountId == accountId)
            {
                if (_ready.Task.IsCompletedSuccessfully
                    || (!_ready.Task.IsCompleted && !_ready.Task.IsFaulted && !_ready.Task.IsCanceled))
                {
                    return;
                }
                // Faulted/canceled: fall through and retry migrate.
            }

            CompleteSupersededReadyGate_NoLock(accountId);
            _boundAccountId = accountId;
            generation = ++_bindGeneration;
            _ready = CreateReadyTcs(alreadyFailed: false);
        }

        // Background migrate — login path must not block UI (design v1.0 Phase 1).
        _ = EnsureMigratedCoreAsync(accountId, generation, CancellationToken.None);
    }

    public void Switch(Guid accountId)
    {
        // Always re-open migrate gate for the target account (even if same id after Remove retry).
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("accountId must be non-empty.", nameof(accountId));
        }

        AppPaths.EnsureDirectories();

        int generation;
        lock (_gate)
        {
            // Switching to the same account that is already ready/in-flight: no-op.
            if (_boundAccountId == accountId)
            {
                if (_ready.Task.IsCompletedSuccessfully
                    || (!_ready.Task.IsCompleted && !_ready.Task.IsFaulted && !_ready.Task.IsCanceled))
                {
                    return;
                }
            }

            CompleteSupersededReadyGate_NoLock(accountId);
            _boundAccountId = accountId;
            generation = ++_bindGeneration;
            _ready = CreateReadyTcs(alreadyFailed: false);
        }

        _ = EnsureMigratedCoreAsync(accountId, generation, CancellationToken.None);
    }

    public void Remove(Guid accountId)
    {
        if (accountId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            if (_boundAccountId == accountId)
            {
                CompleteSupersededReadyGate_NoLock(accountId);
                _boundAccountId = null;
                _bindGeneration++;
                _ready = CreateReadyTcs(alreadyFailed: true);
            }
        }

        if (!DeleteDatabaseFiles(accountId))
        {
            throw new IOException("账号本地聊天库文件仍在磁盘上，未能删除。");
        }
    }

    public void ResetBoundDatabase()
    {
        Guid accountId;
        lock (_gate)
        {
            if (_boundAccountId is not { } id || id == Guid.Empty)
            {
                throw new InvalidOperationException("No account is bound to the local database factory.");
            }

            accountId = id;
            CompleteSupersededReadyGate_NoLock(accountId);
            _boundAccountId = null;
            _bindGeneration++;
            _ready = CreateReadyTcs(alreadyFailed: true);
        }

        if (!DeleteDatabaseFiles(accountId))
        {
            Bind(accountId);
            throw new IOException("本地聊天库文件仍被占用或删除失败，旧内容还在磁盘上。");
        }

        // Recreate empty schema for the same account (background migrate).
        Bind(accountId);
    }

    public SolarWinDbContext CreateDbContext()
    {
        Guid accountId;
        lock (_gate)
        {
            if (_boundAccountId is not { } id || id == Guid.Empty)
            {
                throw new InvalidOperationException("No account is bound to the local database factory.");
            }

            accountId = id;
        }

        return new SolarWinDbContext(BuildOptions(accountId));
    }

    public SolarWinDbContext CreateDbContext(Guid accountId)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("accountId must be non-empty.", nameof(accountId));
        }

        lock (_gate)
        {
            if (_boundAccountId != accountId)
            {
                throw new InvalidOperationException("The requested account is no longer bound.");
            }

            return new SolarWinDbContext(BuildOptions(accountId));
        }
    }

    public async Task EnsureMigratedAsync(CancellationToken cancellationToken = default)
    {
        Guid accountId;
        int generation;
        Task ready;
        lock (_gate)
        {
            if (_boundAccountId is not { } id || id == Guid.Empty)
            {
                throw new InvalidOperationException("No account is bound to the local database factory.");
            }

            accountId = id;
            generation = _bindGeneration;
            ready = _ready.Task;
        }

        await EnsureMigratedCoreAsync(accountId, generation, cancellationToken).ConfigureAwait(false);
        // Await the gate captured for this generation. If Bind/Switch superseded it, that
        // gate is completed with an exception instead of accidentally waiting on the new account.
        if (cancellationToken.CanBeCanceled)
        {
            await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ready.ConfigureAwait(false);
        }
    }

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        Task ready;
        lock (_gate)
        {
            ready = _ready.Task;
        }

        if (cancellationToken.CanBeCanceled)
        {
            return ready.WaitAsync(cancellationToken);
        }

        return ready;
    }

    private async Task EnsureMigratedCoreAsync(
        Guid accountId,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            AppPaths.EnsureDirectories();
            var path = GetDatabasePath(accountId);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using (var db = new SolarWinDbContext(BuildOptions(accountId)))
            {
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

                // Force a connection so WAL pragmas run and -wal appears after first use.
                await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var cmd = db.Database.GetDbConnection().CreateCommand();
                    cmd.CommandText = "PRAGMA journal_mode;";
                    var mode = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(Convert.ToString(mode), "wal", StringComparison.OrdinalIgnoreCase))
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[SolarWin.Data] WAL not active for {path}; journal_mode={mode}");
                    }
                }
                finally
                {
                    await db.Database.CloseConnectionAsync().ConfigureAwait(false);
                }
            }

            lock (_gate)
            {
                if (generation == _bindGeneration && _boundAccountId == accountId)
                {
                    _ready.TrySetResult();
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (generation == _bindGeneration && _boundAccountId == accountId)
                {
                    _ready.TrySetException(ex);
                }
            }

            System.Diagnostics.Debug.WriteLine($"[SolarWin.Data] Migrate failed for {accountId:N}: {ex}");
        }
    }

    private DbContextOptions<SolarWinDbContext> BuildOptions(Guid accountId)
    {
        var path = GetDatabasePath(accountId);
        // WAL already provides concurrent readers. Microsoft.Data.Sqlite explicitly
        // discourages combining WAL with SQLite's legacy shared-cache mode.
        var connectionString = $"Data Source={path};Pooling=True;Default Timeout=5";

        var builder = new DbContextOptionsBuilder<SolarWinDbContext>();
        builder.UseSqlite(connectionString);
        builder.AddInterceptors(_walInterceptor);
        return builder.Options;
    }

    public static string GetDatabasePath(Guid accountId)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("accountId must be non-empty.", nameof(accountId));
        }

        return Path.Combine(AppPaths.DbDirectory, $"{accountId:N}.db");
    }

    private static bool DeleteDatabaseFiles(Guid accountId)
    {
        SqliteConnection.ClearAllPools();
        var path = GetDatabasePath(accountId);
        return DatabaseFileCleanup.TryDeleteAll(path, path + "-wal", path + "-shm");
    }

    private static TaskCompletionSource CreateReadyTcs(bool alreadyFailed)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (alreadyFailed)
        {
            tcs.TrySetException(
                new InvalidOperationException("Local database is not bound or not ready."));
        }

        return tcs;
    }

    private void CompleteSupersededReadyGate_NoLock(Guid nextAccountId)
    {
        if (_ready.Task.IsCompleted)
        {
            return;
        }

        _ready.TrySetException(
            new InvalidOperationException(
                $"Local database migration was superseded by binding account {nextAccountId:N}."));
    }
}
