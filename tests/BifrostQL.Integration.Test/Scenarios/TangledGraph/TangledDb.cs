using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>The four storage engines the TangledGraph scenario runs on.</summary>
public enum ScenarioEngine
{
    SqlServer,
    Postgres,
    MySql,
    Sqlite,
}

/// <summary>
/// One scratch database for the scenario: SQL Server, PostgreSQL and MySQL come from
/// <see cref="TestDatabases.CreateAsync"/>, SQLite is a temp file deleted on dispose.
/// </summary>
public sealed class TangledDb : IAsyncDisposable
{
    private readonly TestDatabase? _server;
    private readonly string? _sqlitePath;

    private TangledDb(ScenarioEngine engine, TestDatabase? server, string? sqlitePath, string connectionString)
    {
        Engine = engine;
        _server = server;
        _sqlitePath = sqlitePath;
        ConnectionString = connectionString;
    }

    public ScenarioEngine Engine { get; }

    public string ConnectionString { get; }

    /// <summary>The schema BifrostQL reads the default tables from.</summary>
    public string DefaultSchema => Engine switch
    {
        ScenarioEngine.SqlServer => "dbo",
        ScenarioEngine.Postgres => "public",
        ScenarioEngine.MySql => _server!.Name,
        _ => "main",
    };

    /// <summary>Whether the engine has a second schema in one database (SQL Server and PostgreSQL).</summary>
    public bool HasSchemas => Engine is ScenarioEngine.SqlServer or ScenarioEngine.Postgres;

    public static bool IsAvailable(ScenarioEngine engine) => engine == ScenarioEngine.Sqlite
        || TestDatabases.IsConfigured(ToTestEngine(engine));

    public static string NotAvailableReason(ScenarioEngine engine)
        => TestDatabases.NotConfiguredReason(ToTestEngine(engine));

    public static TestEngine ToTestEngine(ScenarioEngine engine) => engine switch
    {
        ScenarioEngine.SqlServer => TestEngine.SqlServer,
        ScenarioEngine.Postgres => TestEngine.Postgres,
        ScenarioEngine.MySql => TestEngine.MySql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "SQLite has no shared container"),
    };

    public static async Task<TangledDb> CreateAsync(ScenarioEngine engine, string purpose)
    {
        if (engine == ScenarioEngine.Sqlite)
        {
            var path = Path.Combine(Path.GetTempPath(), $"tangled_{Guid.NewGuid():N}.db");
            return new TangledDb(engine, null, path, $"Data Source={path};Foreign Keys=True");
        }

        var db = await TestDatabases.CreateAsync(ToTestEngine(engine), purpose);
        return new TangledDb(engine, db, null, db.ConnectionString);
    }

    public DbConnection CreateConnection() => Engine == ScenarioEngine.Sqlite
        ? new SqliteConnection(ConnectionString)
        : _server!.CreateConnection();

    public async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await ExecuteAsync(conn, sql, parameters);
    }

    public static async Task ExecuteAsync(DbConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Runs <paramref name="sql"/> and returns every row as an array of column values (DBNull as null).</summary>
    public async Task<List<object?[]>> QueryAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = await QueryAsync(sql, parameters);
        return Convert.ToInt64(rows[0][0], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A table reference in this engine's quoting, in the default schema unless <paramref name="schema"/> is given.</summary>
    public string Table(string name, string? schema = null) => Engine switch
    {
        ScenarioEngine.SqlServer => $"[{schema ?? "dbo"}].[{name}]",
        ScenarioEngine.Postgres => $"\"{schema ?? "public"}\".\"{name}\"",
        ScenarioEngine.MySql => $"`{name}`",
        _ => $"\"{name}\"",
    };

    /// <summary>A bound-parameter placeholder.</summary>
    public string P(string name) => "@" + name;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
        if (_sqlitePath is not null)
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_sqlitePath); } catch (IOException) { }
        }
    }
}
