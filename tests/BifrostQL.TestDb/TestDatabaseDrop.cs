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
        cmd.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)";
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>MySQL drops a database with open sessions, so a plain DROP is enough.</summary>
    public static async Task MySqlAsync(string masterConnectionString, string databaseName)
    {
        await using var conn = new MySqlConnection(masterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DROP DATABASE IF EXISTS `{databaseName}`";
        await cmd.ExecuteNonQueryAsync();
    }
}
