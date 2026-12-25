using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.TestDb;

/// <summary>
/// The one way a test database is dropped, per engine. Every drop throws on failure: a swallowed
/// drop leaks one database per test and hides the cause. <see cref="TestDatabase"/> calls it
/// when the tests that used a database passed, and the stale-database sweep calls it; a test
/// calls it directly only when drop behaviour is what it tests.
/// </summary>
public static class TestDatabaseDrop
{
    /// <summary>
    /// A loaded machine can take longer than the drivers' 30 seconds to end a database's sessions
    /// and delete its files; a drop given up then fails a run whose tests all passed.
    /// </summary>
    private const int TimeoutSeconds = 180;

    public static Task DropAsync(TestEngine engine, string masterConnectionString, string databaseName) => engine switch
    {
        TestEngine.SqlServer => SqlServerAsync(masterConnectionString, databaseName),
        TestEngine.Postgres => PostgresAsync(masterConnectionString, databaseName),
        TestEngine.MySql => MySqlAsync(masterConnectionString, databaseName),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
    };

    /// <summary>
    /// Pooled connections keep the database in use, so a bare DROP fails with error 3702.
    /// Clearing the pools and forcing SINGLE_USER WITH ROLLBACK IMMEDIATE ends every session
    /// first; DB_ID makes the drop a no-op when the database was never created.
    /// </summary>
    public static async Task SqlServerAsync(string masterConnectionString, string databaseName)
    {
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection(masterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = TimeoutSeconds;
        cmd.CommandText = $"""
            IF DB_ID(N'{databaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Pooled connections keep the database in use; WITH (FORCE) terminates every session
    /// in the same statement, so no connection can reattach between terminate and drop.
    /// </summary>
    public static async Task PostgresAsync(string masterConnectionString, string databaseName)
    {
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(masterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = TimeoutSeconds;
        cmd.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// MySQL drops a database with open sessions, so a plain DROP succeeds. The pools are
    /// still cleared first, as on the other engines: a dropped database's idle pooled sessions
    /// otherwise stay connected until the driver's idle timeout, and every runtime of the release
    /// tier shares one server, so they pile up toward <c>max_connections</c> ("Too many
    /// connections" on CI). Clearing closes idle sessions only; one in use closes when returned.
    /// </summary>
    public static async Task MySqlAsync(string masterConnectionString, string databaseName)
    {
        await MySqlConnection.ClearAllPoolsAsync();
        await using var conn = new MySqlConnection(masterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = TimeoutSeconds;
        cmd.CommandText = $"DROP DATABASE IF EXISTS `{databaseName}`";
        await cmd.ExecuteNonQueryAsync();
    }
}
