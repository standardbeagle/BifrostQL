using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// SQL Server's level 1 (spec 2f): the missing-index DMVs for the current database, ranked by
/// improvement = avg_total_user_cost × avg_user_impact/100 × (user_seeks + user_scans), each turned
/// into a pattern (equality columns, then inequality columns, then included columns) that goes
/// through the same naming, limits and overlap checks as workload advice. Needs VIEW SERVER STATE
/// (2022: VIEW SERVER PERFORMANCE STATE); without it levels 2 and 3 still work. The counters reset
/// when the server restarts, which the notes say.
/// </summary>
public sealed partial class SqlServerAdvisorSource : IndexAdvisorSource
{
    internal const string MissingIndexSql = """
        SELECT TOP (200) d.object_id, d.equality_columns, d.inequality_columns, d.included_columns,
               s.user_seeks + s.user_scans, s.avg_total_user_cost, s.avg_user_impact,
               CONVERT(nvarchar(33), i.sqlserver_start_time, 126)
          FROM sys.dm_db_missing_index_details d
          JOIN sys.dm_db_missing_index_groups g ON g.index_handle = d.index_handle
          JOIN sys.dm_db_missing_index_group_stats s ON s.group_handle = g.index_group_handle
         CROSS JOIN sys.dm_os_sys_info i
         WHERE d.database_id = DB_ID()
         ORDER BY s.avg_total_user_cost * s.avg_user_impact * (s.user_seeks + s.user_scans) DESC
        """;

    public const string NeedsServerState = "Engine suggestions need VIEW SERVER STATE; Workload and Covering set still work.";

    protected override IAdvisorCatalog Catalog { get; } = new SqlServerAdvisorCatalog();

    protected override string TopQuerySource => "cache";

    protected override async Task<EngineAdvice> EngineAdviceAsync(DbaSession session, DbConnection conn, IReadOnlyList<AdvisorTable> tables, bool level1, CancellationToken ct)
    {
        if (!level1)
            return EngineAdvice.None();
        if (!session.Capabilities.Has(DbaCapabilityFlags.ViewServerState))
            return EngineAdvice.None(new DbaUnavailable(DbaReasonCode.Permission, NeedsServerState, SqlServerProbeRemedy, DbaFeatures.Advisor));

        var byObject = new Dictionary<long, AdvisorTable>();
        foreach (var t in tables)
            byObject[DbaNodeRefCodec.Parse(t.Ref, BifrostDbProvider.SqlServer).Number('o')] = t;

        var patterns = new List<AccessPattern>();
        var notes = new List<string>();
        try
        {
            await using var cmd = session.Command(conn, MissingIndexSql);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            string? since = null;
            while (await r.ReadAsync(ct))
            {
                since ??= r.IsDBNull(7) ? null : r.GetString(7);
                if (!byObject.TryGetValue(r.GetInt32(0), out var table))
                    continue;
                var eq = Columns(table, r.IsDBNull(1) ? null : r.GetString(1));
                var range = Columns(table, r.IsDBNull(2) ? null : r.GetString(2));
                var include = Columns(table, r.IsDBNull(3) ? null : r.GetString(3));
                if (eq.Count + range.Count == 0)
                    continue;
                var uses = Convert.ToDouble(r.GetValue(4), CultureInfo.InvariantCulture);
                var cost = Convert.ToDouble(r.GetValue(5), CultureInfo.InvariantCulture);
                var fingerprint = "mi:" + string.Join(",", eq.Concat(range)) + "@" + table.Name;
                patterns.Add(new AccessPattern(table, eq, range, [], eq.Concat(range).Concat(include).ToHashSet(StringComparer.Ordinal),
                    false, Math.Max(1, uses), fingerprint, "engine", cost));
            }
            if (since is not null)
                notes.Add($"SQL Server's missing-index counters cover the time since the server started ({since}); they reset on restart.");
        }
        catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, BifrostDbProvider.SqlServer, DbaFeatures.Advisor, out var why))
        {
            return EngineAdvice.None(why);
        }
        return new EngineAdvice(patterns, [], notes);
    }

    private const string SqlServerProbeRemedy = "GRANT VIEW SERVER STATE TO <your login>;";

    /// <summary>"[a], [b]" from the DMV, kept only when the column is in the catalog.</summary>
    internal static List<string> Columns(AdvisorTable table, string? list)
    {
        if (string.IsNullOrEmpty(list)) return [];
        return Bracketed().Matches(list)
            .Select(m => m.Groups[1].Value.Replace("]]", "]", StringComparison.Ordinal))
            .Select(name => table.Column(name)?.Name)
            .Where(n => n is not null)
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    [GeneratedRegex(@"\[((?:[^\]]|\]\])*)\]")]
    private static partial Regex Bracketed();
}
