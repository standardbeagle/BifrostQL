using BifrostQL.Core.Schema;
using BifrostQL.Core.Resolvers;
using GraphQLParser.AST;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using GraphQL.Types;

namespace BifrostQL.Core.QueryModel
{
    public sealed class GqlAggregateColumn
    {
        public GqlAggregateColumn(List<(LinkDirection direction, TableLinkDto link)> links, string name, string graphQlName, AggregateOperationType aggregateType)
        {
            Links = links;
            FinalColumnName = name;
            FinalColumnGraphQlName = graphQlName;
            AggregateType = aggregateType;
        }

        public List<(LinkDirection direction, TableLinkDto link)> Links { get; init; }
        public string FinalColumnName { get; init; }
        public string FinalColumnGraphQlName { get; init; }
        public string? SqlKey { get; set; }

        /// <summary>
        /// DbName of the column on the queried (level) table whose value keys this
        /// aggregate's result rows — i.e. the source-side join column of the first
        /// link, the same column <see cref="ToSqlParameterized"/> emits as
        /// <c>srcId</c>. ReaderEnum must probe the aggregate index with THIS
        /// column's value, not the table primary key: for a <see
        /// cref="LinkDirection.ManyToOne"/> first hop (single-link) the joined value
        /// is the child FK, which differs from the PK, so probing by PK matched the
        /// wrong rows (or none). For a <see cref="LinkDirection.OneToMany"/> first
        /// hop it is the parent's referenced key column (usually the PK).
        /// </summary>
        public string ParentKeyColumnDbName
        {
            get
            {
                if (Links.Count == 0)
                    throw new BifrostExecutionError(
                        "Aggregate correlation requires at least one link.");
                var (direction, link) = Links[0];
                return direction == LinkDirection.ManyToOne
                    ? link.ChildId.DbName
                    : link.ParentId.DbName;
            }
        }

        /// <summary>
        /// Transformer-derived WHERE filters (tenant isolation, soft-delete,
        /// authorization policy) for each linked destination table, aligned by
        /// index with <see cref="Links"/>. Populated by the query transformer
        /// service; empty when no transformers apply. Without these, the
        /// aggregate's INNER JOIN chain reads every destination row regardless
        /// of tenant/soft-delete scope — a cross-tenant data leak.
        /// </summary>
        public List<TableFilter?> LinkFilters { get; } = new();

        /// <summary>
        /// Caller-declared filters for each linked destination table. These are
        /// kept separate from transformer filters so the per-request transformer
        /// pass cannot replace a declarative include's narrowing predicate.
        /// </summary>
        public List<TableFilter?> DeclaredLinkFilters { get; } = new();

        public AggregateOperationType? AggregateType { get; init; }

        /// <summary>
        /// The value for a parent row with no related rows. The aggregate statement joins with
        /// INNER JOIN, so such a parent has no group row: <c>Count</c> of nothing is 0, as SQL's
        /// own <c>COUNT</c> is; <c>Sum</c>, <c>Avg</c>, <c>Min</c> and <c>Max</c> of nothing are null.
        /// </summary>
        public object? NoRowsValue => AggregateType == AggregateOperationType.Count ? 0 : null;

        /// <summary>
        /// The wire form of this aggregate's values on the GraphQL <c>_agg</c> field
        /// (<c>Int</c>, <c>Decimal</c> or <c>Float</c>, from
        /// <see cref="AggregateSurface.RowAggregateScalar"/>); the reader coerces each
        /// value to it through <see cref="AggregateNumberGraphType.Coerce"/>. Null for
        /// aggregates built outside the GraphQL field (MCP declarative tools), which
        /// keep the provider's value.
        /// </summary>
        public string? ResultScalar { get; init; }

