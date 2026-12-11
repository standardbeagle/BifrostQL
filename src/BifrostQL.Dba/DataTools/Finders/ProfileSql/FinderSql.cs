using BifrostQL.Core.Model;

namespace BifrostQL.Dba.DataTools.Finders.ProfileSql;

/// <summary>
/// The finders' statement text (spec G4), pure so the golden tests can read it. Identifiers are
/// only the model's DB names (<see cref="IDbTable.DbName"/>, <see cref="ColumnDto.DbName"/>)
/// quoted by the engine's dialect; thresholds go in as parameters; every window is the dialect's
/// ORDER BY + limit with <c>limit + 1</c> rows (the truncation sentinel) chosen by the caller.
/// </summary>
public static class FinderSql
{
    public static string Table(FinderDialect d, IDbTable table) => d.Sql.TableReference(table.TableSchema, table.DbName);

    public static string Col(FinderDialect d, string alias, ColumnDto column) => $"{alias}.{d.Sql.EscapeIdentifier(column.DbName)}";

    /// <summary>
    /// Child key values with no parent row, most rows first:
    /// <c>child LEFT JOIN parent ON every key part … WHERE the child key is set AND the parent is missing</c>.
    /// Columns: the child key parts, then <c>n</c>, <c>total_rows</c> (all orphan rows) and <c>total_values</c>.
    /// </summary>
    public static string Orphans(FinderDialect d, TableLinkDto link, int window)
    {
        var child = link.ChildIds.Select(c => Col(d, "c", c)).ToList();
        var parent = link.ParentIds.Select(p => Col(d, "p", p)).ToList();
        var on = string.Join(" AND ", parent.Zip(child, (p, c) => $"{p} = {c}"));
        var childSet = string.Join(" AND ", child.Select(c => $"{c} IS NOT NULL"));
        var parentMissing = string.Join(" AND ", parent.Select(p => $"{p} IS NULL"));
        var keys = string.Join(", ", child);
        return $"SELECT {keys}, {d.CountAll} AS n, SUM({d.CountAll}) OVER () AS total_rows, {d.CountAll} OVER () AS total_values " +
            $"FROM {Table(d, link.ChildTable)} c LEFT JOIN {Table(d, link.ParentTable)} p ON {on} " +
            $"WHERE {childSet} AND {parentMissing} GROUP BY {keys}" +
            d.Sql.Pagination([$"{d.CountAll} DESC", .. child], 0, window);
    }

    private static string GroupFilter(FinderDialect d, IReadOnlyList<ColumnDto> columns, bool nullsEqual) =>
        nullsEqual ? "" : " WHERE " + string.Join(" AND ", columns.Select(c => $"{Col(d, "t", c)} IS NOT NULL"));

    /// <summary>
    /// Groups of rows sharing <paramref name="columns"/>, largest first. Columns: the grouped
    /// values, then <c>n</c>, <c>total_groups</c> and <c>total_rows</c> (rows in any group).
    /// Without <paramref name="nullsEqual"/> a row with a NULL in any column is in no group (SQL's unique semantics).
    /// </summary>
    public static string DuplicateGroups(FinderDialect d, IDbTable table, IReadOnlyList<ColumnDto> columns, bool nullsEqual, int window)
    {
        var cols = columns.Select(c => Col(d, "t", c)).ToList();
        var list = string.Join(", ", cols);
        return $"SELECT {list}, {d.CountAll} AS n, {d.CountAll} OVER () AS total_groups, SUM({d.CountAll}) OVER () AS total_rows " +
            $"FROM {Table(d, table)} t{GroupFilter(d, columns, nullsEqual)} GROUP BY {list} HAVING {d.CountAll} > 1" +
            d.Sql.Pagination([$"{d.CountAll} DESC", .. cols], 0, window);
    }

    /// <summary>
    /// Up to <paramref name="perGroup"/> keys of the rows in each group <see cref="DuplicateGroups"/>
    /// returns (the same window), first by key. Columns: <c>g0…</c> (the group's values), then <c>k0…</c> (the key).
    /// </summary>
    public static string DuplicateSamples(FinderDialect d, IDbTable table, IReadOnlyList<ColumnDto> columns, IReadOnlyList<ColumnDto> keys,
        bool nullsEqual, int window, int perGroup)
    {
        var cols = columns.Select(c => Col(d, "t", c)).ToList();
        var list = string.Join(", ", cols);
        var q = d.Sql.EscapeIdentifier;
        var groups = $"SELECT {string.Join(", ", cols.Select((c, i) => $"{c} AS {q("g" + i)}"))} " +
            $"FROM {Table(d, table)} t{GroupFilter(d, columns, nullsEqual)} GROUP BY {list} HAVING {d.CountAll} > 1" +
            d.Sql.Pagination([$"{d.CountAll} DESC", .. cols], 0, window);
        var match = string.Join(" AND ", cols.Select((c, i) => $"({c} = g.{q("g" + i)} OR ({c} IS NULL AND g.{q("g" + i)} IS NULL))"));
        var keyCols = keys.Select(k => Col(d, "t", k)).ToList();
        var inner = $"SELECT {string.Join(", ", cols.Select((c, i) => $"{c} AS {q("g" + i)}"))}, " +
            $"{string.Join(", ", keyCols.Select((k, i) => $"{k} AS {q("k" + i)}"))}, " +
            $"ROW_NUMBER() OVER (PARTITION BY {list} ORDER BY {string.Join(", ", keyCols)}) AS {q("rn")} " +
            $"FROM {Table(d, table)} t JOIN g ON {match}";
        var outerOrder = string.Join(", ",
            Enumerable.Range(0, cols.Count).Select(i => $"s.{q("g" + i)}").Concat(Enumerable.Range(0, keyCols.Count).Select(i => $"s.{q("k" + i)}")));
        return $"WITH g AS ({groups}) SELECT {string.Join(", ", Enumerable.Range(0, cols.Count).Select(i => $"s.{q("g" + i)}"))}, " +
            $"{string.Join(", ", Enumerable.Range(0, keyCols.Count).Select(i => $"s.{q("k" + i)}"))} " +
            $"FROM ({inner}) s WHERE s.{q("rn")} <= {perGroup} ORDER BY {outerOrder}";
    }

