using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// PostgreSQL's level 1 (spec 2f): Postgres keeps no missing-index statistics, so this is the
/// seq-scan heuristic: tables whose sequential scans read many times their rows
/// (<c>pg_stat_user_tables</c>) are named in the notes, and the statements pg_stat_statements
/// recorded (when the library is loaded) are analyzed into suggestions labelled
/// <c>heuristic</c>. The same statements are the last-resort workload for levels 2 and 3.
/// hypopg what-if costs are not used: its absence is reported by the probe.
/// </summary>
public sealed class PostgresAdvisorSource : IndexAdvisorSource
{
    internal const string HotTablesSql = """
        SELECT relid::bigint, seq_scan, seq_tup_read, coalesce(idx_scan, 0), n_live_tup
          FROM pg_stat_user_tables
         WHERE seq_scan > 0 AND seq_tup_read > 10 * greatest(n_live_tup, 1) AND n_live_tup >= 1000
         ORDER BY seq_tup_read DESC
         LIMIT 20
        """;

    // total_exec_time and toplevel arrived in 13 and 14; the column set is chosen by version.
    internal const string StatementsSql = """
        SELECT queryid::text, query, calls, (total_exec_time * 1000)::bigint, shared_blks_hit + shared_blks_read
          FROM pg_stat_statements
         WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND toplevel
         ORDER BY shared_blks_hit + shared_blks_read DESC
         LIMIT 200
        """;

    internal const string StatementsSql13 = """
        SELECT queryid::text, query, calls, (total_exec_time * 1000)::bigint, shared_blks_hit + shared_blks_read
          FROM pg_stat_statements
         WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
         ORDER BY shared_blks_hit + shared_blks_read DESC
         LIMIT 200
        """;

    internal const string StatementsSqlBefore13 = """
        SELECT queryid::text, query, calls, (total_time * 1000)::bigint, shared_blks_hit + shared_blks_read
          FROM pg_stat_statements
         WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
         ORDER BY shared_blks_hit + shared_blks_read DESC
         LIMIT 200
        """;

    protected override IAdvisorCatalog Catalog { get; } = new PostgresAdvisorCatalog();

    protected override string TopQuerySource => "statements";

    protected override async Task<EngineAdvice> EngineAdviceAsync(DbaSession session, DbConnection conn, IReadOnlyList<AdvisorTable> tables, bool level1, CancellationToken ct)
    {
        var notes = new List<string>();
        if (level1)
        {
            var byOid = tables.ToDictionary(t => DbaNodeRefCodec.Parse(t.Ref, BifrostDbProvider.PostgreSql).Number('r'));
            await using var cmd = session.Command(conn, HotTablesSql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!byOid.TryGetValue(r.GetInt64(0), out var t)) continue;
                var scans = r.GetInt64(1);
                var read = r.GetInt64(2);
                notes.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{t.DisplayName}: {scans:N0} sequential scans read {read:N0} rows ({read / (double)Math.Max(1, r.GetInt64(4)):N0}× the table) against {r.GetInt64(3):N0} index scans. Record its workload for column-level advice."));
            }
        }

        if (!session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded))
        {
            var why = new DbaUnavailable(DbaReasonCode.ExtensionMissing,
                "Statement-level engine advice needs pg_stat_statements; the table heuristic still shows.", Probe.PostgresProbe.StatementsRemedy, DbaFeatures.Advisor);
            return new EngineAdvice([], [], notes, why);
        }

        var sql = session.Capabilities.MajorVersion switch
        {
            >= 14 => StatementsSql,
            13 => StatementsSql13,
            _ => StatementsSqlBefore13,
        };
        var statements = new List<DbaWorkloadStatement>();
        try
        {
            await using var cmd = session.Command(conn, sql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(1)) continue; // "<insufficient privilege>" arrives as text; NULL never helps
                statements.Add(new DbaWorkloadStatement("pgss:" + (r.IsDBNull(0) ? "?" : r.GetString(0)), r.GetString(1), r.GetInt64(2),
                    r.IsDBNull(3) ? 0 : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4), null));
            }
        }
        catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, BifrostDbProvider.PostgreSql, DbaFeatures.Advisor, out var why))
        {
            return new EngineAdvice([], [], notes, why);
        }
        return new EngineAdvice([], statements, notes);
    }
}
