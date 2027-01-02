using BifrostQL.Core.Model;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// Generates parameterized SQL for pivot queries: one portable CASE WHEN cross-tab
/// on every dialect, with each pivot value bound as a parameter.
/// </summary>
public static class PivotSqlGenerator
{
    /// <summary>
    /// The result-set alias of the pivot column at <paramref name="position"/> in the
    /// pivot-value list. Pivot columns are aliased by position, never by their label: a
    /// label is client data of any length, and PostgreSQL truncates identifiers to 63
    /// bytes, so a long label came back under another name (its cell read null) and two
    /// labels sharing a 63-byte prefix collided. The caller maps each position back to
    /// its label when it shapes the payload.
    /// </summary>
    public static string ColumnAlias(int position) => $"__pivot_{position}";

    /// <summary>
    /// Generates a cross-tab pivot query using CASE WHEN expressions, on every dialect.
    /// Each pivot value is bound as a parameter in its own CASE arm and never reaches
    /// the SQL text; each output column is aliased by position (<see cref="ColumnAlias"/>),
    /// so no label is ever an identifier. SQL Server's native PIVOT was retired because it
    /// wrote every label into its IN list as an identifier.
    /// </summary>
    /// <param name="dialect">SQL dialect for identifier escaping.</param>
    /// <param name="config">Pivot query configuration.</param>
    /// <param name="tableRef">Fully qualified table reference.</param>
    /// <param name="pivotValues">Distinct values from the pivot column.</param>
    /// <param name="filter">Optional WHERE clause filter.</param>
    /// <param name="valueDataType">
    /// The value column's database type. An average goes through the dialect's
    /// <see cref="ISqlDialect.Average"/>, which on SQL Server widens an integer column so its
    /// average keeps the fraction; without the type it is a plain <c>AVG</c>.
    /// </param>
    /// <returns>Parameterized SQL for the cross-tab query.</returns>
    public static ParameterizedSql GeneratePivot(
        ISqlDialect dialect,
        PivotQueryConfig config,
        string tableRef,
        IReadOnlyList<object?> pivotValues,
        ParameterizedSql? filter = null,
        string? valueDataType = null)
        => GeneratePivot(dialect, config, tableRef, pivotValues, filter, valueDataType, columns: null);

    /// <summary>The SQL a pivot reads <paramref name="column"/> by: the escaped column, NULL where it holds no date.</summary>
    internal static string ColumnSql(ISqlDialect dialect, string column, IDictionary<string, ColumnDto>? columns)
        => NoDate.Value(dialect, columns is not null && columns.TryGetValue(column, out var found) ? found : null, dialect.EscapeIdentifier(column));

    /// <summary><see cref="ColumnSql"/> as a selected column, under the column's own name.</summary>
    private static string SelectedSql(ISqlDialect dialect, string column, IDictionary<string, ColumnDto>? columns)
    {
        var (sql, name) = (ColumnSql(dialect, column, columns), dialect.EscapeIdentifier(column));
        return sql == name ? name : $"{sql} AS {name}";
    }

    /// <param name="columns">The pivoted table's columns by database name, so a zero date counts as the null it reads as.</param>
    internal static ParameterizedSql GeneratePivot(
        ISqlDialect dialect,
        PivotQueryConfig config,
        string tableRef,
        IReadOnlyList<object?> pivotValues,
        ParameterizedSql? filter,
        string? valueDataType,
        IDictionary<string, ColumnDto>? columns)
    {
        if (pivotValues.Count == 0)
            return GenerateEmptyPivot(dialect, config, tableRef, filter, columns);

        string Aggregate(string operand) => config.AggregateFunction == PivotAggregateFunction.Avg
            ? dialect.Average(operand, valueDataType)
            : $"{config.AggregateFunction.ToString().ToUpperInvariant()}({operand})";
        var groupByCols = string.Join(", ", config.GroupByColumns.Select(c => ColumnSql(dialect, c, columns)));
        var selectedCols = string.Join(", ", config.GroupByColumns.Select(c => SelectedSql(dialect, c, columns)));
        var pivotCol = ColumnSql(dialect, config.PivotColumn, columns);
        var valueCol = ColumnSql(dialect, config.ValueColumn, columns);

        var parameters = new List<SqlParameterInfo>();
        if (filter != null)
            parameters.AddRange(filter.Parameters);

        // Each CASE needs its own bound parameter for the pivot value. They must not
        // collide with the filter's @pN placeholders, so start numbering AFTER the
        // filter's params — a fresh @p0 collection would emit a second @p0 with a
        // different value, producing wrong SQL (or a duplicate-parameter error).
        var caseColumns = new List<string>();
        var nextParamIndex = parameters.Count;

        for (var position = 0; position < pivotValues.Count; position++)
        {
            var value = pivotValues[position];
            string caseWhen;

            if (value == null)
            {
                caseWhen = Aggregate($"CASE WHEN {pivotCol} IS NULL THEN {valueCol} END");
            }
            else
            {
                var paramName = $"@p{nextParamIndex++}";
                parameters.Add(new SqlParameterInfo(paramName, value));
                caseWhen = Aggregate($"CASE WHEN {pivotCol} = {paramName} THEN {valueCol} END");
            }

            caseColumns.Add($"{caseWhen} AS {dialect.EscapeIdentifier(ColumnAlias(position))}");
        }

        var caseColumnsSql = string.Join(", ", caseColumns);
        var sql = $"SELECT {selectedCols}, {caseColumnsSql} FROM {tableRef}";

        if (filter != null && !string.IsNullOrEmpty(filter.Sql))
            sql += filter.Sql;

        sql += $" GROUP BY {groupByCols}";

        return new ParameterizedSql(sql, parameters);
    }

