using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools.Finders.ProfileSql;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.Finders;

/// <summary>
/// Orphans, duplicates and column profiles (spec G4) on every engine. The engine classes only
/// pick their <see cref="FinderDialect"/>; the statements are <see cref="FinderSql"/>'s. A
/// failure on one link or one column (a type the engine cannot group or compare) becomes that
/// link's or column's note and the rest still run; a permission or timeout error escapes to the
/// handler's classifier and greys the section.
/// </summary>
public abstract class FindersCore : IDbaDataFinders
{
    protected FindersCore(FinderDialect dialect) => Dialect = dialect;

    public FinderDialect Dialect { get; }

    /// <summary>The note on a link or column whose statement the database refused.</summary>
    public const string RefusedNote = "The database could not run this check on these columns (their types cannot be compared or grouped).";

    /// <summary>The note on a column whose statistics overflowed the engine's arithmetic (values near the float range).</summary>
    public const string OverflowNote = "The database overflowed while computing this column's statistics: its values are too large to sum or average.";

    /// <summary>The duplicates section when the engine cannot group the chosen columns (xml, json, LOBs).</summary>
    public static string NotGroupableSentence(IEnumerable<ColumnDto> columns) =>
        $"The database cannot compare or group {string.Join(", ", columns.Select(c => $"{c.DbName} ({c.DataType})"))}, so it cannot find duplicates on them. Choose other columns.";

    /// <summary>
    /// True for an arithmetic overflow: SQLSTATE 22003 (Postgres, MySQL) or SQL Server's
    /// "Arithmetic overflow" (8115), which carries no SQLSTATE.
    /// </summary>
    internal static bool IsOverflow(DbException ex) =>
        ex.SqlState == "22003" || ex.Message.Contains("overflow", StringComparison.OrdinalIgnoreCase);

    public const string EnforcedNote = "The database enforces this foreign key, so it can have no orphans.";

    // ---- orphans ------------------------------------------------------------------------

