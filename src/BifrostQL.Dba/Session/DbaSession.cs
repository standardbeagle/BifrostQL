using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Dba.Session;

/// <summary>
/// One bridge call's view of the active connection (spec 3.2): the engine, the connection string
/// with <see cref="ApplicationName"/> stamped, the cached <see cref="Capabilities"/>, the dialect
/// and the command timeout. <see cref="OpenAsync"/> opens a fresh connection per call (pooling
/// makes that cheap); DBA code never shares the grid's connections.
/// </summary>
public sealed class DbaSession
{
    /// <summary>
    /// Every DBA connection's application name. Each recorder excludes it, so the pane's own
    /// probe queries never show up in a recording.
    /// </summary>
    public const string ApplicationName = "bifrostui-dba";

    internal DbaSession(
        DbaProvider provider,
        string connectionString,
        DbaCapabilities capabilities,
        object connectionKey,
        int commandTimeoutSeconds,
        DbaSessionServices services,
        Func<DbConnection, CancellationToken, Task>? afterOpen)
    {
        Provider = provider;
        ConnectionString = connectionString;
        Capabilities = capabilities;
        ConnectionKey = connectionKey;
        CommandTimeoutSeconds = commandTimeoutSeconds;
        Services = services;
        AfterOpen = afterOpen;
    }

    /// <summary>This engine's feature implementations.</summary>
    public DbaProvider Provider { get; }

    public BifrostDbProvider Engine => Provider.Engine;

    /// <summary>Cross-slice seams: plans of statements (C) and recorded workload (D), for the advisor (E).</summary>
    internal DbaSessionServices Services { get; }

    public IDbaPlanSource Plans => Services.Plans;

    public IDbaWorkloadSource Workload => Services.Workload;

    /// <summary>The stamped connection string. Never logged and never in a response.</summary>
    internal string ConnectionString { get; }

    /// <summary>The dialect's identifier quoting: the only way a (catalog-returned) name enters SQL text.</summary>
    public ISqlDialect Dialect => Provider.Dialect;

    public DbaCapabilities Capabilities { get; }

    /// <summary>
    /// The <c>ActiveConnection</c> instance this session was built from. Preview tokens and
    /// recordings are bound to it, so a connection change invalidates them.
    /// </summary>
    public object ConnectionKey { get; }

    public int CommandTimeoutSeconds { get; }

    /// <summary>Test-only hook run on every opened connection (e.g. <c>EXECUTE AS USER</c> / <c>SET ROLE</c>).</summary>
    internal Func<DbConnection, CancellationToken, Task>? AfterOpen { get; }

    /// <summary>A copy with another command timeout (the kind's default from spec 3.4).</summary>
    public DbaSession WithTimeout(int seconds) =>
        new(Provider, ConnectionString, Capabilities, ConnectionKey, seconds, Services, AfterOpen);

    /// <summary>A copy carrying freshly probed <paramref name="capabilities"/>.</summary>
    internal DbaSession WithCapabilities(DbaCapabilities capabilities) =>
        new(Provider, ConnectionString, capabilities, ConnectionKey, CommandTimeoutSeconds, Services, AfterOpen);

    /// <summary>
    /// Opens a new connection, to <paramref name="database"/> when given. The database must be a
    /// name the catalog returned (a <c>pg_database.datname</c> looked up by oid), never client text.
    /// </summary>
    public async Task<DbConnection> OpenAsync(string? database, CancellationToken ct)
    {
        var conn = Create(database is null ? ConnectionString : WithDatabase(Engine, ConnectionString, database));
        try
        {
            await conn.OpenAsync(ct);
            if (Engine == BifrostDbProvider.MySql)
            {
                // TABLES sizes are otherwise cached for up to 24 h. A session variable, not a write.
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SET SESSION information_schema_stats_expiry = 0";
                cmd.CommandTimeout = CommandTimeoutSeconds;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (AfterOpen is not null)
                await AfterOpen(conn, ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    public Task<DbConnection> OpenAsync(CancellationToken ct) => OpenAsync(null, ct);

    /// <summary>A command on <paramref name="conn"/> with constant <paramref name="sql"/> and this session's timeout.</summary>
    public DbCommand Command(DbConnection conn, string sql, DbTransaction? transaction = null)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.Transaction = transaction;
        return cmd;
    }

    /// <summary>Adds a parameter. <paramref name="name"/> includes its prefix (<c>@p</c>; Npgsql accepts <c>@</c> too).</summary>
    public static DbParameter Param(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
        return p;
    }

    private DbConnection Create(string connectionString) => Engine switch
    {
        BifrostDbProvider.SqlServer => new SqlConnection(connectionString),
        BifrostDbProvider.PostgreSql => new NpgsqlConnection(connectionString),
        BifrostDbProvider.MySql => new MySqlConnection(connectionString),
        _ => new SqliteConnection(connectionString),
    };

    /// <summary>Stamps <see cref="ApplicationName"/> through each driver's own builder.</summary>
    internal static string Stamp(BifrostDbProvider engine, string connectionString) => engine switch
    {
        BifrostDbProvider.SqlServer => new SqlConnectionStringBuilder(connectionString) { ApplicationName = ApplicationName }.ConnectionString,
        BifrostDbProvider.PostgreSql => new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = ApplicationName }.ConnectionString,
        BifrostDbProvider.MySql => new MySqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = ApplicationName,
            // With it every date arrives as a MySqlDateTime, a type no reader here knows.
            AllowZeroDateTime = false,
        }.ConnectionString,
        _ => connectionString,
    };

    private static string WithDatabase(BifrostDbProvider engine, string connectionString, string database) => engine switch
    {
        BifrostDbProvider.SqlServer => new SqlConnectionStringBuilder(connectionString) { InitialCatalog = database }.ConnectionString,
        BifrostDbProvider.PostgreSql => new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString,
        BifrostDbProvider.MySql => new MySqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString,
        _ => throw new NotSupportedException("SQLite opens attached databases through the main connection."),
    };
}

/// <summary>The per-process seams a session hands to feature code.</summary>
internal sealed record DbaSessionServices(IDbaPlanSource Plans, IDbaWorkloadSource Workload);
