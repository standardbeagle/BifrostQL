using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// One column that participates in the GROUP BY of a base-table aggregate
    /// query and is projected back as a group-key value. <see cref="Column"/> is
    /// the resolved model column; <see cref="GraphQlName"/> is the alias the
    /// projected value is read back by (identical to the column's GraphQL name).
    /// A non-null <see cref="Grain"/> groups by the start of the column's date period
    /// (<c>groupByGrain</c>) instead of by each distinct value.
    /// </summary>
    public sealed record AggregateGroupColumn(ColumnDto Column, string GraphQlName, DateGrain? Grain = null);

    /// <summary>
    /// One aggregate value projection: <see cref="Operation"/> applied to
    /// <see cref="Column"/>, grouped under the GraphQL op field <see cref="OpGroup"/>
    /// (e.g. <c>_sum</c>) and read back from the result set by <see cref="SqlAlias"/>.
    /// <see cref="Distinct"/> with <see cref="AggregateOperationType.Count"/> is
    /// <c>COUNT(DISTINCT col)</c> (<c>_countDistinct</c>).
    /// </summary>
    public sealed record AggregateValueColumn(
        AggregateOperationType Operation,
        ColumnDto Column,
        string OpGroup,
        string SqlAlias,
        bool Distinct = false);

    /// <summary>
    /// One <c>orderBy</c> entry of a grouped aggregate: the measure
    /// <see cref="Operation"/> over <see cref="Column"/> (null for <c>COUNT(*)</c>;
    /// <see cref="Distinct"/> for <c>COUNT(DISTINCT col)</c>), ascending or
    /// <see cref="Descending"/>. The measure need not be selected.
    /// </summary>
    public sealed record AggregateOrder(
        AggregateOperationType Operation,
        ColumnDto? Column,
        bool Distinct,
        bool Descending);

    /// <summary>
    /// The GROUP BY aggregate specification attached to a <see cref="GqlObjectQuery"/>
    /// for a dedicated per-table aggregate root field
    /// (<c>&lt;table&gt;Aggregate(filter, groupBy) { ... }</c>). When present it
    /// replaces the standard row SELECT with a single grouped statement:
    /// <c>SELECT groupCols, COUNT(*), op(col)... FROM t {filter} GROUP BY groupCols</c>.
    /// Transformer-derived filters (tenant isolation, soft-delete) are applied via the
    /// owning query's <see cref="GqlObjectQuery.Filter"/> before grouping, so scoped-out
    /// rows never reach the aggregate — the same fail-closed contract as row queries.
    /// </summary>
    public sealed class GroupedAggregate
    {
        /// <summary>
        /// The group keys, in request order. A key named twice groups once (the first
        /// occurrence is kept), as a sort token named twice orders once: projected twice
        /// under one alias, the result set could not be read, and SQL Server refused the
        /// repeated ORDER BY column. One column grouped two ways (by value and by a grain,
        /// or by two grains) would also share one alias, so it is refused.
        /// </summary>
        public required IReadOnlyList<AggregateGroupColumn> GroupColumns
        {
            get => _groupColumns;
            init
            {
                var distinct = new List<AggregateGroupColumn>(value.Count);
                foreach (var group in value)
                {
                    var earlier = distinct.FirstOrDefault(g => SqlNameComparer.Instance.Equals(g.Column.DbName, group.Column.DbName));
                    if (earlier is null)
                        distinct.Add(group);
                    else if (earlier.Grain != group.Grain)
                        throw new BifrostExecutionError(
                            $"Aggregate column '{group.GraphQlName}' is grouped more than one way; name it once in groupBy or groupByGrain.");
                }
                _groupColumns = distinct;
            }
        }
        private readonly IReadOnlyList<AggregateGroupColumn> _groupColumns = Array.Empty<AggregateGroupColumn>();
        public required bool IncludeCount { get; init; }
        public required IReadOnlyList<AggregateValueColumn> ValueColumns { get; init; }

        /// <summary>
        /// The measures the group window is ordered by, before the group keys
        /// (<c>orderBy</c>; top-N is <c>orderBy</c> plus <c>limit</c>). Empty orders by
        /// the group keys alone.
        /// </summary>
        public IReadOnlyList<AggregateOrder> OrderBy { get; init; } = Array.Empty<AggregateOrder>();

        /// <summary>Result-set column alias for the COUNT(*) projection.</summary>
        public const string CountAlias = "_count";

        /// <summary>
        /// The deterministic ORDER BY for a paged group window: the requested measures
        /// (<see cref="OrderBy"/>), then the group keys, in request order, ascending. A
        /// LIMIT over an unordered grouped result is undefined — the engine may return any
        /// qualifying groups — so without the keys two pages of the same aggregate can
        /// overlap or skip groups entirely, and two groups tied on a measure could trade
        /// places between pages. A measure orders its empty groups (a NULL SUM) last in
        /// both directions on every engine, so a top-N never leads with groups that have
        /// no value (PostgreSQL alone would sort them first under DESC). Every expression
        /// here is a group key or an aggregate, so it is legal in a grouped ORDER BY on all
        /// four dialects, and none of it is client text.
        /// </summary>
        public IReadOnlyList<string> OrderColumns(ISqlDialect dialect)
        {
            var order = new List<string>();
            foreach (var measure in OrderBy)
            {
                var expression = MeasureSql(dialect, measure.Operation, measure.Column, measure.Distinct);
                order.Add($"CASE WHEN {expression} IS NULL THEN 1 ELSE 0 END asc");
                order.Add($"{expression} {(measure.Descending ? "desc" : "asc")}");
            }
            order.AddRange(GroupColumns.Select(g => $"{GroupKeySql(dialect, g)} asc"));
            return order;
        }

        /// <summary>
        /// The SQL one group key groups and projects by: the escaped column, or for a
        /// grained key the dialect's period-start expression over it. A grain on a column
        /// the dialect cannot bucket is refused here (the schema offers only bucketable
        /// columns, so this backstops a programmatic caller).
        /// </summary>
        private static string GroupKeySql(ISqlDialect dialect, AggregateGroupColumn group)
        {
            var column = NoDate.Value(dialect, group.Column, dialect.EscapeIdentifier(group.Column.DbName));
            if (group.Grain is not { } grain)
                return column;
            return dialect.DateBucket(column, group.Column.EffectiveDataType, grain)
                ?? throw new BifrostExecutionError(
                    $"Aggregate column '{group.GraphQlName}' is not a date or date-time column; it cannot be grouped by a date grain.");
        }

        /// <summary>
        /// Emits the parameterized GROUP BY statement. All identifiers are
        /// dialect-escaped; no user-provided text is concatenated — group and value
        /// columns are resolved model columns, never client strings. Only the
        /// <paramref name="filter"/> contributes parameters (the WHERE predicate),
        /// so the returned statement carries exactly its parameters.
        /// </summary>
        public ParameterizedSql ToSqlParameterized(ISqlDialect dialect, string tableRef, ParameterizedSql filter)
        {
            var projections = new List<string>();
            foreach (var group in GroupColumns)
                projections.Add($"{GroupKeySql(dialect, group)} AS {dialect.EscapeIdentifier(group.GraphQlName)}");

            if (IncludeCount)
                projections.Add($"COUNT(*) AS {dialect.EscapeIdentifier(CountAlias)}");

            foreach (var value in ValueColumns)
                projections.Add($"{MeasureSql(dialect, value.Operation, value.Column, value.Distinct)} AS {dialect.EscapeIdentifier(value.SqlAlias)}");

            // A selection with no group keys, no _count, and no value columns (e.g.
            // only `__typename`) would emit `SELECT  FROM ...` — invalid SQL surfacing
            // as a raw DB error. Fail fast with a clear message instead.
            if (projections.Count == 0)
                throw new BifrostExecutionError(
                    "Aggregate query selects no aggregate data; request at least one of a groupBy column, _count, or a _sum/_avg/_min/_max/_countDistinct value.");

            var sql = $"SELECT {string.Join(", ", projections)} FROM {tableRef}{filter.Sql}";

            if (GroupColumns.Count > 0)
            {
                var groupBy = string.Join(", ", GroupColumns.Select(g => GroupKeySql(dialect, g)));
                sql += $" GROUP BY {groupBy}";
            }

            return new ParameterizedSql(sql, filter.Parameters);
        }

        /// <summary>
        /// The one SQL spelling of a measure, shared by the projection and the ORDER BY so
        /// a top-N orders by exactly what it returns: <c>COUNT(*)</c> for a count with no
        /// column, <c>COUNT(DISTINCT col)</c>, or <c>SUM/AVG/MIN/MAX(col)</c>. Rendered
        /// uppercase — the ANSI spelling every supported dialect accepts. <c>AVG</c> is the
        /// dialect's <see cref="ISqlDialect.Average"/>, so an integer column's average keeps its
        /// fraction on SQL Server too.
        /// </summary>
        internal static string MeasureSql(ISqlDialect dialect, AggregateOperationType operation, ColumnDto? column, bool distinct)
        {
            if (operation == AggregateOperationType.Count && column is null)
                return "COUNT(*)";
            if (column is null)
                throw new BifrostExecutionError($"Aggregate operation '{operation}' needs a column.");
            var escaped = NoDate.Value(dialect, column, dialect.EscapeIdentifier(column.DbName));
            return operation switch
            {
                AggregateOperationType.Count when distinct => $"COUNT(DISTINCT {escaped})",
                AggregateOperationType.Sum when !distinct => $"SUM({escaped})",
                AggregateOperationType.Avg when !distinct => dialect.Average(escaped, column.DataType),
                AggregateOperationType.Min when !distinct => $"MIN({escaped})",
                AggregateOperationType.Max when !distinct => $"MAX({escaped})",
                _ => throw new BifrostExecutionError($"Unsupported aggregate value operation '{operation}'."),
            };
        }
    }
}