    // ---- profile ----------------------------------------------------------------------------

    public static string RowCount(FinderDialect d, IDbTable table) => $"SELECT {d.CountAll} FROM {Table(d, table)}";

    /// <summary>
    /// The profile's source, aliased <c>s</c>: the table, or a sample of about
    /// <paramref name="percent"/> percent of it (TABLESAMPLE where the engine has it, else the first
    /// <paramref name="sampleRows"/> rows by key).
    /// </summary>
    public static string Source(FinderDialect d, IDbTable table, bool sampled, int percent, int sampleRows)
    {
        var name = Table(d, table);
        if (!sampled)
            return $"{name} s";
        if (d.TableSample(name, percent, "s") is { } sample)
            return sample;
        var keys = table.KeyColumns.Select(k => d.Sql.EscapeIdentifier(k.DbName)).ToList();
        return $"(SELECT * FROM {name}{d.Sql.Pagination(keys, 0, sampleRows)}) s";
    }

    /// <summary>Count, non-null, distinct, min, max, mean and mean square; with <paramref name="moments"/> off the last two are NULL.</summary>
    public static string NumberStats(FinderDialect d, string src, string c, bool moments = true) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, {d.CountDistinct(c)}, MIN({c}), MAX({c}), " +
        (moments ? $"AVG({d.Float(c)}), AVG({d.Float(c)} * {d.Float(c)})" : "NULL, NULL") +
        $" FROM {src}";

    /// <summary>The non-null value at <c>@offset</c> in ascending order (one percentile probe).</summary>
    public static string NthValue(FinderDialect d, string src, string c, long offset) =>
        $"SELECT {c} FROM {src} WHERE {c} IS NOT NULL" + d.Sql.Pagination([c], checked((int)offset), 1);

    public static string Outliers(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll} FROM {src} WHERE {d.Float(c)} < @lo OR {d.Float(c)} > @hi";

    /// <summary>Counts per bin <c>floor((value - @min) / @width)</c>.</summary>
    public static string Histogram(FinderDialect d, string src, string c) =>
        $"SELECT h.b, {d.CountAll} FROM (SELECT {d.Floor($"({d.Float(c)} - @min) / @width")} AS b FROM {src} WHERE {c} IS NOT NULL) h GROUP BY h.b";

    public static string TextStats(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, {d.CountDistinct(c)}, MIN({c}), MAX({c}), MIN({d.TextLength(c)}), " +
        $"AVG({d.Float(d.TextLength(c))}), MAX({d.TextLength(c)}), SUM(CASE WHEN {d.Trim(c)} = '' THEN 1 ELSE 0 END) FROM {src}";

    public static string TopValues(FinderDialect d, string src, string c, int top) =>
        $"SELECT {c}, {d.CountAll} FROM {src} WHERE {c} IS NOT NULL GROUP BY {c}" +
        d.Sql.Pagination([$"{d.CountAll} DESC", c], 0, top);

    public static string DateStats(FinderDialect d, string src, string c, bool pointInTime) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, {d.CountDistinct(c)}, MIN({c}), MAX({c}), " +
        (pointInTime
            ? $"SUM(CASE WHEN {c} > {d.Now} THEN 1 ELSE 0 END), SUM(CASE WHEN {c} < {d.AfterEpoch} THEN 1 ELSE 0 END)"
            : "NULL, NULL") +
        $" FROM {src}";

    public static string BoolStats(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, SUM({d.BoolAsInt(c)}) FROM {src}";

    public static string BinaryStats(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, MIN({d.ByteLength(c)}), AVG({d.Float(d.ByteLength(c))}), MAX({d.ByteLength(c)}) FROM {src}";

    public static string DistinctStats(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll}, {d.Count(c)}, {d.CountDistinct(c)} FROM {src}";

    public static string NullStats(FinderDialect d, string src, string c) =>
        $"SELECT {d.CountAll}, {d.Count(c)} FROM {src}";
}