    public async Task<DbaSection<DbaOrphans>> FindOrphansAsync(DbaSession session, IReadOnlyList<TableLinkDto> links, DbaFindOrphansRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        var trusted = await TrustedAsync(session, conn, ct);
        var results = new List<DbaOrphanLink>();
        foreach (var link in links)
        {
            ct.ThrowIfCancellationRequested();
            var child = new DbaTableName(link.ChildTable.TableSchema, link.ChildTable.DbName);
            var parent = new DbaTableName(link.ParentTable.TableSchema, link.ParentTable.DbName);
            var childCols = link.ChildIds.Select(c => c.DbName).ToList();
            var parentCols = link.ParentIds.Select(c => c.DbName).ToList();
            var source = link.RelationshipKind == TableLinkRelationshipKind.ForeignKey ? "constraint" : "inferred";
            var enforced = source == "constraint" && link.ConstraintName is { } name
                && trusted.Contains(TrustKey(link.ChildTable.TableSchema, link.ChildTable.DbName, name));
            if (enforced && !request.IncludeEnforced)
            {
                results.Add(new DbaOrphanLink(child, parent, childCols, parentCols, source, true, EnforcedNote, [], 0, 0, false));
                continue;
            }

            try
            {
                await using var cmd = session.Command(conn, FinderSql.Orphans(Dialect, link, request.Limit + 1));
                var values = new List<DbaOrphanValue>();
                long rows = 0, distinct = 0;
                var truncated = false;
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    var keys = childCols.Count;
                    while (await reader.ReadAsync(ct))
                    {
                        rows = DataValues.ToLong(reader.GetValue(keys + 1));
                        distinct = DataValues.ToLong(reader.GetValue(keys + 2));
                        if (values.Count == request.Limit)
                        {
                            truncated = true;
                            break;
                        }
                        var parts = new object?[keys];
                        for (var i = 0; i < keys; i++)
                            parts[i] = DataValues.ToWire(DbCell.Read(reader, i));
                        values.Add(new DbaOrphanValue(parts, DataValues.ToLong(reader.GetValue(keys))));
                    }
                }
                results.Add(new DbaOrphanLink(child, parent, childCols, parentCols, source, enforced, null, values, rows, distinct, truncated));
            }
            catch (DbException ex) when (!IsClassified(ex, session))
            {
                BifrostErrorSink.Handled(nameof(FindersCore),
                    $"orphan scan of {child.Schema}.{child.Name} -> {parent.Schema}.{parent.Name} was refused; reported as a note.", ex);
                results.Add(new DbaOrphanLink(child, parent, childCols, parentCols, source, enforced, RefusedNote, [], 0, 0, false));
            }
        }
        return DbaSection<DbaOrphans>.Ok(new DbaOrphans(results, links.Count));
    }

    private static string TrustKey(string schema, string table, string constraint) => StringNormalizer.Normalize($"{schema}\u0001{table}\u0001{constraint}");

    private async Task<HashSet<string>> TrustedAsync(DbaSession session, DbConnection conn, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (Dialect.TrustedForeignKeys is not { } sql)
            return set;
        await using var cmd = session.Command(conn, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            set.Add(TrustKey(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return set;
    }

    /// <summary>A permission, timeout or similar the handler turns into the section's reason.</summary>
    private static bool IsClassified(Exception ex, DbaSession session) =>
        DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.DataFinders, out _);

    // ---- duplicates ---------------------------------------------------------------------

    public async Task<DbaSection<DbaDuplicates>> FindDuplicatesAsync(DbaSession session, IDbTable table, IReadOnlyList<ColumnDto> columns, DbaFindDuplicatesRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        var window = request.Limit + 1;
        var groups = new List<(object?[] Values, long Count)>();
        long totalGroups = 0, totalRows = 0;
        var truncated = false;
        try
        {
            await using (var cmd = session.Command(conn, FinderSql.DuplicateGroups(Dialect, table, columns, request.NullsEqual, window)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    totalGroups = DataValues.ToLong(reader.GetValue(columns.Count + 1));
                    totalRows = DataValues.ToLong(reader.GetValue(columns.Count + 2));
                    if (groups.Count == request.Limit)
                    {
                        truncated = true;
                        break;
                    }
                    var values = new object?[columns.Count];
                    for (var i = 0; i < columns.Count; i++)
                        values[i] = DbCell.Read(reader, i);
                    groups.Add((values, DataValues.ToLong(reader.GetValue(columns.Count))));
                }
            }
        }
        catch (DbException ex) when (!IsClassified(ex, session))
        {
            // A type the engine cannot GROUP BY (SQL Server xml, Postgres json): the section says
            // so in words, as orphans and profile do, instead of the engine's raw error.
            BifrostErrorSink.Handled(nameof(FindersCore),
                $"duplicate scan of {table.TableSchema}.{table.DbName} was refused; reported as a reason.", ex);
            return DbaSection<DbaDuplicates>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.DataFinders, NotGroupableSentence(columns)));
        }

        var keys = table.KeyColumns.ToList();
        var samples = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (keys.Count > 0 && groups.Count > 0)
        {
            await using var cmd = session.Command(conn,
                FinderSql.DuplicateSamples(Dialect, table, columns, keys, request.NullsEqual, window, DbaFindDuplicatesRequest.SampleKeys));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var group = DataValues.KeyText(Enumerable.Range(0, columns.Count).Select(reader.GetValue));
                var key = DataValues.KeyText(Enumerable.Range(columns.Count, keys.Count).Select(reader.GetValue));
                if (!samples.TryGetValue(group, out var list))
                    samples[group] = list = [];
                list.Add(key);
            }
        }

        var result = groups.Select(g => new DbaDuplicateGroup(
            g.Values.Select(DataValues.ToWire).ToArray(),
            g.Count,
            samples.TryGetValue(DataValues.KeyText(g.Values), out var keysOf) ? keysOf : [])).ToList();
        return DbaSection<DbaDuplicates>.Ok(new DbaDuplicates(
            new DbaTableName(table.TableSchema, table.DbName),
            columns.Select(c => c.DbName).ToList(),
            keys.Select(k => k.DbName).ToList(),
            result, totalGroups, totalRows, truncated));
    }

    // ---- profile ------------------------------------------------------------------------

    public async Task<DbaSection<DbaTableProfile>> ProfileAsync(DbaSession session, IDbTable table, IReadOnlyList<ColumnDto> columns, DbaProfileColumnsRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        long rows;
        await using (var count = session.Command(conn, FinderSql.RowCount(Dialect, table)))
            rows = DataValues.ToLong(await count.ExecuteScalarAsync(ct));

        var sampled = request.Sample == "auto" && rows > DbaProfileColumnsRequest.SampleAbove;
        var percent = sampled
            ? (int)Math.Clamp(Math.Ceiling(100.0 * DbaProfileColumnsRequest.SampleRows / rows), 1, 100)
            : 100;
        string? sampleNote = null;
        if (sampled)
        {
            sampleNote = Dialect.TableSample("t", 1, "s") is not null
                ? $"Sampled: about {percent}% of the table's pages (TABLESAMPLE), of {rows:N0} rows."
                : $"Sampled: the first {DbaProfileColumnsRequest.SampleRows:N0} rows by key, of {rows:N0} rows.";
        }

        var src = FinderSql.Source(Dialect, table, sampled, percent, DbaProfileColumnsRequest.SampleRows);
        var picked = columns.Take(request.Limit).ToList();
        var profiles = new List<DbaColumnProfile>(picked.Count);
        foreach (var column in picked)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                profiles.Add(await ProfileColumnAsync(session, conn, src, column, sampled, ct));
            }
            catch (DbException ex) when (!IsClassified(ex, session))
            {
                BifrostErrorSink.Handled(nameof(FindersCore),
                    $"profile of {table.TableSchema}.{table.DbName}.{column.DbName} was refused; reported as a note.", ex);
                profiles.Add(Empty(column, Family(column), IsOverflow(ex) ? OverflowNote : RefusedNote));
            }
        }
        return DbaSection<DbaTableProfile>.Ok(new DbaTableProfile(
            new DbaTableName(table.TableSchema, table.DbName), rows, sampled, sampleNote, profiles, columns.Count > picked.Count));
    }

    private string Family(ColumnDto column) => TypeFamilies.FamilyOf(Dialect.Engine, column.DataType);

    private static DbaColumnProfile Empty(ColumnDto column, string family, string? note) =>
        new(column.DbName, column.DataType, family, 0, 0, null, false, null, null, null, null, null, null, null, null,
            null, null, null, null, null, null, [], [], note);

    private async Task<DbaColumnProfile> ProfileColumnAsync(DbaSession session, DbConnection conn, string src, ColumnDto column, bool sampled, CancellationToken ct)
    {
        var d = Dialect;
        var c = FinderSql.Col(d, "s", column);
        var family = Family(column);
        var p = Empty(column, family, null);

        switch (family)
        {
            case TypeFamilies.Number:
            {
                object?[] r;
                try
                {
                    r = await RowAsync(session, conn, FinderSql.NumberStats(d, src, c), ct);
                }
                catch (DbException ex) when (IsOverflow(ex))
                {
                    // Mean and spread square the values; near the float range that overflows. The
                    // counts, range, percentiles and histogram do not: read them without the moments.
                    BifrostErrorSink.Handled(nameof(FindersCore), $"mean of {column.DbName} overflowed; profiled without it.", ex);
                    r = await RowAsync(session, conn, FinderSql.NumberStats(d, src, c, moments: false), ct);
                }
                var nonNull = DataValues.ToLong(r[1]);
                var mean = DataValues.ToDouble(r[5]);
                var meanSq = DataValues.ToDouble(r[6]);
                var min = DataValues.ToDouble(r[3]);
                var max = DataValues.ToDouble(r[4]);
                p = p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - nonNull, Distinct = DataValues.ToLong(r[2]),
                    DistinctApprox = sampled, Min = DataValues.ToWire(r[3]), Max = DataValues.ToWire(r[4]), Mean = mean,
                    Stddev = mean is { } m && meanSq is { } sq ? Math.Sqrt(Math.Max(0, sq - m * m)) : null,
                };
                if (nonNull > 0)
                {
                    var p25 = await NthAsync(session, conn, src, c, nonNull, 0.25, ct);
                    var p50 = await NthAsync(session, conn, src, c, nonNull, 0.50, ct);
                    var p75 = await NthAsync(session, conn, src, c, nonNull, 0.75, ct);
                    p = p with { P25 = p25, P50 = p50, P75 = p75 };
                    if (p25 is { } q1 && p75 is { } q3)
                    {
                        var iqr = q3 - q1;
                        await using var cmd = session.Command(conn, FinderSql.Outliers(d, src, c));
                        DbaSession.Param(cmd, "@lo", q1 - 1.5 * iqr);
                        DbaSession.Param(cmd, "@hi", q3 + 1.5 * iqr);
                        p = p with { Outliers = DataValues.ToLong(await cmd.ExecuteScalarAsync(ct)) };
                    }
                    if (min is { } lo && max is { } hi && hi > lo)
                        p = p with { Histogram = await HistogramAsync(session, conn, src, c, lo, hi, ct) };
                }
                return p;
            }
            case TypeFamilies.Text:
            {
                var r = await RowAsync(session, conn, FinderSql.TextStats(d, src, c), ct);
                var nonNull = DataValues.ToLong(r[1]);
                p = p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - nonNull, Distinct = DataValues.ToLong(r[2]),
                    DistinctApprox = sampled, Min = DataValues.ToWire(r[3]), Max = DataValues.ToWire(r[4]),
                    MinLength = DataValues.ToDouble(r[5]), AvgLength = DataValues.ToDouble(r[6]), MaxLength = DataValues.ToDouble(r[7]),
                    Blanks = DataValues.ToLong(r[8]),
                };
                return nonNull > 0 ? p with { TopValues = await TopAsync(session, conn, src, c, ct) } : p;
            }
            case TypeFamilies.Date:
            {
                var pointInTime = TypeFamilies.Normalize(column.DataType) is not ("time" or "timetz" or "interval" or "year" or "time without time zone" or "time with time zone");
                var r = await RowAsync(session, conn, FinderSql.DateStats(d, src, c, pointInTime), ct);
                return p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - DataValues.ToLong(r[1]), Distinct = DataValues.ToLong(r[2]),
                    DistinctApprox = sampled, Min = DataValues.ToWire(r[3]), Max = DataValues.ToWire(r[4]),
                    FutureCount = r[5] is null or DBNull ? (pointInTime ? 0 : null) : DataValues.ToLong(r[5]),
                    EpochZeroCount = r[6] is null or DBNull ? (pointInTime ? 0 : null) : DataValues.ToLong(r[6]),
                };
            }
            case TypeFamilies.Bool:
            {
                var r = await RowAsync(session, conn, FinderSql.BoolStats(d, src, c), ct);
                var nonNull = DataValues.ToLong(r[1]);
                var trues = DataValues.ToLong(r[2]);
                return p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - nonNull, Distinct = (trues > 0 ? 1 : 0) + (nonNull - trues > 0 ? 1 : 0),
                    TopValues = [new DbaTopValue(true, trues), new DbaTopValue(false, nonNull - trues)],
                };
            }
            case TypeFamilies.Binary:
            {
                var r = await RowAsync(session, conn, FinderSql.BinaryStats(d, src, c), ct);
                return p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - DataValues.ToLong(r[1]),
                    MinLength = DataValues.ToDouble(r[2]), AvgLength = DataValues.ToDouble(r[3]), MaxLength = DataValues.ToDouble(r[4]),
                };
            }
            case TypeFamilies.Uuid:
            {
                var r = await RowAsync(session, conn, FinderSql.DistinctStats(d, src, c), ct);
                return p with
                {
                    Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - DataValues.ToLong(r[1]),
                    Distinct = DataValues.ToLong(r[2]), DistinctApprox = sampled,
                };
            }
            default:
            {
                var r = await RowAsync(session, conn, FinderSql.NullStats(d, src, c), ct);
                return p with { Rows = DataValues.ToLong(r[0]), Nulls = DataValues.ToLong(r[0]) - DataValues.ToLong(r[1]) };
            }
        }
    }

    private static async Task<object?[]> RowAsync(DbaSession session, DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var values = new object?[reader.FieldCount];
        if (await reader.ReadAsync(ct))
            DbCell.ReadRow(reader, values);
        return values;
    }

    private async Task<double?> NthAsync(DbaSession session, DbConnection conn, string src, string c, long nonNull, double quantile, CancellationToken ct)
    {
        var offset = (long)Math.Floor((nonNull - 1) * quantile);
        if (offset > int.MaxValue)
            return null;
        await using var cmd = session.Command(conn, FinderSql.NthValue(Dialect, src, c, offset));
        // Not ExecuteScalar: its GetValue throws on a numeric wider than a decimal.
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? DataValues.ToDouble(DbCell.Read(reader, 0)) : null;
    }

    private async Task<IReadOnlyList<long>> HistogramAsync(DbaSession session, DbConnection conn, string src, string c, double min, double max, CancellationToken ct)
    {
        const int bins = DbaProfileColumnsRequest.HistogramBins;
        var width = (max - min) / bins;
        var counts = new long[bins];
        await using var cmd = session.Command(conn, FinderSql.Histogram(Dialect, src, c));
        DbaSession.Param(cmd, "@min", min);
        DbaSession.Param(cmd, "@width", width);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;
            // The maximum lands one past the last bin; float rounding can push an edge value either way.
            var bin = (int)Math.Clamp(DataValues.ToLong(Math.Floor(Convert.ToDouble(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture))), 0, bins - 1);
            counts[bin] += DataValues.ToLong(reader.GetValue(1));
        }
        return counts;
    }

    private async Task<IReadOnlyList<DbaTopValue>> TopAsync(DbaSession session, DbConnection conn, string src, string c, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, FinderSql.TopValues(Dialect, src, c, DbaProfileColumnsRequest.TopValues));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var top = new List<DbaTopValue>();
        while (await reader.ReadAsync(ct))
            top.Add(new DbaTopValue(DataValues.ToWire(DbCell.Read(reader, 0)), DataValues.ToLong(reader.GetValue(1))));
        return top;
    }
}