        /// <summary>
        /// Builds the per-row aggregate statement for the parent rows on
        /// <paramref name="parent"/>'s page. The first hop reads the parent table
        /// through <see cref="GqlObjectQuery.PagedRowWindowSql"/>: the parent
        /// SELECT's own filter, ORDER BY, offset and clamped limit. With only the
        /// filter it grouped every matching parent in the table, so a 100-row page
        /// of a 10M-row table materialised 10M groups and max-query-rows never
        /// bound it.
        /// </summary>
        public ParameterizedSql ToSqlParameterized(IDbModel model, ISqlDialect dialect, SqlParameterCollection parameters, GqlObjectQuery parent, ParameterizedSql parentFilter)
        {
            if (Links.Count == 0)
                throw new BifrostExecutionError(
                    "Aggregate value must include at least one nested-FK link (e.g. " +
                    "`value: { joinTable: { column: foo } }`); bare-column aggregates " +
                    "without a join are not supported on `_agg` inside the per-row " +
                    "`data` selection.");

            var src = dialect.EscapeIdentifier("src");
            var next = dialect.EscapeIdentifier("next");
            var joinId = dialect.EscapeIdentifier("joinId");
            var srcId = dialect.EscapeIdentifier("srcId");

            var (firstDirection, firstLink) = Links[0];
            // The first hop reads the parent's rows, so its source table must be the
            // parent table: the parent's filter and window are rendered against it.
            if (TableLinkSql.SourceTableRef(firstLink, dialect, firstDirection) != dialect.TableReference(parent.SchemaName, parent.TableName))
                throw new BifrostExecutionError(
                    "Aggregate correlation requires the first link to start at the queried table.");
            var firstHopProjection = $"{TableLinkSql.SourceColumns(firstLink, dialect, firstDirection, columnName: "joinId")}, {TableLinkSql.SourceColumns(firstLink, dialect, firstDirection, columnName: "srcId")}";
            var firstHop = parent.PagedRowWindowSql(model, dialect, parameters, firstHopProjection, parentFilter);
            // One row per key, not per page row: a to-one first hop is keyed by the row's
            // foreign key, which several page rows can share. Each copy entered the join, so
            // a key shared by N rows aggregated its parent N times (Sum doubled, Count 2).
            // The window stays inside, so the page is still the parent SELECT's own. A
            // to-many first hop is keyed by the referenced (unique) key and needs no DISTINCT.
            var sql = firstDirection == LinkDirection.ManyToOne
                ? $"SELECT DISTINCT {joinId}, {srcId} FROM ({firstHop.Sql}) {dialect.EscapeIdentifier("w")}"
                : firstHop.Sql;

            // The reader matches srcId against the parent row's ParentKeyColumnDbName value, so
            // srcId is read the way the parent row reads that column (ColumnReadProjection). It
            // stays raw below the final SELECT: the joins and GROUP BY compare it as stored.
            var readSrcId = parent.DbTable.ColumnLookup.TryGetValue(ParentKeyColumnDbName, out var parentKeyColumn)
                && ColumnReadProjection.ReadsAsText(model, dialect, parentKeyColumn)
                ? $"{dialect.TextCast($"{src}.{srcId}", parentKeyColumn.DataType)} {srcId}"
                : $"{src}.{srcId}";

            var linkFilterParams = new List<SqlParameterInfo>();
            for (var i = 0; i < Links.Count; ++i)
            {
                var (direction, link) = Links[i];
                var fromSql = $" FROM ({sql}) {src} INNER JOIN {TableLinkSql.DestTableRef(link, dialect, direction)} {next} ON {src}.{joinId} = {next}.{dialect.EscapeIdentifier(TableLinkSql.DestJoinColumn(link, direction))}";
                // An intermediate hop carries the NEXT link's source column forward as
                // joinId: `next` is this link's destination, which is the next link's
                // source table. Projecting this link's own source column name there
                // joined the next hop on an unrelated column (customers -> orders ->
                // products joined products on orders.id) or a missing one.
                var selectSql = (i, Links.Count - i) switch
                {
                    (_, 1) => $"SELECT {readSrcId}, {MeasureSql(dialect, direction, link, $"{next}.{dialect.EscapeIdentifier(FinalColumnName)}")} {dialect.EscapeIdentifier(FinalColumnGraphQlName)}",
                    _ => $"SELECT {TableLinkSql.SourceColumns(Links[i + 1].link, dialect, Links[i + 1].direction, columnName: "joinId", tableName: "next")}, {src}.{srcId}",
                };
                sql = selectSql + fromSql;

                // Scope this destination table's rows by any tenant/soft-delete/
                // policy filter the transformers produced for it. The filter is
                // rendered against the `next` alias and applied at this join
                // level, so scoped rows are excluded before they propagate up the
                // aggregate chain. Rendered as parts: a relationship-shaped filter
                // contributes an INNER JOIN that extends the FROM clause, while
                // only its predicate lands in WHERE — splicing the single-fragment
                // render after a hard " WHERE " produced the invalid
                // "WHERE INNER JOIN ..." (design item 9).
                var linkFilter = i < LinkFilters.Count ? LinkFilters[i] : null;
                if (linkFilter != null)
                {
                    var parts = linkFilter.RenderParts(model, dialect, parameters, alias: "next");
                    if (!string.IsNullOrWhiteSpace(parts.Joins))
                        sql += parts.Joins;
                    if (!string.IsNullOrWhiteSpace(parts.Where))
                        sql += $" WHERE {parts.Where}";
                    linkFilterParams.AddRange(parts.Parameters);
                }
            }

            return new ParameterizedSql(sql + $" GROUP BY {src}.{srcId}", firstHop.Parameters.Concat(linkFilterParams).ToList());
        }

        /// <summary>
        /// The aggregate over the final column on the last link's destination table. An average
        /// goes through <see cref="ISqlDialect.Average"/> with that column's type, so an integer
        /// column's average keeps its fraction on SQL Server.
        /// </summary>
        private string MeasureSql(ISqlDialect dialect, LinkDirection direction, TableLinkDto link, string operand)
        {
            if (AggregateType != AggregateOperationType.Avg)
                return $"{AggregateType}({operand})";
            var destination = direction == LinkDirection.ManyToOne ? link.ParentTable : link.ChildTable;
            destination.ColumnLookup.TryGetValue(FinalColumnName, out var column);
            return dialect.Average(operand, column?.DataType);
        }
    }
    public enum LinkDirection
    {
        OneToMany,
        ManyToOne,
    }


}
