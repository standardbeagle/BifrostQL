using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Probe;

/// <summary>
/// MySQL 8: version, read-only switches, performance_schema, the PROCESS / INDEX / ALTER
/// privileges of the current account (global or on the current schema) and the
/// events_statements_history_long consumer state (spec 1.3, 3.7).
/// </summary>
public sealed class MySqlProbe : IDbaProbe
{
    internal const string ProbeSql = """
        SELECT VERSION(), @@version_comment, @@read_only, @@super_read_only, @@transaction_read_only, @@performance_schema
        """;

    // The current account as information_schema spells a grantee: 'user'@'host'.
    internal const string PrivilegesSql = """
        SELECT PRIVILEGE_TYPE FROM information_schema.USER_PRIVILEGES
         WHERE GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''')
        UNION
        SELECT PRIVILEGE_TYPE FROM information_schema.SCHEMA_PRIVILEGES
         WHERE GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''')
           AND TABLE_SCHEMA = DATABASE()
        """;

    internal const string DigestReadableSql = "SELECT 1 FROM performance_schema.events_statements_summary_by_digest LIMIT 0";

    internal const string HistoryLongSql =
        "SELECT ENABLED FROM performance_schema.setup_consumers WHERE NAME = 'events_statements_history_long'";

    public const string PerformanceSchemaOff = "performance_schema is off on this server; it can only be enabled at startup.";

    public async Task<DbaCapabilities> ProbeAsync(DbaSession session, CancellationToken ct)
    {
        var b = new DbaProbeBuilder(BifrostDbProvider.MySql);
        await using var conn = await session.OpenAsync(ct);
        bool readOnly, performanceSchema;
        await using (var cmd = session.Command(conn, ProbeSql))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            b.Version = r.GetString(0);
            b.MajorVersion = DbaProbeBuilder.Major(b.Version);
            b.Edition = r.IsDBNull(1) ? null : r.GetString(1);
            readOnly = Convert.ToInt64(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture) != 0
                || Convert.ToInt64(r.GetValue(3), System.Globalization.CultureInfo.InvariantCulture) != 0
                || Convert.ToInt64(r.GetValue(4), System.Globalization.CultureInfo.InvariantCulture) != 0;
            performanceSchema = Convert.ToInt64(r.GetValue(5), System.Globalization.CultureInfo.InvariantCulture) != 0;
        }

        var privileges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var privilegesRead = await b.TryAsync(session, conn, PrivilegesSql, ct, async r =>
        {
            while (await r.ReadAsync(ct))
                privileges.Add(r.GetString(0));
        });

        var digestReadable = performanceSchema && await b.TryAsync(session, conn, DigestReadableSql, ct);
        var historyLong = false;
        if (performanceSchema)
        {
            await b.TryAsync(session, conn, HistoryLongSql, ct, async r =>
            {
                if (await r.ReadAsync(ct))
                    historyLong = string.Equals(r.GetString(0), "YES", StringComparison.OrdinalIgnoreCase);
            });
        }

        b.Flag(DbaCapabilityFlags.PerformanceSchema, digestReadable);
        b.Flag(DbaCapabilityFlags.MySqlProcess, privileges.Contains("PROCESS"));
        b.Flag(DbaCapabilityFlags.HistoryLongEnabled, historyLong);

        if (readOnly)
        {
            b.CanWriteDdl = DbaWriteAbility.No;
            b.ReadOnlyReason = "This server is read-only.";
        }
        else if (!privilegesRead)
        {
            b.CanWriteDdl = DbaWriteAbility.Unknown;
        }
        else if (privileges.Contains("INDEX") && privileges.Contains("ALTER"))
        {
            b.CanWriteDdl = DbaWriteAbility.Yes;
        }
        else
        {
            b.CanWriteDdl = DbaWriteAbility.No;
            b.ReadOnlyReason = "Your account does not have INDEX and ALTER on this database.";
        }

        if (!privileges.Contains("PROCESS"))
        {
            b.Partial(DbaFeatures.Tree, DbaReasonCode.Permission, "The files level needs PROCESS; tables still list under the schema.", "GRANT PROCESS ON *.* TO <your account>;");
            b.Partial(DbaFeatures.Monitor, DbaReasonCode.Permission, "Partial: only your sessions are visible.", "GRANT PROCESS ON *.* TO <your account>;");
        }
        b.Partial(DbaFeatures.IndexHealth, DbaReasonCode.NotApplicable, "Fragmentation is estimated from free space; MySQL does not measure it.");
        b.Missing(DbaFeatures.QueryStore, DbaReasonCode.NotApplicable, "Query Store is a SQL Server feature; this view uses the statement digest summary.");
        if (b.MajorVersion == 8 && IsBefore(b.Version, 8, 0, 18))
            b.Missing(DbaFeatures.ActualPlans, DbaReasonCode.Version, "Actual plans need MySQL 8.0.18 or later.");

        if (!digestReadable)
        {
            var (code, sentence, remedy) = performanceSchema
                ? (DbaReasonCode.Permission, "This view needs SELECT on performance_schema.", "GRANT SELECT ON performance_schema.* TO <your account>;")
                : (DbaReasonCode.FeatureOff, PerformanceSchemaOff, (string?)null);
            b.Missing(DbaFeatures.IndexUsage, code, sentence, remedy);
            b.Missing(DbaFeatures.TopQueries, code, sentence, remedy);
            b.Partial(DbaFeatures.Monitor, code, sentence, remedy);
            b.Partial(DbaFeatures.Advisor, code, sentence, remedy);
            b.ServerCaptureMissing(code, sentence, remedy);
        }
        return b.Build();
    }

    private static bool IsBefore(string version, int major, int minor, int patch)
    {
        var parts = version.Split('-')[0].Split('.');
        int Part(int i) => i < parts.Length && int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
        return (Part(0), Part(1), Part(2)).CompareTo((major, minor, patch)) < 0;
    }
}
