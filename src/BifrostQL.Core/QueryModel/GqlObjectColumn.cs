using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.QueryModel
{
    public sealed class GqlObjectColumn
    {
        public GqlObjectColumn(string dbName)
        {
            DbDbName = dbName;
            GraphQlDbName = dbName;
            AggregateType = AggregateOperationType.None;
        }

        public GqlObjectColumn(string dbName, string graphQlName)
        {
            DbDbName = dbName;
            GraphQlDbName = graphQlName;
            AggregateType = AggregateOperationType.None;
        }

        public GqlObjectColumn(string dbName, string graphQlName, AggregateOperationType aggregateType)
        {
            DbDbName = dbName;
            GraphQlDbName = graphQlName;
            AggregateType = aggregateType;
        }

        public GqlObjectColumn(ComputedColumnDefinition computedColumn, string graphQlName)
        {
            DbDbName = computedColumn.Name;
            GraphQlDbName = graphQlName;
            AggregateType = AggregateOperationType.None;
            ComputedColumn = computedColumn;
        }

        /// <summary>
        /// A per-row boolean the read projects as <c>CASE WHEN (predicate) THEN 1 ELSE 0 END</c>
        /// under <paramref name="alias"/>, for a provider computed column to read (the write
        /// scope behind <c>_can</c>). <paramref name="render"/> takes the dialect, the query's
        /// parameter collection (every value binds there) and the table alias the statement
        /// reads the table under (null at the root).
        /// </summary>
        internal static GqlObjectColumn ProjectedPredicate(string alias, Func<ISqlDialect, SqlParameterCollection, string?, string> render)
            => new(alias) { PredicateRenderer = render };

        /// <summary>Set only by <see cref="ProjectedPredicate"/>.</summary>
        internal Func<ISqlDialect, SqlParameterCollection, string?, string>? PredicateRenderer { get; private init; }

        public string DbDbName { get; init; }
        public string GraphQlDbName { get; init; }
        public AggregateOperationType? AggregateType { get; init; }
        public ComputedColumnDefinition? ComputedColumn { get; init; }
        public bool IsProviderComputed => ComputedColumn?.Kind == ComputedColumnKind.Provider;

        // CS0618: the deprecated raw-SQL kind stays functional (admin-gated); this predicate and
        // the ToSelectSql branch below drive that still-supported path, so their references to the
        // [Obsolete] Sql member / RenderSqlExpression are intentional.
#pragma warning disable CS0618
        public bool IsSqlComputed => ComputedColumn?.Kind == ComputedColumnKind.Sql;
#pragma warning restore CS0618

        public string ToSelectSql(IDbModel model, IDbTable table, ISqlDialect dialect, SqlParameterCollection parameters, string? tableAlias = null, bool useAsKeyword = false)
        {
            var aliasSeparator = useAsKeyword ? " AS " : " ";
            if (PredicateRenderer is not null)
                return $"CASE WHEN ({PredicateRenderer(dialect, parameters, tableAlias)}) THEN 1 ELSE 0 END{aliasSeparator}{dialect.EscapeIdentifier(GraphQlDbName)}";
#pragma warning disable CS0618 // deprecated raw-SQL kind stays functional (admin-gated at config-collection)
            if (ComputedColumn is { Kind: ComputedColumnKind.Sql } sqlComputed)
                return $"{sqlComputed.RenderSqlExpression(table, dialect, tableAlias)}{aliasSeparator}{dialect.EscapeIdentifier(GraphQlDbName)}";
#pragma warning restore CS0618

            // Expression kind lowers to PARAMETERIZED SQL: every Lit/Param binds onto the live
            // query's parameter collection (threaded from AddSqlParameterized), never inline.
            if (ComputedColumn is { Kind: ComputedColumnKind.Expression } exprComputed)
                return $"{exprComputed.RenderExpression(table, dialect, parameters, tableAlias)}{aliasSeparator}{dialect.EscapeIdentifier(GraphQlDbName)}";

            if (ComputedColumn is { Kind: ComputedColumnKind.Provider })
                throw new InvalidOperationException("Provider computed columns are populated after SQL execution.");

            var expr = string.IsNullOrWhiteSpace(tableAlias)
                ? dialect.EscapeIdentifier(DbDbName)
                : $"{dialect.EscapeIdentifier(tableAlias)}.{dialect.EscapeIdentifier(DbDbName)}";

            if (table.ColumnLookup.TryGetValue(DbDbName, out var col))
                expr = ColumnReadProjection.Render(model, dialect, col, expr);

            return $"{expr}{aliasSeparator}{dialect.EscapeIdentifier(GraphQlDbName)}";
        }


    }
}
