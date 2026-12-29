using BifrostQL.Server.Test.Hooks;
using BifrostQL.TestDb;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Leaves idle connections in the process's pool for a test database, then ends their sessions on
/// the server, as a restart or a failover does. The pool hands them out unchecked
/// (<see cref="HookDeadConnectionTests.The_pool_hands_out_a_dead_connection"/>).
/// </summary>
internal static class DeadPostgresPool
{
    private const int PooledConnections = 3;
    private const string OtherSessions =
        "FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'";

    public static async Task FillAndKillAsync(TestDatabase database)
    {
        var open = new List<NpgsqlConnection>();
        for (var i = 0; i < PooledConnections; i++)
        {
            var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            open.Add(connection);
        }
        foreach (var connection in open)
            await connection.DisposeAsync();

        await using var admin = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString);
        await admin.OpenAsync();
        var ended = await ScalarAsync(admin, $"SELECT COUNT(pg_terminate_backend(pid)) {OtherSessions}");
        Assert.True(ended >= PooledConnections, "the pool must hold what the kill is to end");
        for (var i = 0; await ScalarAsync(admin, $"SELECT COUNT(*) {OtherSessions}") > 0; i++)
        {
            Assert.True(i < 200, "every ended session goes away");
            await Task.Delay(50);
        }
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}

/// <summary>Runs apart from the other tests: many of them clear every pool of the process.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DeadPostgresPoolCollection
{
    public const string Name = "Dead PostgreSQL pool";
}
