using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.IndexHealth;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Maintenance;

/// <summary>
/// SQL Server maintenance DDL (spec 1.1): <c>ALTER INDEX … REBUILD</c> (ONLINE where the edition
/// allows it, FILLFACTOR, DATA_COMPRESSION, one partition), <c>ALTER INDEX … REORGANIZE</c>,
/// <c>ALTER TABLE … REBUILD</c> for a heap, and <c>UPDATE STATISTICS</c>. Each target is
/// re-resolved by id and its ALTER permission checked with <c>HAS_PERMS_BY_NAME</c>; the text is
/// built by <see cref="Render"/> from those catalog names only.
/// </summary>
public sealed class SqlServerMaintenanceDdl : IDbaDdlActions
{
    public const string Offered = "rebuild, reorganize and update statistics";
    public const string NoAlterReason = "Your login does not have ALTER on this table.";
    public const string HeapReorganize = "A heap has no index to reorganize; rebuild it instead.";
    public const string DisabledReorganize = "A disabled index cannot be reorganized; rebuild it to enable it.";
    public const string OfflineWarning = "This rebuild is offline: the table is locked while it runs.";
    public const string OnlineUnavailableWarning = "ONLINE rebuilds need Enterprise, Developer or Azure SQL; this one runs offline and locks the table.";
    public const string OnlineWarning = "ONLINE = ON keeps the table readable and writable; it takes brief locks at the start and end.";
    public const string EnableWarning = "Rebuilding a disabled index enables it.";
    public const string PartitionFillFactorWarning = "FILLFACTOR applies to a whole index, so it is left out of a one-partition rebuild.";

    /// <summary>A target as the catalog resolved it. <see cref="Database"/> is set only when it is not the connection's own.</summary>
    public sealed record Target(
        string? Database, string Schema, string Table, string? Index, bool Heap, int? Partition, bool Disabled, bool CanAlter, long? Bytes);

    internal const string ResolveSql = """
        SELECT s.name, o.name, i.name, i.index_id, i.type, i.is_disabled,
               HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), N'OBJECT', N'ALTER'),
               (SELECT COUNT(*) FROM sys.partitions p
                 WHERE p.object_id = o.object_id AND p.index_id = ISNULL(@i, p.index_id)
                   AND (@p IS NULL OR p.partition_number = @p))
          FROM sys.objects o
          JOIN sys.schemas s ON s.schema_id = o.schema_id
          LEFT JOIN sys.indexes i ON i.object_id = o.object_id AND i.index_id = @i
         WHERE o.object_id = @o AND o.type = 'U' AND o.is_ms_shipped = 0
        """;

    internal const string SizeSql = """
        SELECT SUM(used_page_count) * CAST(8192 AS bigint) FROM sys.dm_db_partition_stats
         WHERE object_id = @o AND (@i IS NULL OR index_id = @i) AND (@p IS NULL OR partition_number = @p)
        """;

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        if (request.Action is not ("rebuild" or "reorganize" or "update-statistics"))
            return MaintenanceDdl.NotOnThisEngine(request.Action, Offered);
        MaintenanceDdl.RequireTargets(request);

        var targets = new List<Target>();
        foreach (var node in request.Targets)
            targets.Add(await ResolveAsync(session, node, ct));

