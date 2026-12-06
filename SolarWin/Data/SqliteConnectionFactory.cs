using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace SolarWin.Data;

public sealed class SqliteConnectionFactory : IDbConnectionFactory
{
    private readonly IAccountDbContextFactory _accountFactory;
    private readonly ConditionalWeakTable<SqliteConnection, AccountDbBinding> _bindings = new();

    public void EnsureCurrentConnection(SqliteConnection connection)
    {
        if (_bindings.TryGetValue(connection, out var binding))
        {
            _accountFactory.EnsureCurrentBinding(binding);
        }
    }

    public SqliteConnectionFactory(IAccountDbContextFactory accountFactory)
    {
        _accountFactory = accountFactory;
    }

    public async Task<SqliteConnection> OpenReadOnlyConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        if (_accountFactory.CaptureBinding() is not { } binding)
        {
            throw new InvalidOperationException("尚未绑定登录账号的本地聊天数据库。");
        }

        await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        _accountFactory.EnsureCurrentBinding(binding);

        var path = binding.DatabasePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("当前账号的本地聊天数据库不存在，请先打开聊天并完成同步。", path);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
            DefaultTimeout = 5,
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            // mmap_size is the dominant factor for search latency; see SqliteWalConnectionInterceptor
            // for the measurements. The requests that come through here are the search queries, so
            // the read-only path needs it at least as much as the write path does.
            command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA mmap_size=268435456;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _accountFactory.EnsureCurrentBinding(binding);
            _bindings.Add(connection, binding);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
