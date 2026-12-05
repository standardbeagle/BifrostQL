using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

public enum ExchangeEngine
{
    SqlServer,
    Postgres,
    MySql,
    Sqlite,
}

/// <summary>
/// One scratch database per test: <see cref="TestDatabases.CreateAsync"/> for the three server
/// engines, a temp file for SQLite. Direct SQL here is the oracle side: it never goes through
/// BifrostQL.
/// </summary>
internal sealed class ExchangeDatabase : IAsyncDisposable
{
    private readonly TestDatabase? _server;
    private readonly string? _sqliteFile;

    private ExchangeDatabase(ExchangeEngine engine, TestDatabase? server, string? sqliteFile, string connectionString)
    {
        Engine = engine;
        _server = server;
        _sqliteFile = sqliteFile;
        ConnectionString = connectionString;
    }

    public ExchangeEngine Engine { get; }
    public string ConnectionString { get; }

    /// <summary>The schema BifrostQL qualifies table names with in metadata.</summary>
    public string Schema => Engine switch
    {
        ExchangeEngine.SqlServer => "dbo",
        ExchangeEngine.Postgres => "public",
        ExchangeEngine.MySql => _server!.Name,
        _ => "main",
    };

    public string Provider => Engine switch
    {
        ExchangeEngine.SqlServer => "sqlserver",
        ExchangeEngine.Postgres => "postgres",
        ExchangeEngine.MySql => "mysql",
        _ => "sqlite",
    };

    public static TestEngine? ServerEngine(ExchangeEngine engine) => engine switch
    {
        ExchangeEngine.SqlServer => TestEngine.SqlServer,
        ExchangeEngine.Postgres => TestEngine.Postgres,
        ExchangeEngine.MySql => TestEngine.MySql,
        _ => null,
    };

    public static bool IsConfigured(ExchangeEngine engine) =>
        ServerEngine(engine) is not { } server || TestDatabases.IsConfigured(server);

    public static string NotConfiguredReason(ExchangeEngine engine) =>
        TestDatabases.NotConfiguredReason(ServerEngine(engine)!.Value);

    public static async Task<ExchangeDatabase> CreateAsync(ExchangeEngine engine, string purpose)
    {
        if (ServerEngine(engine) is { } server)
        {
            var db = await TestDatabases.CreateAsync(server, purpose);
            return new ExchangeDatabase(engine, db, null, db.ConnectionString);
        }

        var file = Path.Combine(Path.GetTempPath(), $"bifrost-exchange-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = file, ForeignKeys = true }.ConnectionString;
        return new ExchangeDatabase(engine, null, file, cs);
    }

    /// <summary><paramref name="expression"/> read as text (PostgreSQL's enum type has no client reader).</summary>
    public string Text(string expression) => Engine switch
    {
        ExchangeEngine.Postgres => $"CAST({expression} AS TEXT)",
        ExchangeEngine.MySql => $"CAST({expression} AS CHAR)",
        ExchangeEngine.SqlServer => $"CAST({expression} AS NVARCHAR(40))",
        _ => expression,
    };

    public DbConnection CreateConnection() =>
        _server is not null ? _server.CreateConnection() : new SqliteConnection(ConnectionString);

    public async Task ExecuteAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async Task<long> CountAsync(string sql) => Convert.ToInt64(await ScalarAsync(sql), CultureInfo.InvariantCulture);

    public async Task<decimal> DecimalAsync(string sql) =>
        await ScalarAsync(sql) is { } value ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : 0m;

    /// <summary>Every row of <paramref name="sql"/>, each value as an invariant string (null stays null).</summary>
    public async Task<List<string?[]>> RowsAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync())
        {
            var row = new string?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : Normalize(reader.GetValue(i));
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>One textual form per value whatever the engine returned: decimals without trailing zeros, dates as yyyy-MM-dd.</summary>
    public static string Normalize(object value) => value switch
    {
        decimal d => d.ToString("0.####", CultureInfo.InvariantCulture),
        double d => ((decimal)d).ToString("0.####", CultureInfo.InvariantCulture),
        float f => ((decimal)f).ToString("0.####", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        string s when s.Length >= 10 && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) =>
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && s.Contains('.') =>
            d.ToString("0.####", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
            return;
        }
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            try { File.Delete(_sqliteFile + suffix); } catch (IOException) { }
        }
    }
}
