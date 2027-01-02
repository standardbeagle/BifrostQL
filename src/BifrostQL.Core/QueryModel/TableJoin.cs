using BifrostQL.Core.Model;
using BifrostQL.Model;

namespace BifrostQL.Core.QueryModel
{
    public sealed class TableJoin
    {
        public TableJoin() { }
        public string Name { get; init; } = null!;
        public string? Alias { get; init; }
        public string JoinName => $"{FromTable.Path}->{Alias ?? Name}";
        /// <summary>
        /// Source-side column for single-column joins; for composite-key
        /// joins this is the first column. The full ordered list lives on
        /// <see cref="FromColumns"/>.
        /// </summary>
        public string FromColumn { get; init; } = null!;
        /// <summary>
        /// Destination-side column for single-column joins; for composite-key
        /// joins this is the first column. The full ordered list lives on
        /// <see cref="ConnectedColumns"/>.
        /// </summary>
        public string ConnectedColumn { get; init; } = null!;
        /// <summary>
        /// Full ordered source-side columns for the join. Single-column
        /// joins default to a singleton over <see cref="FromColumn"/>.
        /// </summary>
        public IReadOnlyList<string> FromColumns
        {
            get => _fromColumns ?? (FromColumn is null ? Array.Empty<string>() : new[] { FromColumn });
            init => _fromColumns = value;
        }
        private readonly IReadOnlyList<string>? _fromColumns;
        /// <summary>
        /// Full ordered destination-side columns for the join. Single-column
        /// joins default to a singleton over <see cref="ConnectedColumn"/>.
        /// </summary>
        public IReadOnlyList<string> ConnectedColumns
        {
            get => _connectedColumns ?? (ConnectedColumn is null ? Array.Empty<string>() : new[] { ConnectedColumn });
            init => _connectedColumns = value;
        }
        private readonly IReadOnlyList<string>? _connectedColumns;
        /// <summary>True when the join spans more than one column pair.</summary>
        public bool IsComposite => FromColumns.Count > 1;
        public QueryType QueryType { get; init; }
        public string Operator { get; init; } = null!;
        public GqlObjectQuery FromTable { get; init; } = null!;
        public GqlObjectQuery ConnectedTable { get; init; } = null!;

        /// <summary>
        /// Set for many-to-many joins. The source-to-target hop passes through
        /// a junction table: the join FROM emits an extra INNER JOIN against
        /// <see cref="JunctionBridge.JunctionTable"/> so the collection is keyed
        /// by the source parent (src_id = source key) rather than the junction
        /// or target row. Null for plain single-/multi-link joins.
        /// </summary>
        public JunctionBridge? Bridge { get; init; }

        /// <summary>
        /// Emits <c>SELECT DISTINCT FromCol AS JoinId</c> (single column)
        /// or the suffixed multi-column projection used by the inner
        /// restricted sub-query. Pass a table alias when the columns must
        /// be qualified (nested join layer).
        /// </summary>
        public string EmitJoinIdProjection(ISqlDialect dialect, string? tableAlias = null)
        {
            var prefix = tableAlias is null ? string.Empty : $"{dialect.EscapeIdentifier(tableAlias)}.";
            return string.Join(", ", FromColumns.Select((col, i) =>
                $"{prefix}{dialect.EscapeIdentifier(col)} AS {dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, FromColumns.Count))}"));
        }

        /// <summary>
        /// Emits the <c>a.JoinId src_id</c> projection (single column) or
        /// the suffixed multi-column projection used by the outer wrap
        /// <c>SELECT</c> in <see cref="GqlObjectQuery.ToConnectedSqlParameterized"/>.
        /// Each key is read the way the parent row reads its source column
        /// (<see cref="ColumnReadProjection"/>): the reader matches <c>src_id</c> against that
        /// column's value with <see cref="object.Equals(object, object)"/>, so a parent key
        /// cast to text (a PostgreSQL <c>uuid</c>) must meet a <c>src_id</c> cast the same way.
        /// <c>JoinId</c> itself stays raw: the ON clauses compare it with the connected column.
        /// </summary>
        public string EmitSrcProjection(IDbModel model, ISqlDialect dialect, string innerAlias)
        {
            var ea = dialect.EscapeIdentifier(innerAlias);
            var fromTable = FromTable.DbTable;
            return string.Join(", ", FromColumns.Select((column, i) =>
            {
                var joinId = $"{ea}.{dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, FromColumns.Count))}";
                var read = fromTable.ColumnLookup.TryGetValue(column, out var dto)
                    ? ColumnReadProjection.Render(model, dialect, dto, joinId)
                    : joinId;
                return $"{read} {dialect.EscapeIdentifier(JoinKeyNames.SrcIdAt(i, FromColumns.Count))}";
            }));
        }

