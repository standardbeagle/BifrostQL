using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using MySqlConnector;

namespace BifrostQL.Dba.Test;

/// <summary>
/// A login that may read the fixture and nothing more: SQLite opened read-only, a SQL Server
/// user without login (EXECUTE AS USER on every connection), a Postgres role (SET ROLE), and a
/// MySQL account granted SELECT only. Server-wide principals are dropped on dispose.
/// </summary>
internal sealed class ReadOnlyLogin : IAsyncDisposable
{
    private readonly Func<Task> _drop;

    private ReadOnlyLogin(DbaSession session, Func<Task> drop)
    {
        Session = session;
        _drop = drop;
    }

    public DbaSession Session { get; }

    public static async Task<ReadOnlyLogin> CreateAsync(DbaTestDb db, object key)
    {
        var name = "dba_ro_" + Guid.NewGuid().ToString("N")[..12];
        var factory = new DbaSessionFactory(new DbaRecorderRegistry());
        switch (db.Engine)
        {
            case BifrostDbProvider.SqlServer:
                await db.ExecuteAsync($"CREATE USER {name} WITHOUT LOGIN; GRANT SELECT TO {name}; GRANT SHOWPLAN TO {name};");
                factory.AfterOpen = (conn, ct) => Run(conn, $"EXECUTE AS USER = '{name}'", ct);
                // An impersonating connection cannot be reset for reuse: keep it out of the pool.
                var unpooled = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
                return new ReadOnlyLogin(await factory.CreateAsync(key, unpooled, db.Engine, 60, false, CancellationToken.None), () => Task.CompletedTask);
            case BifrostDbProvider.PostgreSql:
                await db.ExecuteAsync($"CREATE ROLE {name} NOLOGIN; GRANT USAGE ON SCHEMA public TO {name}; GRANT SELECT ON ALL TABLES IN SCHEMA public TO {name}; GRANT {name} TO current_user");
                factory.AfterOpen = (conn, ct) => Run(conn, $"SET ROLE {name}", ct);
                return new ReadOnlyLogin(await factory.CreateAsync(key, db.ConnectionString, db.Engine, 60, false, CancellationToken.None),
                    () => db.ExecuteAsync($"DROP OWNED BY {name}; DROP ROLE {name}"));
            case BifrostDbProvider.MySql:
                var password = Guid.NewGuid().ToString("N");
                var builder = new MySqlConnectionStringBuilder(db.ConnectionString);
                await db.ExecuteAsync($"CREATE USER '{name}'@'%' IDENTIFIED BY '{password}'; GRANT SELECT ON `{builder.Database}`.* TO '{name}'@'%'");
                var cs = new MySqlConnectionStringBuilder(db.ConnectionString) { UserID = name, Password = password }.ConnectionString;
                return new ReadOnlyLogin(await factory.CreateAsync(key, cs, db.Engine, 60, false, CancellationToken.None),
                    () => db.ExecuteAsync($"DROP USER '{name}'@'%'"));
            default:
                var ro = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(db.ConnectionString) { Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ConnectionString;
                return new ReadOnlyLogin(await factory.CreateAsync(key, ro, db.Engine, 60, false, CancellationToken.None), () => Task.CompletedTask);
        }
    }

    private static async Task Run(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync() => await _drop();
}
