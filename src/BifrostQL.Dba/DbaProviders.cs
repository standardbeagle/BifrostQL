using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Catalog;
using BifrostQL.Dba.DataTools.ColumnSearch;
using BifrostQL.Dba.DataTools.Finders;
using BifrostQL.Dba.DataTools.Search;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.IndexHealth;
using BifrostQL.Dba.Maintenance;
using BifrostQL.Dba.Monitor;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Queries;
using BifrostQL.Dba.Recording;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;

namespace BifrostQL.Dba;

/// <summary>
/// THE only engine switch in the Performance pane (spec 3.2). A slice swaps its own stub for its
/// implementation on its own line here; it never adds an engine branch anywhere else.
/// </summary>
public static class DbaProviders
{
    public static DbaProvider For(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => new DbaProvider(
            engine,
            SqlServerDialect.Instance,
            new SqlServerProbe(),
            new SqlServerCatalog(),
            new SqlServerIndexHealth(),
            new SqlServerQueryStats(),
            new SqlServerPlanner(),
            new SqlServerRecorderFactory(),
            new SqlServerMonitor(),
            new SqlServerAdvisorSource(),
            new DbaDdlRenderer(new SqlServerMaintenanceDdl(), new SqlServerIndexDdl(), new SqlServerRecordingDdl()),
            new SqlServerColumnSearch(),
            new SqlServerFinders(),
            new SqlServerSearch()),
        BifrostDbProvider.PostgreSql => new DbaProvider(
            engine,
            PostgresDialect.Instance,
            new PostgresProbe(),
            new PostgresCatalog(),
            new PostgresIndexHealth(),
            new PostgresQueryStats(),
            new PostgresPlanner(),
            new PostgresRecorderFactory(),
            new PostgresMonitor(),
            new PostgresAdvisorSource(),
            new DbaDdlRenderer(new PostgresMaintenanceDdl(), new PostgresIndexDdl(), new PostgresRecordingDdl()),
            new PostgresColumnSearch(),
            new PostgresFinders(),
            new PostgresSearch()),
        BifrostDbProvider.MySql => new DbaProvider(
            engine,
            MySqlDialect.Instance,
            new MySqlProbe(),
            new MySqlCatalog(),
            new MySqlIndexHealth(),
            new MySqlQueryStats(),
            new MySqlPlanner(),
            new MySqlRecorderFactory(),
            new MySqlMonitor(),
            new MySqlAdvisorSource(),
            new DbaDdlRenderer(new MySqlMaintenanceDdl(), new MySqlIndexDdl(), new MySqlRecordingDdl()),
            new MySqlColumnSearch(),
            new MySqlFinders(),
            new MySqlSearch()),
        BifrostDbProvider.Sqlite => new DbaProvider(
            engine,
            SqliteDialect.Instance,
            new SqliteProbe(),
            new SqliteCatalog(),
            new SqliteIndexHealth(),
            new SqliteQueryStats(),
            new SqlitePlanner(),
            new SqliteRecorderFactory(),
            new SqliteMonitor(),
            new SqliteAdvisorSource(),
            new DbaDdlRenderer(new SqliteMaintenanceDdl(), new SqliteIndexDdl(), new SqliteRecordingDdl()),
            new SqliteColumnSearch(),
            new SqliteFinders(),
            new SqliteSearch()),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
    };
}
