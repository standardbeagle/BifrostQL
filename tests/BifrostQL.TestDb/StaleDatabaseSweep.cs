using System.Data.Common;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.TestDb;

/// <summary>
/// Drops the stale test databases on one engine's server, as <see cref="StaleDatabasePolicy"/>
/// decides. <see cref="TestDatabases"/> runs it once per engine per test process, lazily, before
/// the first database that process creates there. Every drop goes through
/// <see cref="TestDatabaseDrop"/> and is logged (<see cref="TestDatabaseLog"/>).
/// </summary>
public static class StaleDatabaseSweep
{
    /// <summary>One database on the server, with the age the server reports when it can.</summary>
    public sealed record Listed(string Name, TimeSpan? ServerAge);

    /// <summary>The outcome of one sweep: what was dropped and what could not be.</summary>
    public sealed record Result(IReadOnlyList<string> Dropped, IReadOnlyList<(string Name, Exception Error)> Failed);

    public static async Task<Result> RunAsync(TestEngine engine, string masterConnectionString, StaleDatabasePolicy policy,
        DateTime nowUtc, Func<int, DateTime, bool> ownerAlive)
    {
        var dropped = new List<string>();
        var failed = new List<(string, Exception)>();
        foreach (var db in await ListAsync(engine, masterConnectionString))
        {
            var verdict = policy.Decide(db.Name, engine, nowUtc, db.ServerAge, ownerAlive);
            if (!verdict.Drop)
                continue;
            try
            {
                await TestDatabaseDrop.DropAsync(engine, masterConnectionString, db.Name);
                dropped.Add(db.Name);
                TestDatabaseLog.Write($"sweep: dropped {engine} database {db.Name}: {verdict.Reason}");
            }
            catch (Exception error)
            {
                // Two runs sweeping at once race for the same stale database; the loser's drop
                // can fail after the winner's succeeded. Only a database that is still there is a
                // failure.
                if (!(await ListAsync(engine, masterConnectionString)).Any(d => d.Name == db.Name))
                    continue;
                failed.Add((db.Name, error));
                TestDatabaseLog.Write($"sweep: FAILED to drop {engine} database {db.Name} ({verdict.Reason}): {error.Message}");
            }
        }
        return new Result(dropped, failed);
    }

    /// <summary>Every database on the server, with its server-reported age where available.</summary>
    public static async Task<IReadOnlyList<Listed>> ListAsync(TestEngine engine, string masterConnectionString)
    {
        switch (engine)
        {
            case TestEngine.SqlServer:
                await using (var conn = new SqlConnection(masterConnectionString))
                {
                    await conn.OpenAsync();
                    return await ReadAsync(conn,
                        "SELECT name, CAST(DATEDIFF(SECOND, create_date, GETDATE()) AS BIGINT) FROM sys.databases WHERE database_id > 4");
                }
            case TestEngine.Postgres:
                await using (var conn = new NpgsqlConnection(masterConnectionString))
                {
                    await conn.OpenAsync();
                    try
                    {
                        // A database's PG_VERSION file is written once, at CREATE DATABASE.
                        // pg_stat_file needs superuser or pg_read_server_files.
                        // missing_ok: another run (the release tier runs three test hosts at
                        // once) can drop a database between pg_database's row and the stat, and
                        // a bare stat then fails the whole listing with 58P01. A row whose file
                        // is gone is mid-drop (or mid-create): it reports no age, so only the
                        // owner and hard-limit rules see it, and it is not this run's to judge.
                        return await ReadAsync(conn, """
                            SELECT datname,
                                   CAST(EXTRACT(EPOCH FROM now() - (pg_stat_file('base/' || oid || '/PG_VERSION', true)).modification) AS BIGINT)
                            FROM pg_database WHERE NOT datistemplate
                            """);
                    }
                    catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                    {
                        return await ReadAsync(conn, "SELECT datname, CAST(NULL AS BIGINT) FROM pg_database WHERE NOT datistemplate");
                    }
                }
            case TestEngine.MySql:
                await using (var conn = new MySqlConnection(masterConnectionString))
                {
                    await conn.OpenAsync();
                    // MySQL records no schema creation time; its oldest table is the best
                    // evidence. An empty schema has no age and is left to the owner/hard-limit
                    // rules (legacy empty schemas are kept).
                    return await ReadAsync(conn, """
                        SELECT s.SCHEMA_NAME, CAST(TIMESTAMPDIFF(SECOND, MIN(t.CREATE_TIME), NOW()) AS SIGNED)
                        FROM information_schema.SCHEMATA s
                        LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.SCHEMA_NAME
                        GROUP BY s.SCHEMA_NAME
                        """);
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(engine), engine, null);
        }
    }

    private static async Task<IReadOnlyList<Listed>> ReadAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Listed>();
        while (await reader.ReadAsync())
        {
            var age = reader.IsDBNull(1) ? (TimeSpan?)null : TimeSpan.FromSeconds(Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture));
            rows.Add(new Listed(reader.GetString(0), age));
        }
        return rows;
    }
}