    /// <summary>
    /// Generates SQL that returns only the group-by columns with no pivot data,
    /// used when there are no distinct pivot values.
    /// </summary>
    private static ParameterizedSql GenerateEmptyPivot(
        ISqlDialect dialect,
        PivotQueryConfig config,
        string tableRef,
        ParameterizedSql? filter,
        IDictionary<string, ColumnDto>? columns)
    {
        var groupByCols = string.Join(", ", config.GroupByColumns.Select(c => ColumnSql(dialect, c, columns)));
        var selectedCols = string.Join(", ", config.GroupByColumns.Select(c => SelectedSql(dialect, c, columns)));
        var sql = $"SELECT {selectedCols} FROM {tableRef}";

        if (filter != null && !string.IsNullOrEmpty(filter.Sql))
            sql += filter.Sql;

        sql += $" GROUP BY {groupByCols}";

        return new ParameterizedSql(sql, filter?.Parameters.ToList() ?? new List<SqlParameterInfo>());
    }

    /// <summary>
    /// Generates SQL to retrieve the distinct values of the pivot column.
    /// </summary>
    /// <param name="dialect">SQL dialect for identifier escaping.</param>
    /// <param name="pivotColumn">The column to get distinct values from.</param>
    /// <param name="tableRef">Fully qualified table reference.</param>
    /// <param name="filter">Optional WHERE clause filter.</param>
    /// <param name="limit">
    /// Optional row cap. When set, the dialect's pagination (SQL Server OFFSET/FETCH,
    /// others LIMIT) bounds the distinct scan so a high-cardinality pivot column cannot
    /// force the whole distinct set into memory before the caller's cardinality guard
    /// runs. Pass <c>MaxPivotColumns + 1</c> so the "over the limit" case is still
    /// distinguishable. Null means no cap (backward-compatible).
    /// </param>
    /// <returns>Parameterized SQL that returns distinct pivot values.</returns>
    public static ParameterizedSql GenerateDistinctValuesSql(
        ISqlDialect dialect,
        string pivotColumn,
        string tableRef,
        ParameterizedSql? filter = null,
        int? limit = null)
        => GenerateDistinctValuesSql(dialect, pivotColumn, tableRef, filter, limit, columns: null);

    /// <param name="columns">As <see cref="GeneratePivot(ISqlDialect, PivotQueryConfig, string, IReadOnlyList{object}, ParameterizedSql, string, IDictionary{string, ColumnDto})"/> takes them.</param>
    internal static ParameterizedSql GenerateDistinctValuesSql(
        ISqlDialect dialect,
        string pivotColumn,
        string tableRef,
        ParameterizedSql? filter,
        int? limit,
        IDictionary<string, ColumnDto>? columns)
    {
        var escaped = ColumnSql(dialect, pivotColumn, columns);
        var sql = $"SELECT DISTINCT {escaped} FROM {tableRef}";

        if (filter != null && !string.IsNullOrEmpty(filter.Sql))
            sql += filter.Sql;

        if (limit is null)
            // No cap: keep the plain ORDER BY (unchanged behaviour for existing callers).
            sql += $" ORDER BY {escaped}";
        else
            // Bound the scan with each dialect's own row-cap syntax (SQL Server OFFSET/FETCH,
            // others LIMIT) so a high-cardinality column cannot materialize its whole distinct set.
            sql += dialect.Pagination(new[] { escaped }, offset: null, limit: limit);

        return new ParameterizedSql(sql, filter?.Parameters.ToList() ?? new List<SqlParameterInfo>());
    }
}
