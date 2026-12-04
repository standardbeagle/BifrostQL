using System.Data.Common;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.TestDb;

/// <summary>
/// A scratch database from <see cref="TestDatabases.CreateAsync"/>. Dispose it when its owner is
/// done: it is dropped when the tests in its scope passed and kept, named in the failing test's
/// output, when one failed. A database never disposed is decided the same way when the test
/// assembly finishes.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly TestOutcomeTracker _tracker;

    internal TestDatabase(TestOutcomeTracker tracker, TestEngine engine, string name, string masterConnectionString, TestScope scope)
    {
        _tracker = tracker;
        Engine = engine;
        Name = name;
        MasterConnectionString = masterConnectionString;
        Scope = scope;
        ConnectionString = engine switch
        {
            TestEngine.SqlServer => new SqlConnectionStringBuilder(masterConnectionString) { InitialCatalog = name }.ConnectionString,
            TestEngine.Postgres => new NpgsqlConnectionStringBuilder(masterConnectionString) { Database = name }.ConnectionString,
            TestEngine.MySql => new MySqlConnectionStringBuilder(masterConnectionString) { Database = name }.ConnectionString,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
        };
    }

    public TestEngine Engine { get; }

    /// <summary>The database name (<see cref="TestDatabaseName"/>), safe to quote unescaped.</summary>
    public string Name { get; }

    /// <summary>A connection string for this database.</summary>
    public string ConnectionString { get; }

    /// <summary>The server-level connection string it was created from.</summary>
    public string MasterConnectionString { get; }

    /// <summary>The test, class, collection or assembly whose outcome decides keep or drop.</summary>
    public TestScope Scope { get; }

    /// <summary>An unopened connection to this database.</summary>
    public DbConnection CreateConnection() => Engine switch
    {
        TestEngine.SqlServer => new SqlConnection(ConnectionString),
        TestEngine.Postgres => new NpgsqlConnection(ConnectionString),
        _ => new MySqlConnection(ConnectionString),
    };

    /// <summary>Runs <paramref name="sql"/> (one batch; MySQL and Postgres accept several statements) in this database.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _tracker.ReleaseAsync(this);

    public override string ToString() => $"{Engine} {Name}";
}