        /// <summary>
        /// Emits the ON-clause connecting the inner sub-query (alias
        /// <paramref name="leftAlias"/>, key columns aliased as
        /// <see cref="JoinKeyNames.JoinIdAt"/>) to the connected table
        /// (alias <paramref name="rightAlias"/>). Single-column joins
        /// produce one equality; composite joins AND every per-column pair.
        /// The matched destination columns come from
        /// <paramref name="rightColumns"/> — defaults to
        /// <see cref="ConnectedColumns"/> but the parent-restricted
        /// recursion passes its own parent ConnectedColumns instead.
        /// </summary>
        public (string Sql, IReadOnlyList<SqlParameterInfo> Parameters) EmitOnClause(
            ISqlDialect dialect,
            SqlParameterCollection parameters,
            string leftAlias,
            string rightAlias,
            IReadOnlyList<string>? rightColumns = null)
        {
            var rightCols = rightColumns ?? ConnectedColumns;
            var collected = new List<SqlParameterInfo>();
            var clauses = new List<string>(rightCols.Count);
            for (var i = 0; i < rightCols.Count; i++)
            {
                // A zero date on either side matches nothing, as the null it reads as does.
                var left = new TableFilter.FilterColumnRef(leftAlias, JoinKeyNames.JoinIdAt(i, rightCols.Count), null)
                {
                    Column = ColumnOf(FromTable, FromColumns.ElementAtOrDefault(i)),
                };
                var clause = TableFilter.GetSingleFilterParameterized(
                    dialect, parameters, left, Operator,
                    new FieldRef { TableName = rightAlias, ColumnName = rightCols[i] });
                clauses.Add(NoDate.Compared(dialect, ColumnOf(ConnectedTable, rightCols[i]),
                    $"{dialect.EscapeIdentifier(rightAlias)}.{dialect.EscapeIdentifier(rightCols[i])}", clause.Sql));
                collected.AddRange(clause.Parameters);
            }
            return (string.Join(" AND ", clauses), collected);
        }

        private static ColumnDto? ColumnOf(GqlObjectQuery? table, string? column)
            => column is not null && table?.DbTable?.ColumnLookup?.TryGetValue(column, out var found) == true ? found : null;

        public override string ToString()
        {
            return $"{JoinName}";
        }
    }

    /// <summary>
    /// Describes the junction hop for a many-to-many join. The join FROM clause
    /// becomes <c>(source) a JOIN junction j ON a.JoinId = j.JunctionSourceColumn
    /// JOIN target b ON j.JunctionTargetColumn = b.ConnectedColumn</c>, so the
    /// surfaced rows stay keyed by the source parent (src_id) and the per-parent
    /// window paging partitions by the source key — identical to multi-links.
    /// </summary>
    public sealed class JunctionBridge
    {
        public string JunctionTable { get; init; } = null!;
        /// <summary>Schema of the junction table; empty when unknown (unqualified reference).</summary>
        public string JunctionSchema { get; init; } = "";
        /// <summary>Junction column referencing the source (matched to source JoinId).</summary>
        public string JunctionSourceColumn { get; init; } = null!;
        /// <summary>Junction column referencing the target (matched to target ConnectedColumn).</summary>
        public string JunctionTargetColumn { get; init; } = null!;

        /// <summary>
        /// The resolved junction table, when the bridge came from the model. The read
        /// transformers compute its row scope (<see cref="Filter"/>) from it.
        /// </summary>
        public IDbTable? JunctionDbTable { get; init; }

        /// <summary>
        /// The junction table's own read filter (tenant, soft-delete, auto-filter, policy
        /// row scope), set by <c>QueryTransformerService</c>. A junction row is an
        /// association: one the caller cannot see (a soft-deleted membership) links nothing,
        /// so the bridge FROM renders this against the junction alias. Null when the
        /// junction has no read filter.
        /// </summary>
        internal TableFilter? Filter { get; set; }
    }

    public class FieldRef
    {
        public string? TableName { get; init; }
        public string ColumnName { get; init; } = null!;

        public override string ToString()
        {
            return TableName == null ? $"[{ColumnName}]" : $"[{TableName}].[{ColumnName}]";
        }
    }

    public class QueryLink
    {
        public QueryLink(TableJoin join, GqlObjectQuery fromTable, QueryLink? parent)
        {
            Join = join;
            FromTable = fromTable;
            Parent = parent;
        }

        public TableJoin Join { get; init; }
        public GqlObjectQuery FromTable { get; init; }
        public QueryLink? Parent { get; init; }
    }
}
