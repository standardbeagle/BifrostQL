using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>The four storage engines the scenario runs on.</summary>
public enum ChaosEngine
{
    Postgres,
    SqlServer,
    MySql,
    Sqlite,
}

/// <summary>
/// One scratch database for one test: SQL Server, Postgres and MySQL from
/// <see cref="TestDatabases.CreateAsync"/>, SQLite as a temp file. Knows the engine's provider
/// name, the schema its tables live in (the qualifier an <c>IMetadataSource</c> keys by) and how
/// to run the game master's migrations.
/// </summary>
internal sealed class ChaosDatabase : IAsyncDisposable
{
    private readonly TestDatabase? _server;
    private readonly string? _sqliteFile;

    private ChaosDatabase(ChaosEngine engine, TestDatabase? server, string? sqliteFile, string connectionString)
    {
        Engine = engine;
        _server = server;
        _sqliteFile = sqliteFile;
        ConnectionString = connectionString;
    }

    public ChaosEngine Engine { get; }

    /// <summary>The connection string BifrostQL serves (pool capped so leaks show).</summary>
    public string ConnectionString { get; }

    /// <summary>The cap BifrostQL's own pool is held to: the storm must never need more.</summary>
    public const int PoolCap = 40;

    public string Provider => Engine switch
    {
        ChaosEngine.Postgres => "postgres",
        ChaosEngine.SqlServer => "sqlserver",
        ChaosEngine.MySql => "mysql",
        _ => "sqlite",
    };

    /// <summary>The schema qualifier BifrostQL reads for every table on this engine.</summary>
    public string Schema => Engine switch
    {
        ChaosEngine.Postgres => "public",
        ChaosEngine.SqlServer => "dbo",
        ChaosEngine.MySql => _server!.Name,
        _ => "main",
    };

    public static bool IsAvailable(ChaosEngine engine) => engine switch
    {
        ChaosEngine.Postgres => TestDatabases.IsConfigured(TestEngine.Postgres),
        ChaosEngine.SqlServer => TestDatabases.IsConfigured(TestEngine.SqlServer),
        ChaosEngine.MySql => TestDatabases.IsConfigured(TestEngine.MySql),
        _ => true,
    };

    public static string UnavailableReason(ChaosEngine engine) => engine switch
    {
        ChaosEngine.Postgres => TestDatabases.NotConfiguredReason(TestEngine.Postgres),
        ChaosEngine.SqlServer => TestDatabases.NotConfiguredReason(TestEngine.SqlServer),
        ChaosEngine.MySql => TestDatabases.NotConfiguredReason(TestEngine.MySql),
        _ => "",
    };

    public static void RegisterProviders()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public static async Task<ChaosDatabase> CreateAsync(ChaosEngine engine, string purpose)
    {
        if (engine == ChaosEngine.Sqlite)
        {
            var file = Path.Combine(Path.GetTempPath(), $"reload-chaos-{Guid.NewGuid():N}.db");
            return new ChaosDatabase(engine, null, file, $"Data Source={file};Pooling=False;Default Timeout=30");
        }
        var testEngine = engine switch
        {
            ChaosEngine.Postgres => TestEngine.Postgres,
            ChaosEngine.SqlServer => TestEngine.SqlServer,
            _ => TestEngine.MySql,
        };
        var db = await TestDatabases.CreateAsync(testEngine, purpose);
        var cs = engine switch
        {
            ChaosEngine.Postgres => db.ConnectionString + $";Maximum Pool Size={PoolCap}",
            ChaosEngine.SqlServer => db.ConnectionString + $";Max Pool Size={PoolCap}",
            _ => db.ConnectionString + $";Maximum Pool Size={PoolCap}",
        };
        return new ChaosDatabase(engine, db, null, cs);
    }

    public DbConnection CreateConnection() => Engine == ChaosEngine.Sqlite
        ? new SqliteConnection($"Data Source={_sqliteFile};Pooling=False;Default Timeout=30")
        : _server!.CreateConnection();

    public async Task ExecuteAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task ExecuteAllAsync(IEnumerable<string> statements)
    {
        foreach (var sql in statements)
            await ExecuteAsync(sql);
    }

    public async Task<long> ScalarAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    /// <summary>
    /// Server-side sessions currently open against this database from any client, minus the
    /// caller's own probe. Null on SQLite (no server).
    /// </summary>
    public async Task<long?> OpenServerSessionsAsync() => Engine switch
    {
        ChaosEngine.Postgres => await ScalarAsync(
            "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()"),
        ChaosEngine.SqlServer => await ScalarAsync(
            "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID"),
        ChaosEngine.MySql => await ScalarAsync(
            "SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = DATABASE() AND ID <> CONNECTION_ID()"),
        _ => null,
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
