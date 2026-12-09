using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Probe;

/// <summary>
/// SQL Server: version and edition from SERVERPROPERTY, the 2019 and 2022 permission names
/// (VIEW SERVER STATE or VIEW SERVER PERFORMANCE STATE, ...) through HAS_PERMS_BY_NAME, Query
/// Store state, and the DB-level DDL answer (spec 1.1, 3.7). Azure SQL Database (EngineEdition 5)
/// has no server scope, so its database-scoped state stands in for it.
/// </summary>
public sealed class SqlServerProbe : IDbaProbe
{
    internal const string ProbeSql = """
        SELECT
            CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)),
            CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
            CAST(SERVERPROPERTY('EngineEdition') AS int),
            ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'), 0)
              | ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE'), 0),
            ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE'), 0)
              | ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE PERFORMANCE STATE'), 0),
            ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SHOWPLAN'), 0),
            ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), 0),
            ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION'), 0),
            ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION'), 0),
            CAST(DATABASEPROPERTYEX(DB_NAME(), 'Updateability') AS nvarchar(32)),
            ISNULL((SELECT CAST(is_query_store_on AS int) FROM sys.databases WHERE database_id = DB_ID()), 0)
        """;

    public const string ViewServerStateRemedy = "GRANT VIEW SERVER STATE TO <your login>;";
    public const string ViewDatabaseStateRemedy = "GRANT VIEW DATABASE STATE TO <your login>;";

    public async Task<DbaCapabilities> ProbeAsync(DbaSession session, CancellationToken ct)
    {
        var b = new DbaProbeBuilder(BifrostDbProvider.SqlServer);
        await using var conn = await session.OpenAsync(ct);
        await using (var cmd = session.Command(conn, ProbeSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            b.Version = r.IsDBNull(0) ? "" : r.GetString(0);
            b.MajorVersion = DbaProbeBuilder.Major(b.Version);
            b.Edition = r.IsDBNull(1) ? null : r.GetString(1);
            var engineEdition = r.IsDBNull(2) ? 0 : r.GetInt32(2);
            var azureDb = engineEdition == 5;
            var dbState = r.GetInt32(4) != 0;
            var serverState = azureDb ? dbState : r.GetInt32(3) != 0;
            var showplan = r.GetInt32(5) != 0;
            var dbAlter = r.GetInt32(6) != 0;
            var eventSessions = azureDb ? r.GetInt32(8) != 0 : r.GetInt32(7) != 0;
            var updateability = r.IsDBNull(9) ? null : r.GetString(9);
            var queryStore = r.GetInt32(10) != 0;

            b.Flag(DbaCapabilityFlags.AzureSqlDatabase, azureDb);
            b.Flag(DbaCapabilityFlags.ViewServerState, serverState);
            b.Flag(DbaCapabilityFlags.ViewDatabaseState, dbState);
            b.Flag(DbaCapabilityFlags.Showplan, showplan);
            b.Flag(DbaCapabilityFlags.AlterAnyEventSession, eventSessions);
            b.Flag(DbaCapabilityFlags.QueryStoreOn, queryStore);
            b.Flag(DbaCapabilityFlags.OnlineIndexOps, engineEdition is 3 or 5 or 8);

            if (string.Equals(updateability, "READ_ONLY", StringComparison.OrdinalIgnoreCase))
            {
                b.CanWriteDdl = DbaWriteAbility.No;
                b.ReadOnlyReason = "This database is read-only.";
            }
            else if (dbAlter)
            {
                b.CanWriteDdl = DbaWriteAbility.Yes;
            }
            else
            {
                b.CanWriteDdl = DbaWriteAbility.No;
                b.ReadOnlyReason = "Your login does not have ALTER on this database.";
            }

            var serverRemedy = azureDb ? ViewDatabaseStateRemedy : ViewServerStateRemedy;
            if (!dbState)
            {
                b.Partial(DbaFeatures.Space, DbaReasonCode.Permission, "Sizes need VIEW DATABASE STATE; row counts still show.", ViewDatabaseStateRemedy);
                b.Missing(DbaFeatures.IndexHealth, DbaReasonCode.Permission, "Fragmentation and page density need VIEW DATABASE STATE.", ViewDatabaseStateRemedy);
            }
            if (!serverState)
            {
                b.Missing(DbaFeatures.IndexUsage, DbaReasonCode.Permission, "Index usage counters need VIEW SERVER STATE.", serverRemedy);
                if (queryStore && dbState)
                    b.Partial(DbaFeatures.TopQueries, DbaReasonCode.Permission, "The plan cache needs VIEW SERVER STATE; Query Store still works.", serverRemedy);
                else
                    b.Missing(DbaFeatures.TopQueries, DbaReasonCode.Permission, "Top queries need VIEW SERVER STATE.", serverRemedy);
                b.Partial(DbaFeatures.Monitor, DbaReasonCode.Permission, "Partial: only your own session is visible.", serverRemedy);
                b.Partial(DbaFeatures.Advisor, DbaReasonCode.Permission, "Engine suggestions need VIEW SERVER STATE; workload advice still works.", serverRemedy);
            }
            if (!queryStore)
                b.Missing(DbaFeatures.QueryStore, DbaReasonCode.FeatureOff, "Query Store is off for this database.");
            if (!showplan)
            {
                b.Missing(DbaFeatures.Plans, DbaReasonCode.Permission, "Plans need SHOWPLAN in this database.", "GRANT SHOWPLAN TO <your login>;");
                b.Missing(DbaFeatures.ActualPlans, DbaReasonCode.Permission, "Plans need SHOWPLAN in this database.", "GRANT SHOWPLAN TO <your login>;");
            }
            if (!eventSessions || !serverState)
                b.ServerCaptureMissing(DbaReasonCode.Permission,
                    "Server capture needs permission to create event sessions; bifrostui's own statements are still recorded.",
                    azureDb ? "GRANT ALTER ANY DATABASE EVENT SESSION TO <your login>;" : "GRANT ALTER ANY EVENT SESSION TO <your login>; " + ViewServerStateRemedy);
        }
        return b.Build();
    }
}