        var online = session.Capabilities.Has(DbaCapabilityFlags.OnlineIndexOps);
        var statements = new List<string>();
        var warnings = new List<string>();
        string? cannot = null;
        foreach (var target in targets)
        {
            var (sql, w, refusal) = Render(session.Dialect, request.Action, target, request.Options, online);
            if (sql is null)
                return DbaSection<DbaDdlPlan>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Maintenance, refusal!));
            statements.Add(sql);
            warnings.AddRange(w);
            cannot ??= target.CanAlter ? refusal : NoAlterReason;
        }
        long? bytes = targets.All(t => t.Bytes is null) ? null : targets.Sum(t => t.Bytes ?? 0);
        return MaintenanceDdl.Plan(request.Action, statements, false, warnings, cannot, bytes);
    }

    /// <summary>
    /// The statement for one resolved target: text, warnings, and (for an action that cannot run
    /// on it) the reason with a null statement, or (for one that can render but not apply) the
    /// reason with the statement. Pure: names come only from <paramref name="target"/>.
    /// </summary>
    public static (string? Sql, IReadOnlyList<string> Warnings, string? Refusal) Render(
        ISqlDialect dialect, string action, Target target, DbaDdlOptions options, bool onlineSupported)
    {
        var obj = (target.Database is null ? "" : dialect.EscapeIdentifier(target.Database) + ".")
                  + dialect.EscapeIdentifier(target.Schema) + "." + dialect.EscapeIdentifier(target.Table);
        var partition = target.Partition is { } p ? " PARTITION = " + p.ToString(CultureInfo.InvariantCulture) : "";
        var warnings = new List<string>();

        switch (action)
        {
            case "update-statistics":
                return ($"UPDATE STATISTICS {obj}" + (target.Index is null || target.Heap ? "" : " " + dialect.EscapeIdentifier(target.Index)), warnings, null);

            case "reorganize":
                if (target.Heap)
                    return (null, warnings, HeapReorganize);
                var reorganize = target.Index is null
                    ? $"ALTER INDEX ALL ON {obj} REORGANIZE"
                    : $"ALTER INDEX {dialect.EscapeIdentifier(target.Index)} ON {obj} REORGANIZE{partition}";
                return (reorganize, warnings, target.Disabled ? DisabledReorganize : null);

            default:
                var with = new List<string>();
                var useOnline = options.Online ?? onlineSupported;
                if (useOnline && onlineSupported)
                {
                    with.Add("ONLINE = ON");
                    warnings.Add(OnlineWarning);
                }
                else
                {
                    warnings.Add(useOnline ? OnlineUnavailableWarning : OfflineWarning);
                }
                if (options.FillFactor is { } fill)
                {
                    if (target.Partition is null && !target.Heap)
                        with.Add("FILLFACTOR = " + Math.Clamp(fill, 1, 100).ToString(CultureInfo.InvariantCulture));
                    else
                        warnings.Add(PartitionFillFactorWarning);
                }
                if (options.Compression is { } compression)
                {
                    with.Add("DATA_COMPRESSION = " + compression switch
                    {
                        "row" => "ROW",
                        "page" => "PAGE",
                        _ => "NONE",
                    });
                }
                if (target.Disabled)
                    warnings.Add(EnableWarning);
                var suffix = with.Count == 0 ? "" : " WITH (" + string.Join(", ", with) + ")";
                var rebuild = target.Heap
                    ? $"ALTER TABLE {obj} REBUILD{partition}{suffix}"
                    : target.Index is null
                        ? $"ALTER INDEX ALL ON {obj} REBUILD{suffix}"
                        : $"ALTER INDEX {dialect.EscapeIdentifier(target.Index)} ON {obj} REBUILD{partition}{suffix}";
                return (rebuild, warnings, null);
        }
    }

    private static async Task<Target> ResolveAsync(DbaSession session, DbaNodeRef node, CancellationToken ct)
    {
        var id = MaintenanceDdl.Parse(node, session.Engine);
        if (!id.TryNumber('o', out var objectId))
            throw new ArgumentException("dba-ddl-preview: maintenance targets a table, an index or a partition.");
        long? indexId = id.TryNumber('i', out var i) ? i : null;
        int? partition = id.TryNumber('p', out var p) ? (int)p : null;

        string? database = null;
        if (id.TryNumber('d', out var dbId))
        {
            await using var conn = await session.OpenAsync(ct);
            await using var cmd = session.Command(conn, SqlServerIndexHealth.DatabaseSql);
            Long(cmd, "@d", dbId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw MaintenanceDdl.Missing(node);
            database = r.GetInt32(1) == 1 ? null : r.GetString(0);
        }

        await using (var conn = await session.OpenAsync(database, ct))
        {
            Target target;
            await using (var cmd = session.Command(conn, ResolveSql))
            {
                Long(cmd, "@o", objectId);
                Long(cmd, "@i", indexId);
                Long(cmd, "@p", partition);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct))
                    throw MaintenanceDdl.Missing(node);
                if ((indexId is not null && r.IsDBNull(3)) || Convert.ToInt64(r.GetValue(7), CultureInfo.InvariantCulture) == 0)
                    throw MaintenanceDdl.Missing(node);
                var heap = !r.IsDBNull(4) && Convert.ToInt32(r.GetValue(4), CultureInfo.InvariantCulture) == 0;
                target = new Target(
                    database, r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), heap,
                    partition, !r.IsDBNull(5) && r.GetBoolean(5),
                    !r.IsDBNull(6) && Convert.ToInt32(r.GetValue(6), CultureInfo.InvariantCulture) == 1, null);
            }
            try
            {
                await using var size = session.Command(conn, SizeSql);
                Long(size, "@o", objectId);
                Long(size, "@i", indexId);
                Long(size, "@p", partition);
                if (await size.ExecuteScalarAsync(ct) is long bytes)
                    target = target with { Bytes = bytes };
            }
            catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.Maintenance, out _))
            {
                // Sizes need VIEW DATABASE STATE; the estimate is then unknown, not an error.
            }
            return target;
        }
    }

    private static void Long(DbCommand cmd, string name, long? value)
    {
        var p = DbaSession.Param(cmd, name, value);
        p.DbType = DbType.Int64;
    }
}
