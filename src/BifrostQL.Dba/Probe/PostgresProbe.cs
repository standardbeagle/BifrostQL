using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Probe;

/// <summary>
/// PostgreSQL: version, standby/read-only state, pg_read_all_stats membership and the
/// pg_stat_statements / pgstattuple / hypopg extensions (spec 1.2, 3.7). Whether
/// pg_stat_statements is actually loaded is read by touching it: <c>shared_preload_libraries</c>
/// is superuser-only, and the extension answers 55000 when it is installed but not preloaded.
/// </summary>
public sealed class PostgresProbe : IDbaProbe
{
    internal const string ProbeSql = """
        SELECT
            version(),
            current_setting('server_version_num')::int,
            pg_is_in_recovery(),
            current_setting('transaction_read_only'),
            pg_has_role(current_user, 'pg_read_all_stats', 'MEMBER'),
            coalesce((SELECT array_agg(extname::text ORDER BY extname) FROM pg_extension
                      WHERE extname IN ('pg_stat_statements', 'pgstattuple', 'hypopg')), ARRAY[]::text[])
        """;

    internal const string StatementsInfoSql = "SELECT 1 FROM pg_stat_statements_info";
    internal const string StatementsLegacySql = "SELECT 1 FROM pg_stat_statements LIMIT 1";

    public const string StatementsRemedy =
        "Add pg_stat_statements to shared_preload_libraries, restart the server, then run CREATE EXTENSION pg_stat_statements;";

    public async Task<DbaCapabilities> ProbeAsync(DbaSession session, CancellationToken ct)
    {
        var b = new DbaProbeBuilder(BifrostDbProvider.PostgreSql);
        await using var conn = await session.OpenAsync(ct);
        bool readAllStats;
        string[] extensions;
        await using (var cmd = session.Command(conn, ProbeSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            var version = r.GetString(0);
            var versionNum = r.GetInt32(1);
            b.Version = (versionNum / 10000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "." +
                        (versionNum % 10000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            b.MajorVersion = versionNum / 10000;
            b.Edition = version;
            var inRecovery = r.GetBoolean(2);
            var txReadOnly = string.Equals(r.GetString(3), "on", StringComparison.OrdinalIgnoreCase);
            readAllStats = r.GetBoolean(4);
            extensions = r.GetFieldValue<string[]>(5);

            b.Flag(DbaCapabilityFlags.PgInRecovery, inRecovery);
            b.Flag(DbaCapabilityFlags.PgReadAllStats, readAllStats);
            b.Flag(DbaCapabilityFlags.PgStatStatements, extensions.Contains("pg_stat_statements"));
            b.Flag(DbaCapabilityFlags.PgStatTuple, extensions.Contains("pgstattuple"));
            b.Flag(DbaCapabilityFlags.HypoPg, extensions.Contains("hypopg"));

            if (inRecovery)
            {
                b.CanWriteDdl = DbaWriteAbility.No;
                b.ReadOnlyReason = "This server is a read-only standby.";
            }
            else if (txReadOnly)
            {
                b.CanWriteDdl = DbaWriteAbility.No;
                b.ReadOnlyReason = "This connection is read-only.";
            }
            else
            {
                // Per-object ownership / MAINTAIN is checked at preview.
                b.CanWriteDdl = DbaWriteAbility.Yes;
            }
        }

        var statementsLoaded = b.Has(DbaCapabilityFlags.PgStatStatements)
            && await b.TryAsync(session, conn, b.MajorVersion >= 14 ? StatementsInfoSql : StatementsLegacySql, ct);
        b.Flag(DbaCapabilityFlags.PgStatStatementsPreloaded, statementsLoaded);

        if (!b.Has(DbaCapabilityFlags.PgStatStatements))
            b.Missing(DbaFeatures.TopQueries, DbaReasonCode.ExtensionMissing, "pg_stat_statements is not installed.", StatementsRemedy);
        else if (!statementsLoaded)
            b.Missing(DbaFeatures.TopQueries, DbaReasonCode.ExtensionMissing, "pg_stat_statements is installed but not loaded by the server.", StatementsRemedy);
        else if (!readAllStats)
            b.Partial(DbaFeatures.TopQueries, DbaReasonCode.Permission, "Other users' statement text is hidden by the server.", "GRANT pg_read_all_stats TO <your login>;");

        if (!b.Has(DbaCapabilityFlags.PgStatTuple))
            b.Partial(DbaFeatures.IndexHealth, DbaReasonCode.ExtensionMissing,
                "Density and bloat are estimated; install pgstattuple for measured density.", "CREATE EXTENSION pgstattuple;");
        if (!b.Has(DbaCapabilityFlags.HypoPg))
            b.Partial(DbaFeatures.Advisor, DbaReasonCode.ExtensionMissing,
                "Engine-level advice is a heuristic; install hypopg for what-if costs.", "CREATE EXTENSION hypopg;");
        b.Missing(DbaFeatures.QueryStore, DbaReasonCode.NotApplicable, "Query Store is a SQL Server feature; this view uses pg_stat_statements.");

        if (!readAllStats)
        {
            const string remedy = "GRANT pg_read_all_stats TO <your login>;";
            b.Partial(DbaFeatures.Monitor, DbaReasonCode.Permission, "Partial: other users' statements are hidden.", remedy);
            b.ServerCapturePartial(DbaReasonCode.Permission, "Partial: other users' statements are hidden.", remedy);
        }
        return b.Build();
    }
}
