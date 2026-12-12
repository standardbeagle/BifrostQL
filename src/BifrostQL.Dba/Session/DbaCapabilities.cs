using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Session;

/// <summary>The feature keys of <see cref="DbaCapabilities.Features"/> and the capabilities response.</summary>
public static class DbaFeatures
{
    public const string Tree = "tree";
    public const string Space = "space";
    public const string ExactCount = "exactCount";
    public const string IndexHealth = "indexHealth";
    public const string IndexUsage = "indexUsage";
    public const string TopQueries = "topQueries";
    public const string QueryStore = "queryStore";
    public const string Plans = "plans";
    public const string ActualPlans = "actualPlans";
    public const string Recording = "recording";
    public const string Monitor = "monitor";
    public const string Advisor = "advisor";
    public const string Maintenance = "maintenance";

    // Data tools (slice G): on every engine, so not probed and not in All.
    public const string ColumnSearch = "columnSearch";
    public const string ViewDiff = "viewDiff";
    public const string DataFinders = "dataFinders";
    /// <summary>The whole-database search (schema objects and row data).</summary>
    public const string Search = "search";

    public static readonly IReadOnlyList<string> All =
    [
        Tree, Space, ExactCount, IndexHealth, IndexUsage, TopQueries, QueryStore, Plans, ActualPlans,
        Recording, Monitor, Advisor, Maintenance,
    ];
}

/// <summary>
/// Facts the probe found that other slices branch on, so no implementation re-probes (spec 3.2).
/// Read them with <see cref="DbaCapabilities.Has"/>.
/// </summary>
public static class DbaCapabilityFlags
{
    // SQL Server
    public const string ViewServerState = "mssql.viewServerState";
    public const string ViewDatabaseState = "mssql.viewDatabaseState";
    public const string AlterAnyEventSession = "mssql.alterAnyEventSession";
    public const string QueryStoreOn = "mssql.queryStoreOn";
    public const string Showplan = "mssql.showplan";
    public const string AzureSqlDatabase = "mssql.azureSqlDatabase";
    public const string OnlineIndexOps = "mssql.onlineIndexOps";

    // PostgreSQL
    public const string PgStatStatements = "pg.pgStatStatements";
    public const string PgStatStatementsPreloaded = "pg.pgStatStatementsPreloaded";
    public const string PgStatTuple = "pg.pgstattuple";
    public const string HypoPg = "pg.hypopg";
    public const string PgReadAllStats = "pg.readAllStats";
    public const string PgInRecovery = "pg.inRecovery";

    // MySQL
    public const string PerformanceSchema = "mysql.performanceSchema";
    public const string MySqlProcess = "mysql.process";
    public const string HistoryLongEnabled = "mysql.historyLongEnabled";

    // SQLite
    public const string DbStat = "sqlite.dbstat";
}

/// <summary>
/// What the probe found for one active connection: version, edition, the per-feature sections
/// the capabilities response carries, whether DDL can be applied, and engine flags. Probed once
/// per <c>ActiveConnection</c> and cached until activation changes or the user presses Refresh.
/// </summary>
public sealed record DbaCapabilities(
    BifrostDbProvider Engine,
    string Version,
    int MajorVersion,
    string? Edition,
    IReadOnlyDictionary<string, DbaSection<object>> Features,
    DbaWriteAbility CanWriteDdl,
    string? ReadOnlyReason,
    DbaSection<object> ServerCapture,
    IReadOnlyDictionary<string, bool> Flags)
{
    public bool Has(string flag) => Flags.TryGetValue(flag, out var on) && on;

    /// <summary>The placeholder a probe's own session carries before anything is known.</summary>
    public static DbaCapabilities Unprobed(BifrostDbProvider engine) => new(
        engine, "", 0, null,
        new Dictionary<string, DbaSection<object>>(StringComparer.Ordinal),
        DbaWriteAbility.Unknown, null,
        DbaSection<object>.NotImplemented(DbaFeatures.Recording),
        new Dictionary<string, bool>(StringComparer.Ordinal));

    /// <summary>The wire name of the engine: sqlserver, postgres, mysql, sqlite (the frontend's Provider names).</summary>
    public static string EngineName(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => "sqlserver",
        BifrostDbProvider.PostgreSql => "postgres",
        BifrostDbProvider.MySql => "mysql",
        _ => "sqlite",
    };
}
