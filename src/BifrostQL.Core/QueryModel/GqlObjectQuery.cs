using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.QueryModel
{
    public enum QueryType
    {
        Standard = 0,
        Join = 1,
        Single = 2,
        Aggregate = 3,
    }

    public sealed class GqlObjectQuery
    {
        public GqlObjectQuery() { }
        //public TableJoin? JoinFrom { get; set; }
        /// <summary>
        /// The resolved table this node reads. Read-path identity is carried as
        /// <see cref="IDbTable"/> and never re-derived from <see cref="TableName"/>, which
        /// is ambiguous when two schemas define the same name (finding M11). Settable
        /// because a link node is parsed before its target is known: <see cref="ConnectLinks"/>
        /// resolves the relationship and stamps the identity here, alongside the
        /// <see cref="SchemaName"/> / <see cref="TableName"/> it already sets.
        /// </summary>
        public IDbTable DbTable { get; set; } = null!;
        public string SchemaName { get; set; } = "";
        public string TableName { get; set; } = "";
        public string FieldName { get; set; } = "";
        public string GraphQlName { get; set; } = "";
        public string? Alias { get; set; }
        public string Path { get; set; } = "";
        public string KeyName => $"{Alias ?? GraphQlName}";
        public QueryType QueryType { get; set; }
        public List<GqlObjectColumn> ScalarColumns { get; init; } = new();
        public List<GqlAggregateColumn> AggregateColumns { get; init; } = new();

        /// <summary>
        /// DB names of columns this node uses in a PREDICATE position that the query
        /// tree cannot express — a GROUP BY key, an aggregated value, or a
        /// distinct-value discovery run by a surface that builds its own SQL (the
        /// pivot surface). They are asserted against BOTH the column read guard and
        /// the column FILTER guard, exactly like <see cref="Sort"/>/<see cref="Filter"/>
        /// columns and the <c>&lt;table&gt;Aggregate</c> group/value columns.
        ///
        /// The pivot previously attached these as <see cref="ScalarColumns"/>, which is
        /// a read-only position: its pivotColumn/valueColumn therefore never met
        /// <see cref="Modules.IColumnFilterGuard"/>, so an envelope-encrypted column
        /// could be pivoted (leaking the distinct CIPHERTEXT set and its row counts
        /// through the discovery query) though the same column is rejected in
        /// <c>filter</c>, <c>_order</c>, and <c>_agg</c>.
        /// </summary>
        public List<string> PredicateColumns { get; init; } = new();

        /// <summary>
        /// When set, this node is a dedicated base-table GROUP BY aggregate query
        /// (<c>&lt;table&gt;Aggregate</c> root field). <see cref="AddSqlParameterized"/>
        /// emits a single grouped statement instead of the row SELECT/count/join set.
        /// </summary>
        public GroupedAggregate? GroupedAggregate { get; set; }

        public List<GqlObjectQuery> Links { get; set; } = new();
        public List<string> Sort { get; set; } = new();

        /// <summary>
        /// The parent table's read filter (tenant, soft-delete, auto-filter, policy row scope)
        /// for each to-one relationship a <see cref="Sort"/> token orders by
        /// (<see cref="LinkSortColumns"/>), keyed by link field name. Set by
        /// <c>QueryTransformerService</c>; a null value means the parent table has no read
        /// filter. The sort sub-query ANDs it in, so the ordering never reads a parent row the
        /// caller cannot see (that row's value sorts as NULL, like the link field reading null).
        /// </summary>
        internal Dictionary<string, TableFilter?> SortLinkScopes { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The child table's read filter for each to-many relationship a <see cref="Sort"/>
        /// existence token orders by (<c>pins__exists_desc</c>, <see cref="LinkSortColumns.ExistsFor"/>),
        /// keyed by link field name. Set by <c>QueryTransformerService</c>; null means the child
        /// table has no read filter. The existence test ANDs it in, so only related rows the
        /// caller can read count: under a policy row scope, only the caller's own.
        /// </summary>
        internal Dictionary<string, TableFilter?> SortExistsScopes { get; } = new(StringComparer.Ordinal);
        public TableFilter? Filter { get; set; }
        public int? Limit { get; set; }
        /// <summary>
        /// Rows to skip before the window. A negative offset reads as no offset (0), as
        /// <c>_table</c>'s does: passed through, SQL Server refused <c>OFFSET -3 ROWS</c>,
        /// the other dialects dropped it, and a per-parent window
        /// (<see cref="ISqlDialect.ConnectedPaging"/>) shrank by it.
        /// </summary>
        public int? Offset
        {
            get => _offset;
            set => _offset = value < 0 ? 0 : value;
        }
        private int? _offset;
        public bool IsFragment { get; set; }
        public bool IncludeResult { get; set; }

        /// <summary>
        /// A paged root read whose caller did not select <c>total</c>: the count statement is
        /// left out, so the request costs one statement per table. Only the GraphQL builder
        /// sets it, because only there does the selection say that nobody reads the total.
        /// </summary>
        internal bool TotalNotSelected { get; init; }

        /// <summary>
        /// The caller selected the rows but no column of them (<c>data { __typename }</c>):
        /// the row statement projects a constant, so there is still one row per record.
        /// </summary>
        internal bool RowsWithoutColumns { get; init; }

        /// <summary>
        /// When set, the row window is a keyset seek over each row's S3 object-key suffix
        /// (<see cref="ISqlDialect.ObjectKeyExpression"/>): rows are ordered by that text in
        /// binary order and filtered to the range's bounds, all in SQL, so a listing page
        /// returns at most its window instead of the whole bucket. It replaces
        /// <see cref="Sort"/> and the primary-key tie-break (the key text is unique per row,
        /// so it is a total order). Only a flat root read may carry it: no sort, offset,
        /// joins, aggregates, totals, or grouped aggregate. The dialect refuses a key column
        /// type it cannot render byte-identically (<see cref="NotSupportedException"/>).
        /// </summary>
        public ObjectKeyRange? ObjectKeyRange { get; set; }

        /// <summary>
        /// Module query-argument values (keyed by module context key, e.g.
        /// <c>include_deleted</c>) captured off this node's GraphQL field
        /// arguments. Threaded into the user context under table-scoped keys by
        /// <c>QueryTransformerService</c> so module filter transformers honor
        /// them per node — on nested join fields, not just the root field.
        /// </summary>
        public IReadOnlyDictionary<string, object?> ModuleQueryArguments { get; set; } =
            Modules.ModuleApiRegistry.EmptyArguments;
        public List<TableJoin> Joins { get; set; } = new();
        public IEnumerable<TableJoin> RecurseJoins => Joins.Concat(Joins.SelectMany(j => j.ConnectedTable.RecurseJoins));

        /// <summary>
        /// Per-row predicates projected beside the selected columns for a provider computed
        /// column (<see cref="GqlObjectColumn.ProjectedPredicate"/>). Filled per request by
        /// <see cref="Modules.RowCapabilityProvider.ProjectPredicates"/>, never by the client.
        /// </summary>
        internal List<GqlObjectColumn> ProjectedPredicates { get; } = new();

        /// <summary>
        /// Refuses a selected column whose result-set name is one the engine reads itself:
        /// the reader correlates links, aggregates and <c>_can</c> by column NAME (a link's
        /// key columns under their DB names, a connected row's <c>src_id</c>, a paged row's
        /// <c>__rn</c>/<c>__total</c>). A client alias taking such a name displaced the
        /// engine's column (<see cref="FullColumnNames"/> keeps the first of a name), so
        /// <c>orders { customer_id: id customers { id } }</c> correlated each order's
        /// customer by the order's own id. A column read unaliased under its own DB name is
        /// the engine's column itself and passes. <paramref name="extraNames"/> adds the
        /// names a connected node's statement projects around its columns.
        /// </summary>
        private void RefuseStructuralAliases(IEnumerable<string> extraNames)
        {
            var reserved = new HashSet<string>(
                Joins.SelectMany(j => j.FromColumns)
                    .Concat(ScalarColumns.Where(c => c.IsProviderComputed).SelectMany(ProviderDependencies))
                    .Concat(ProjectedPredicates.Select(c => c.GraphQlDbName))
                    .Concat(AggregateColumns.Count == 0
                        ? Enumerable.Empty<string>()
                        : DbTable.KeyColumns.Select(c => c.DbName)
                            .Concat(AggregateColumns.Where(a => a.Links.Count > 0).SelectMany(a => a.ParentKeyColumnDbNames)))
                    .Concat(extraNames),
                SqlNameComparer.Instance);
            if (reserved.Count == 0)
                return;

            foreach (var column in ScalarColumns)
            {
                if (column.IsProviderComputed || column.GraphQlDbName.StartsWith("__", StringComparison.Ordinal))
                    continue;
                if (!reserved.Contains(column.GraphQlDbName))
                    continue;
                if (column.ComputedColumn is null && SqlNameComparer.Instance.Equals(column.DbDbName, column.GraphQlDbName))
                    continue;
                throw new BifrostExecutionError(
                    $"The alias '{column.GraphQlDbName}' names a column the query reads to resolve a relationship or aggregate. Choose another alias.");
            }
        }

        public IEnumerable<GqlObjectColumn> FullColumnNames =>
            ScalarColumns
            .Where(c => c.GraphQlDbName.StartsWith("__") == false && !c.IsProviderComputed)
            .Concat(ScalarColumns
                .Where(c => c.IsProviderComputed)
                .SelectMany(c => ProviderDependencies(c).Select(d => new GqlObjectColumn(d))))
            // Every key column of every join: the reader keys a link by all of them
            // (JoinKeyValues.FromParentRow), selected or not.
            .Concat(Joins.SelectMany(j => j.FromColumns).Select(c => new GqlObjectColumn(c)))
            // Caller-dependent per-row booleans a provider reads (_can's write scope), set by
            // the read transformers that hold the caller's context.
            .Concat(ProjectedPredicates)
            .DistinctBy(c => c.GraphQlDbName, SqlNameComparer.Instance);

        private IEnumerable<string> ProviderDependencies(GqlObjectColumn column)
        {
            var dependencies = column.ComputedColumn!.Dependencies;
            if (dependencies.Count == 0)
                return DbTable.KeyColumns.Select(c => c.DbName);

            return dependencies.Select(d => Modules.ComputedColumns.ComputedColumnDefinition.ResolveDependencyColumn(DbTable, d));
        }

        /// <summary>
        /// Translates GraphQL sort tokens (e.g. "name_asc", "id_desc") into dialect-escaped
        /// ORDER BY column expressions. Centralizes the `_asc`/`_desc` suffix parsing and
        /// identifier escaping used by every pagination call site below, optionally
        /// qualifying each column with an escaped alias prefix (e.g. "b" -> `b`.`col`).
        /// The token's column part is the GraphQL column name; it is mapped back to the
        /// database column name via the node's table before escaping, so a column
        /// whose GraphQL name differs from its DB name (e.g. "Order Date" -> "Order_Date")
        /// sorts correctly in nested/paged/restricted paths, not only where a projection
        /// alias happens to cover it.
        /// <para>A to-one relationship token (<c>clients__name_asc</c>,
        /// <see cref="LinkSortColumns"/>) renders as a correlated scalar sub-query over the
        /// parent table, ANDed with that table's read filter from <see cref="SortLinkScopes"/>;
        /// its parameters are added to <paramref name="ctx"/>.</para>
        /// <para>A to-many existence token (<c>pins__exists_desc</c>) renders as
        /// <c>CASE WHEN EXISTS (...) THEN 1 ELSE 0 END</c> over the child table, ANDed with that
        /// table's read filter from <see cref="SortExistsScopes"/>.</para>
        /// </summary>
        private static List<string>? RenderSortColumns(SqlBuildContext ctx, GqlObjectQuery node, string? alias = null)
        {
            if (!node.Sort.Any())
                return null;

            var table = node.DbTable;
            // A column named twice orders by its FIRST token: a later token could only break
            // ties the first already broke. SQL Server refuses a repeated ORDER BY column
            // (error 169) where the other engines ignore it, so the repeat is dropped here.
            return node.Sort.DistinctBy(s => SplitSortToken(s).GraphQlName, StringComparer.Ordinal).Select(s =>
            {
                var (graphQlName, direction) = SplitSortToken(s);
                if (LinkSortColumns.TryResolve(table, graphQlName, out var target))
                    return $"{LinkSortExpression(ctx, node, target, alias)} {direction}";
                if (LinkSortColumns.TryResolveExists(table, graphQlName, out var exists))
                    return $"{ExistsSortExpression(ctx, node, exists, alias)} {direction}";
                var (dbName, _) = ParseSortToken(table, s);
                return $"{SortColumnReference(ctx, node, dbName, alias)} {direction}";
            }).ToList();
        }

        /// <summary>
        /// The ORDER BY reference to one of <paramref name="node"/>'s own columns, so the sort
        /// orders by the stored value under the column's native ordering. Under an
        /// <paramref name="alias"/> it is <c>alias.col</c>. At the unaliased root a bare
        /// <c>col</c> is not enough for a column the read projects as text
        /// (<see cref="ColumnReadProjection"/>: on PostgreSQL an enum, inet, interval, money,
        /// a temporal type): the SELECT names that projection <c>col</c> too, and PostgreSQL
        /// binds a bare ORDER BY name to the output column first, so the rows sorted by the
        /// label text (an enum's <c>'high' &lt; 'low' &lt; 'medium'</c>, not its declared
        /// order; <c>'10.0.0.10' &lt; '10.0.0.2'</c>). Such a column is qualified with the
        /// table reference the FROM names, which always means the input column. The filter
        /// operators compare the native value as well, so a sort and a range filter agree.
        /// </summary>
        private static string SortColumnReference(SqlBuildContext ctx, GqlObjectQuery node, string dbName, string? alias)
        {
            var dialect = ctx.Dialect;
            var escaped = dialect.EscapeIdentifier(dbName);
            if (alias != null)
                return $"{dialect.EscapeIdentifier(alias)}.{escaped}";
            var table = node.DbTable;
            if (table != null
                && table.ColumnLookup.TryGetValue(dbName, out var column)
                && ColumnReadProjection.ReadsAsText(ctx.Model, dialect, column))
                return $"{dialect.TableReference(node.SchemaName, node.TableName)}.{escaped}";
            return escaped;
        }

        /// <summary>
        /// <c>(SELECT sortp.col FROM parent sortp WHERE sortp.key = outer.fk AND scope)</c>: the
        /// parent row's column for a to-one sort token. The outer row is referenced by
        /// <paramref name="alias"/>, or by the bare table name in an unaliased FROM (as filters
        /// qualify their columns). The parent is aliased so a self-referencing link still
        /// correlates to the outer row.
        /// </summary>
        private static string LinkSortExpression(SqlBuildContext ctx, GqlObjectQuery node, LinkSortColumns.Target target, string? alias)
        {
            var dialect = ctx.Dialect;
            const string parentAlias = "sortp";
            var ep = dialect.EscapeIdentifier(parentAlias);
            var outer = dialect.EscapeIdentifier(alias ?? node.DbTable.DbName);
            var link = target.Link;
            var correlation = link.ParentIds.Zip(link.ChildIds,
                (p, c) => $"{ep}.{dialect.EscapeIdentifier(p.DbName)} = {outer}.{dialect.EscapeIdentifier(c.DbName)}");
            var wheres = new List<string>(correlation);
            var joins = "";
            if (node.SortLinkScopes.TryGetValue(target.LinkName, out var scope) && scope is not null)
            {
                var parts = scope.RenderParts(ctx.Model, dialect, ctx.Parameters, parentAlias);
                joins = parts.Joins;
                if (!string.IsNullOrWhiteSpace(parts.Where))
                    wheres.Add($"({parts.Where})");
            }
            var parentRef = dialect.TableReference(link.ParentTable.TableSchema, link.ParentTable.DbName);
            return $"(SELECT {ep}.{dialect.EscapeIdentifier(target.Column.DbName)} FROM {parentRef} {ep}{joins} WHERE {string.Join(" AND ", wheres)})";
        }

        /// <summary>
        /// <c>(CASE WHEN EXISTS (SELECT 1 FROM child sortc WHERE sortc.fk = outer.key AND
        /// discriminator AND scope) THEN 1 ELSE 0 END)</c>: 1 when the outer row has a related row
        /// the caller can read through a to-many link, else 0. A polymorphic link's discriminator
        /// (<c>sortc.entity_type = 'project'</c>) is ANDed in, as the collection field does. The
        /// child is aliased so a self-referencing link still correlates to the outer row.
        /// </summary>
        private static string ExistsSortExpression(SqlBuildContext ctx, GqlObjectQuery node, LinkSortColumns.ExistsTarget target, string? alias)
        {
            var dialect = ctx.Dialect;
            const string childAlias = "sortc";
            var ec = dialect.EscapeIdentifier(childAlias);
            var outer = dialect.EscapeIdentifier(alias ?? node.DbTable.DbName);
            var link = target.Link;
            var wheres = link.ChildIds.Zip(link.ParentIds,
                (c, p) => $"{ec}.{dialect.EscapeIdentifier(c.DbName)} = {outer}.{dialect.EscapeIdentifier(p.DbName)}").ToList();

            TableFilter? filter = null;
            if (link.TypePredicate is { } predicate)
                filter = TableFilter.FromObject(
                    new Dictionary<string, object?>
                    {
                        [predicate.Column.GraphQlName] = new Dictionary<string, object?> { ["_eq"] = predicate.Value },
                    },
                    link.ChildTable);
            if (node.SortExistsScopes.TryGetValue(target.LinkName, out var scope) && scope is not null)
                filter = filter is null ? scope : TableFilter.CombineAnd(filter, scope);

            var joins = "";
            if (filter is not null)
            {
                var parts = filter.RenderParts(ctx.Model, dialect, ctx.Parameters, childAlias);
                joins = parts.Joins;
                if (!string.IsNullOrWhiteSpace(parts.Where))
                    wheres.Add($"({parts.Where})");
            }
            var childRef = dialect.TableReference(link.ChildTable.TableSchema, link.ChildTable.DbName);
            return $"(CASE WHEN EXISTS (SELECT 1 FROM {childRef} {ec}{joins} WHERE {string.Join(" AND ", wheres)}) THEN 1 ELSE 0 END)";
        }

        private static (string GraphQlName, string Direction) SplitSortToken(string token) => token switch
        {
            { } when token.EndsWith("_asc") => (token[..^4], "asc"),
            { } when token.EndsWith("_desc") => (token[..^5], "desc"),
            _ => throw new BifrostExecutionError($"Unsupported sort token '{token}'; expected suffix '_asc' or '_desc'.")
        };

        /// <summary>
        /// Splits a GraphQL sort token into its database column name and direction,
        /// mapping the GraphQL column name back to its DB name. When the node has no
        /// resolved table, or the token is not a mapped scalar column (e.g. a
        /// projection alias), the name is left as-is.
        /// </summary>
        private static (string DbName, string Direction) ParseSortToken(IDbTable? table, string token)
        {
            var (graphQlName, direction) = SplitSortToken(token);
            if (table != null && table.GraphQlLookup.TryGetValue(graphQlName, out var col))
                return (col.DbName, direction);
            return (graphQlName, direction);
        }

        /// <summary>
        /// The server-side row ceiling for one query surface. Resolved from the model's
        /// <c>MetadataKeys.Model.MaxQueryRows</c> metadata (<c>BifrostQL:Metadata
        /// { max-query-rows: N }</c>) so the HOST sets it, never the client: the no-limit
        /// sentinel (<c>limit: -1</c>) and any explicit limit above the ceiling are clamped to
        /// it. Without this, any client could materialize an entire table (root query or
        /// nested collection) in one request — the wire-reachable unbounded read.
        ///
        /// <para>Preserved semantics: an explicit <c>limit: 0</c> still yields an empty
        /// result — only unbounded or over-ceiling requests are clamped. A null limit is
        /// resolved to <see cref="DefaultRowWindow"/> INSIDE <see cref="ResolveRowWindow"/>,
        /// so the ceiling binds an unspecified limit as well. Paged collections
        /// clamp PER PARENT (the window is per-parent); flat collections clamp globally,
        /// matching the shape of the limit each surface documents.</para>
        /// </summary>
        internal const int DefaultMaxQueryRows = 10_000;

        /// <summary>
        /// The window a read takes when the caller names no <c>limit</c> — root rows,
        /// per-parent paged collections, the restricted join-id sub-query, and grouped
        /// aggregates alike: the same 100 rows <see cref="ISqlDialect.Pagination"/> and
        /// <see cref="ISqlDialect.ConnectedPaging"/> default a null limit to. It is
        /// applied INSIDE <see cref="ResolveRowWindow"/>, not at the call sites, so an
        /// unspecified limit can never bypass the ceiling (an operator ceiling below
        /// 100 binds an unspecified limit too) and the restricted join-id sub-query
        /// pages with the SAME bound as the parent SELECT instead of spanning every
        /// parent row. One constant for rows and groups: two names for one window drift.
        /// </summary>
        public const int DefaultRowWindow = 100;

        /// <summary>
        /// The one read that takes no row window: <c>BifrostOperationContext.QueryAllAsync</c>,
        /// the host's own code reading a whole set inside its operation, as one statement so
        /// every row comes from one snapshot. Only the engine sets it (internal init); no client
        /// surface reaches it, and every client-reachable read keeps <see cref="ResolveRowWindow"/>.
        /// A root-only query: it carries no links, so no other statement pages it.
        /// </summary>
        internal bool ReadsWholeSet { get; init; }

        /// <summary>
        /// The model's <c>max-query-rows</c> ceiling, or <see cref="DefaultMaxQueryRows"/>
        /// when unset. The one parse of the key: <see cref="ResolveRowWindow"/> clamps with
        /// it and <c>ModelConfigValidator</c> checks it at load, so the two cannot disagree.
        /// A present value that is not a positive integer throws.
        /// </summary>
        public static int MaxQueryRows(IDbModel dbModel) =>
            Utils.MetadataNumber.PositiveInt(
                dbModel.GetMetadataValue(MetadataKeys.Model.MaxQueryRows),
                DefaultMaxQueryRows,
                MetadataKeys.Model.MaxQueryRows);

        /// <summary>
        /// Resolves the row window for a read surface to a NON-nullable value:
        /// <paramref name="requested"/> ?? <see cref="DefaultRowWindow"/>, clamped to
        /// the model's max-query-rows ceiling. A bare null is therefore correct by
        /// construction — the nullable clamp this replaced returned a null limit
        /// unchanged, letting an unspecified limit fall through
        /// to the dialect's own null → 100 default BELOW the ceiling, so under
        /// <c>max-query-rows: 5</c> the read still returned 100 rows (H7, M9,
        /// fe6f9129). No read surface takes an unbounded window: the flat-collection
        /// path passes the explicit no-limit sentinel (-1), which clamps to the
        /// ceiling here like any over-ceiling request. An explicit <c>limit: 0</c>
        /// still yields an empty result.
        /// </summary>
        public static int ResolveRowWindow(IDbModel dbModel, int? requested)
        {
            if (requested == 0)
                return 0;
            var ceiling = MaxQueryRows(dbModel);
            var limit = requested ?? DefaultRowWindow;
            if (limit < 0 || limit > ceiling)
                return ceiling;
            return limit;
        }

        /// <summary>
        /// The WHERE of a statement whose resolved row window is zero (<c>limit: 0</c>): no
        /// row passes it on any engine, and it needs no window. A zero window never reaches
        /// <see cref="ISqlDialect.Pagination"/>, because SQL Server refuses
        /// <c>FETCH NEXT 0 ROWS ONLY</c> (error 10744). It replaces the node's filter (no row
        /// passes either way), keeps the projection so the reader still finds the result set,
        /// and leaves the count statement its real filter, so the total stays correct.
        /// </summary>
        private static readonly ParameterizedSql EmptyWindowFilter = new(" WHERE 1=0", Array.Empty<SqlParameterInfo>());

        /// <summary>
        /// True when a per-parent paged row with window row number <paramref name="rowNumber"/>
        /// is on the page that <paramref name="offset"/> and <paramref name="limit"/> (the
        /// node's raw arguments) ask for. <see cref="ISqlDialect.ConnectedPaging"/> keeps one
        /// row outside the window for a parent whose window is empty (<c>limit: 0</c>, or an
        /// offset at or past its row count), only to carry that parent's total; it is not data.
        /// The window's upper bound is already applied in SQL.
        /// </summary>
        public static bool IsInPagedWindow(long rowNumber, int? offset, int? limit)
            => limit != 0 && rowNumber > (offset ?? 0);

        /// <summary>
        /// ORDER BY expressions for a query that is about to be PAGED: the caller's
        /// sort, then the table's primary key ascending as a tie-break.
        ///
        /// A LIMIT/OFFSET window over an unordered (or non-uniquely ordered) result
        /// is undefined — the engine may return any qualifying rows. That is not
        /// merely untidy here: a link field's rows are fetched by a SEPARATE
        /// statement that re-pages the parent table down to its join-id columns
        /// (<see cref="GetRestrictedSqlParameterized"/>). Two statements with
        /// different projections can pick different access paths, so the two windows
        /// drift apart and the parent rows returned to the caller correlate against a
        /// join-id set for rows they are not — every link field on the page resolves
        /// null/empty. Giving both statements the same total order makes them select
        /// the same rows by construction. Keyless tables (views) have no total order
        /// available, so they keep the caller's sort alone.
        /// </summary>
        private static IEnumerable<string>? RenderPagedSortColumns(SqlBuildContext ctx, GqlObjectQuery node, string? alias = null)
        {
            var table = node.DbTable;
            var rendered = RenderSortColumns(ctx, node, alias) ?? new List<string>();
            if (table == null)
                return rendered.Count > 0 ? rendered : null;

            var sorted = new HashSet<string>(
                node.Sort.Select(s => ParseSortToken(table, s).DbName), SqlNameComparer.Instance);
            // The tie-break orders as the restricted window (alias "b") does: by the native key,
            // never its text projection, so the two windows select the same rows.
            rendered.AddRange(table.KeyColumns
                .Where(c => !sorted.Contains(c.DbName))
                .Select(c => $"{SortColumnReference(ctx, node, c.DbName, alias)} asc"));

            return rendered.Count > 0 ? rendered : null;
        }

        /// <summary>
        /// The page of this node's rows: <c>SELECT {projection} FROM {table}{filter}</c>
        /// windowed by the caller's sort plus the primary-key tie-break
        /// (<see cref="RenderPagedSortColumns"/>), <see cref="Offset"/>, and the clamped
        /// <see cref="ResolveRowWindow"/> limit. The root row SELECT and every statement
        /// that must touch only the rows on that page (the link join-id window in
        /// <see cref="GetRestrictedSqlParameterized"/>, and the first hop of every per-row aggregate in
        /// <see cref="GqlAggregateColumn.ToSqlParameterized"/>) build their window here, so they
        /// all select the same rows by construction. <paramref name="projection"/> is
        /// rendered against the unaliased table.
        /// </summary>
        internal ParameterizedSql PagedRowWindowSql(IDbModel dbModel, ISqlDialect dialect, SqlParameterCollection parameters, string projection, ParameterizedSql filter)
        {
            var tableRef = dialect.TableReference(SchemaName, TableName);
            var select = new ParameterizedSql($"SELECT {projection} FROM {tableRef}", Array.Empty<SqlParameterInfo>());
            // A whole-set read keeps the ORDER BY and takes no window (the dialects' -1).
            var window = ReadsWholeSet ? -1 : ResolveRowWindow(dbModel, Limit);
            if (window == 0)
                return select.Append(EmptyWindowFilter);
            var sortCols = ObjectKeyRange != null
                ? new[] { $"{ObjectKeySql(dbModel, dialect)} asc" }
                : RenderPagedSortColumns(new SqlBuildContext(dbModel, dialect, parameters), this);
            var pagination = ReadsWholeSet
                ? dialect.Pagination(sortCols, null, -1)
                : dialect.Pagination(sortCols, Offset, window);
            return select
                .Append(filter)
                .Append(pagination);
        }

        /// <summary>
        /// Fails fast when an aggregate selection cannot be correlated back to its
        /// parent rows. A keyless table (view / no PK) has nothing to correlate on;
        /// a composite PK would silently group by only the first key column and hand
        /// every row a value aggregated across all rows sharing that column — wrong
        /// data, not an error. Both cases are deferred features, so throw a clear
        /// error instead of the opaque KeyNotFoundException / "Sequence contains no
        /// elements" (or silently-wrong data) the execution path would produce.
        /// </summary>
        private void ValidateAggregateKeying()
        {
            if (AggregateColumns.Count == 0)
                return;

            if (!DbTable.KeyColumns.Any())
                throw new BifrostExecutionError(
                    $"Aggregate queries require a primary key on table '{GraphQlName}'; " +
                    $"table '{TableName}' has no primary key, so aggregate results cannot be correlated to its rows.");

            if (DbTable.KeyColumns.Skip(1).Any())
                throw new BifrostExecutionError(
                    $"Aggregate queries on composite-primary-key table '{GraphQlName}' are not supported; " +
                    "aggregate correlation uses a single key column and would produce incorrect results.");
        }

        /// <summary>
        /// Ensures the base SELECT projects every column ReaderEnum needs to correlate
        /// aggregate rows. Aggregate correlation matches each aggregate row back to its
        /// parent row by the column the aggregate joined on (ParentKeyColumnDbNames —
        /// the parent PK for a OneToMany first hop, the child FK for a ManyToOne first
        /// hop). That column MUST be in the SELECT even when the user selected only
        /// non-key scalars (`data { name _agg {...} }`) or nothing at all
        /// (`data { _agg {...} }`) — otherwise ReaderEnum threw KeyNotFoundException
        /// probing a column that was never projected. Also project the key column(s)
        /// so an aggregate-only selection still emits a base result set with its row
        /// identity. Link-less aggregates are skipped here: they are rejected later by
        /// GqlAggregateColumn.ToSqlParameterized with a clearer message, and probing
        /// ParentKeyColumnDbNames would pre-empt it.
        /// </summary>
        private List<GqlObjectColumn> AppendAggregateKeyColumns(List<GqlObjectColumn> fullColumns)
        {
            if (AggregateColumns.Count == 0)
                return fullColumns;

            var neededDbNames = DbTable.KeyColumns.Select(c => c.DbName)
                .Concat(AggregateColumns.Where(a => a.Links.Count > 0).SelectMany(a => a.ParentKeyColumnDbNames));
            return fullColumns
                .Concat(neededDbNames.Select(n => new GqlObjectColumn(n)))
                .DistinctBy(c => c.GraphQlDbName, SqlNameComparer.Instance)
                .ToList();
        }

        public void AddSqlParameterized(IDbModel dbModel, ISqlDialect dialect, IDictionary<string, ParameterizedSql> sqls, SqlParameterCollection parameters, QueryLink? queryLink = null)
        {
            // A grouped base-table aggregate emits ONE statement (no row SELECT,
            // count, nested _agg, or joins). Its WHERE is this node's Filter, which
            // the transformer service has already augmented with tenant/soft-delete
            // scope, so grouping runs over the caller-visible rows only.
            if (GroupedAggregate is { } grouped)
            {
                var aggFilter = GetFilterSqlParameterized(dbModel, dialect, parameters);
                var aggTableRef = dialect.TableReference(SchemaName, TableName);

                // The group window obeys the SAME server ceiling as a row read:
                // `groupBy: [id]` is one group per row, so an unpaged grouped
                // aggregate is an unbounded table read wearing an aggregate's
                // clothes. A whole-table aggregate (no group keys) is one row by
                // construction and needs no window.
                if (grouped.GroupColumns.Count == 0)
                {
                    sqls[KeyName] = grouped.ToSqlParameterized(dialect, aggTableRef, aggFilter);
                    return;
                }

                // An unspecified limit resolves to the default window INSIDE the
                // resolver, then clamps: an operator who caps reads at 5 rows must
                // not receive 100 groups.
                var groupLimit = ResolveRowWindow(dbModel, Limit);
                sqls[KeyName] = groupLimit == 0
                    ? grouped.ToSqlParameterized(dialect, aggTableRef, EmptyWindowFilter)
                    : grouped.ToSqlParameterized(dialect, aggTableRef, aggFilter)
                        .Append(dialect.Pagination(grouped.OrderColumns(dialect), Offset, groupLimit));
                return;
            }

            ValidateAggregateKeying();
            RefuseStructuralAliases(Enumerable.Empty<string>());
            ValidateObjectKeyRange();

            var fullColumns = AppendAggregateKeyColumns(FullColumnNames.ToList());
            var tableRef = dialect.TableReference(SchemaName, TableName);

            var filter = ObjectKeyRange == null
                ? GetFilterSqlParameterized(dbModel, dialect, parameters)
                : RenderFilterSql(dbModel, dialect, parameters, null, ObjectKeyPredicate(dbModel, dialect, parameters));
            var sqlKeyName = queryLink == null ? KeyName : queryLink.Join.JoinName;

            if (fullColumns.Count > 0)
            {
                var columnSql = string.Join(",", fullColumns.Select(n => n.ToSelectSql(dbModel, DbTable, dialect, parameters)));
                sqls[sqlKeyName] = PagedRowWindowSql(dbModel, dialect, parameters, columnSql, filter);
            }
            else if (RowsWithoutColumns)
            {
                sqls[sqlKeyName] = PagedRowWindowSql(dbModel, dialect, parameters, $"1 {dialect.EscapeIdentifier("__row")}", filter);
            }

            // Without a row statement the count is the only one, and a batch needs one.
            if (IncludeResult && !(TotalNotSelected && sqls.ContainsKey(sqlKeyName)))
            {
                // Unfiltered totals may use the dialect's catalog-backed count
                // (SQL Server: sys.partitions) — COUNT(*) scans the table on
                // every page turn. Any filter (user, tenant, soft-delete) must
                // flow into a real COUNT(*): a catalog counter cannot see it.
                var countSql = string.IsNullOrEmpty(filter.Sql)
                    ? dialect.UnfilteredCountSql(SchemaName, TableName) ?? $"SELECT COUNT(*) FROM {tableRef}"
                    : $"SELECT COUNT(*) FROM {tableRef}";
                sqls[$"{sqlKeyName}=>count"] = new ParameterizedSql(countSql, Array.Empty<SqlParameterInfo>()).Append(filter);
            }

            foreach (var col in AggregateColumns)
            {
                var aggregateSql = col.ToSqlParameterized(dbModel, dialect, parameters, this, filter);
                col.SqlKey = $"{sqlKeyName}=>agg_{col.FinalColumnGraphQlName}";
                sqls[col.SqlKey] = aggregateSql;
            }

            var ctx = new SqlBuildContext(dbModel, dialect, parameters);
            foreach (var join in Joins)
            {
                var joinQueryLink = new QueryLink(join, this, queryLink);
                AddJoinSqlParameterized(ctx, sqls, joinQueryLink);
            }
        }

        private static void AddJoinSqlParameterized(SqlBuildContext ctx, IDictionary<string, ParameterizedSql> sqls, QueryLink queryLink)
        {
            // _agg statements correlate to the root page only (AddSqlParameterized's
            // root loop); below the root no statement is built and the reader would
            // find no result set for the field. Refuse it rather than fail opaquely.
            if (queryLink.Join.ConnectedTable.AggregateColumns.Count > 0)
                throw new Resolvers.BifrostExecutionError(
                    $"_agg is supported only on root table fields, not under '{queryLink.Join.Alias ?? queryLink.Join.Name}'.");
            var main = GetRestrictedSqlParameterized(ctx.Model, ctx.Dialect, ctx.Parameters, queryLink);
            var sql = ToConnectedSqlParameterized(ctx.Model, ctx.Dialect, ctx.Parameters, main, queryLink.Join);
            sqls[queryLink.Join.JoinName] = sql;

            foreach (var join in queryLink.Join.ConnectedTable.Joins)
            {
                var joinQueryLink = new QueryLink(join, queryLink.Join.ConnectedTable, queryLink);
                AddJoinSqlParameterized(ctx, sqls, joinQueryLink);
            }
        }

        public static ParameterizedSql ToConnectedSqlParameterized(IDbModel dbModel, ISqlDialect dialect, SqlParameterCollection parameters, ParameterizedSql main, TableJoin tableJoin)
        {
            var ctx = new SqlBuildContext(dbModel, dialect, parameters);
            var connectedDbTable = tableJoin.ConnectedTable.DbTable;
            var srcCount = tableJoin.FromColumns.Count;
            tableJoin.ConnectedTable.RefuseStructuralAliases(
                Enumerable.Range(0, srcCount).Select(i => JoinKeyNames.SrcIdAt(i, srcCount))
                    .Concat(tableJoin.ConnectedTable.IncludeResult
                        ? new[] { PagedKeys.RowNumber, PagedKeys.Total }
                        : Array.Empty<string>()));
            var joinColumnSql = string.Join(",",
                tableJoin.ConnectedTable.FullColumnNames.Select(c => c.ToSelectSql(dbModel, connectedDbTable, dialect, parameters, "b", useAsKeyword: true)));

            var srcProjection = tableJoin.EmitSrcProjection(dbModel, dialect, "a");
            // The connected table may contribute no columns of its own (e.g. a
            // polymorphic/child collection selected with only the relationship,
            // no scalar fields). Appending ", {empty}" produced "src_id, FROM"
            // → "Incorrect syntax near ','". Only join the child projection when
            // it has content.
            var projection = string.IsNullOrEmpty(joinColumnSql)
                ? srcProjection
                : $"{srcProjection}, {joinColumnSql}";
            return ConnectedRowsSql(ctx, main, tableJoin, projection, keepTotalCarriers: true);
        }

        /// <summary>
        /// The rows <paramref name="tableJoin"/> returns for the parent set
        /// <paramref name="main"/>, projected as <paramref name="projection"/> over the
        /// connected table's alias <c>b</c>: the join's own filter and its window (single
        /// link, per-parent paged collection, or flat collection) applied exactly as the
        /// field's statement applies them.
        /// </summary>
        /// <param name="keepTotalCarriers">True only for the field's own statement, whose
        /// reader takes each paged parent's total from its rows: a parent with an empty window
        /// keeps one row outside it (<see cref="ISqlDialect.ConnectedPaging"/>). A restricted
        /// parent set for a deeper level passes false, so it holds only rows on the page.</param>
        private static ParameterizedSql ConnectedRowsSql(SqlBuildContext ctx, ParameterizedSql main, TableJoin tableJoin, string projection, bool keepTotalCarriers)
        {
            var dbModel = ctx.Model;
            var dialect = ctx.Dialect;
            var parameters = ctx.Parameters;
            var connectedDbTable = tableJoin.ConnectedTable.DbTable;

            // Schema-qualify the joined tables. The root FROM already qualifies via
            // TableReference; an unqualified join target resolves against the
            // connection's default schema — an invalid-object error for tables in
            // other schemas, or worse, a silent read of a same-named default-schema
            // table.
            var connectedTableRef = dialect.TableReference(connectedDbTable.TableSchema, tableJoin.ConnectedTable.TableName);

            string fromClause;
            IReadOnlyList<SqlParameterInfo> relationParams;
            if (tableJoin.Bridge is { } bridge)
            {
                (fromClause, relationParams) = BuildBridgeFromClause(ctx, tableJoin, bridge, main, connectedTableRef);
            }
            else
            {
                var ea = dialect.EscapeIdentifier("a");
                var eb = dialect.EscapeIdentifier("b");
                var (relationSql, rp) = tableJoin.EmitOnClause(dialect, parameters, "a", "b");
                relationParams = rp;
                fromClause = $"FROM ({main.Sql}) {ea}"
                    + $" INNER JOIN {connectedTableRef} {eb} ON {relationSql}";
            }
            var wrap = $"SELECT {projection} {fromClause}";

            // Transformer-derived filters (tenant isolation, soft-delete, policy
            // row scope) land on ConnectedTable.Filter and must constrain EVERY
            // join type. Single links (forward FK / _single) previously returned
            // before the filter was applied, silently exposing soft-deleted,
            // cross-tenant, and policy-scoped-out parent rows. Fail-closed: a
            // filtered-out parent simply has no matching row, so the field
            // resolves null.
            var filter = tableJoin.ConnectedTable.GetFilterSqlParameterized(dbModel, dialect, parameters, "b");

            // Dispatch on join mode: a single-row link, a per-parent paged
            // collection, or a flat (non-paged) multi-row collection.
            if (tableJoin.QueryType == QueryType.Single)
                return BuildSingleJoinSql(wrap, main, relationParams, filter);

            if (tableJoin.ConnectedTable.IncludeResult)
                return BuildPagedCollectionSql(ctx, tableJoin, projection, fromClause, filter, main, relationParams, keepTotalCarriers);

            return BuildFlatCollectionSql(ctx, tableJoin, wrap, filter, main, relationParams);
        }

        /// <summary>
        /// Many-to-many FROM: bridge source -> junction -> target. src_id stays the
        /// source key (a.JoinId), so the collection is keyed and window-paged per
        /// source parent just like a multi-link.
        /// </summary>
        private static (string From, IReadOnlyList<SqlParameterInfo> Parameters) BuildBridgeFromClause(SqlBuildContext ctx, TableJoin tableJoin, JunctionBridge bridge, ParameterizedSql main, string connectedTableRef)
        {
            var dialect = ctx.Dialect;
            var ea = dialect.EscapeIdentifier("a");
            var eb = dialect.EscapeIdentifier("b");
            var ej = dialect.EscapeIdentifier("j");
            var srcOnClause = string.Join(" AND ", Enumerable.Range(0, tableJoin.FromColumns.Count)
                .Select(i => $"{ea}.{dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, tableJoin.FromColumns.Count))} = {ej}.{dialect.EscapeIdentifier(bridge.JunctionSourceColumn)}"));
            var tgtOnClause = $"{ej}.{dialect.EscapeIdentifier(bridge.JunctionTargetColumn)} = {eb}.{dialect.EscapeIdentifier(tableJoin.ConnectedColumn)}";

            // The junction's own row scope: a junction row the caller cannot see (soft-deleted,
            // another tenant's, outside a policy row scope) is no association, so the target
            // behind it is not in the collection. Its predicate joins the junction's ON clause;
            // a relationship-shaped scope contributes joins that reference the junction alias,
            // so they follow the junction join and precede the target's.
            var junctionJoins = "";
            IReadOnlyList<SqlParameterInfo> junctionParams = Array.Empty<SqlParameterInfo>();
            if (bridge.Filter is { } junctionFilter)
            {
                var parts = junctionFilter.RenderParts(ctx.Model, dialect, ctx.Parameters, "j");
                if (!string.IsNullOrWhiteSpace(parts.Where))
                    srcOnClause = $"{srcOnClause} AND ({parts.Where})";
                junctionJoins = parts.Joins ?? "";
                junctionParams = parts.Parameters;
            }

            var from = $"FROM ({main.Sql}) {ea}"
                + $" INNER JOIN {dialect.TableReference(bridge.JunctionSchema, bridge.JunctionTable)} {ej} ON {srcOnClause}"
                + junctionJoins
                + $" INNER JOIN {connectedTableRef} {eb} ON {tgtOnClause}";
            return (from, junctionParams);
        }

        /// <summary>Single-row link (forward FK / _single): no pagination, filter only.</summary>
        private static ParameterizedSql BuildSingleJoinSql(string wrap, ParameterizedSql main, IReadOnlyList<SqlParameterInfo> relationParams, ParameterizedSql filter)
            => new ParameterizedSql(wrap, main.Parameters.Concat(relationParams).ToList())
                .Append(filter);

        /// <summary>
        /// Per-parent paged collection: compute a window partitioned by the parent
        /// join-id columns so each parent gets its own row-number and total, then
        /// filter on the row number. This keeps parent A's limit from consuming
        /// parent B's rows — a flat global LIMIT cannot do that. Partition by the
        /// parent key columns as exposed by the inner `a` sub-query (JoinId /
        /// JoinId_&lt;i&gt;); order by the child sort columns against the `b` alias —
        /// both valid at the join level where the window is computed.
        /// </summary>
        private static ParameterizedSql BuildPagedCollectionSql(SqlBuildContext ctx, TableJoin tableJoin, string projection, string fromClause, ParameterizedSql filter, ParameterizedSql main, IReadOnlyList<SqlParameterInfo> relationParams, bool keepTotalCarriers)
        {
            var dialect = ctx.Dialect;
            var ea = dialect.EscapeIdentifier("a");
            var srcCount = tableJoin.FromColumns.Count;
            var partitionCols = Enumerable.Range(0, srcCount)
                .Select(i => $"{ea}.{dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, srcCount))}");
            // The primary-key tie-break makes each parent's window a total order, so
            // offset pages neither overlap nor skip rows (RenderPagedSortColumns).
            var windowOrder = RenderPagedSortColumns(ctx, tableJoin.ConnectedTable, "b");

            var pagedSql = dialect.ConnectedPaging(
                projection,
                fromClause + filter.Sql,
                partitionCols,
                windowOrder,
                PagedKeys.RowNumber,
                PagedKeys.Total,
                tableJoin.ConnectedTable.Offset,
                // The per-parent window resolves its default INSIDE the resolver, like
                // the root SELECT: ConnectedPaging's own null -> 100 default sits below
                // the ceiling and would hand each parent 100 children under a ceiling
                // of 5.
                ResolveRowWindow(ctx.Model, tableJoin.ConnectedTable.Limit),
                keepTotalCarriers);

            return new ParameterizedSql(pagedSql, main.Parameters.Concat(relationParams).Concat(filter.Parameters).ToList());
        }

        /// <summary>
        /// Non-paged multi-row join (explicit `_join_`, and non-IncludeResult
        /// collections). A LIMIT here is GLOBAL across every parent's joined rows,
        /// so a DEFAULT limit would silently drop matched rows once the combined
        /// child count crossed it (dialect.Pagination defaults null -> LIMIT 100).
        /// Per-parent windowing is reserved for the IncludeResult paged path (it
        /// needs __rn/__total columns the flat reader cannot consume). So apply only
        /// an EXPLICITLY requested limit/offset — documented as global — and
        /// otherwise emit NO limit (the -1 sentinel, capped by max-query-rows) so
        /// every parent keeps all its matched rows instead of being silently
        /// truncated at 100.
        /// </summary>
        private static ParameterizedSql BuildFlatCollectionSql(SqlBuildContext ctx, TableJoin tableJoin, string wrap, ParameterizedSql filter, ParameterizedSql main, IReadOnlyList<SqlParameterInfo> relationParams)
        {
            var dialect = ctx.Dialect;
            var window = ResolveRowWindow(ctx.Model, tableJoin.ConnectedTable.Limit ?? -1);
            var rows = new ParameterizedSql(wrap, main.Parameters.Concat(relationParams).ToList());
            if (window == 0)
                return rows.Append(EmptyWindowFilter);
            // Qualified with the connected table's alias: a bridge's junction table may
            // carry a same-named key column, and the key tie-break is added unrequested.
            var sortCols = RenderPagedSortColumns(ctx, tableJoin.ConnectedTable, "b");
            var pagination = dialect.Pagination(sortCols, tableJoin.ConnectedTable.Offset, window);

            return rows
                .Append(filter)
                .Append(pagination);
        }

        public static ParameterizedSql GetRestrictedSqlParameterized(IDbModel dbModel, ISqlDialect dialect, SqlParameterCollection parameters, QueryLink query)
        {
            if (query.Parent == null)
            {
                var filter = query.FromTable.GetFilterSqlParameterized(dbModel, dialect, parameters);
                var projection = query.Join.EmitJoinIdProjection(dialect);

                // Forward the parent table's pagination into the linked sub-query so the
                // joined rows stay aligned with the paged parent set. Page the parent rows
                // in an inner (non-DISTINCT) query ordered by the parent's sort, then
                // DISTINCT the join-id columns in an outer wrap.
                //
                // The effective page is resolved ONCE here, identically to the parent
                // SELECT: an unspecified limit is the default row window (NOT unbounded —
                // the parent SELECT is paged to that same window by the dialect, so a
                // bare SELECT DISTINCT would span all N parents and run every child
                // statement for rows the caller never receives; M9), and the clamped
                // window keeps an operator ceiling below the default binding on both
                // statements. `limit: 0` stays an empty-bounded window on both.
                //
                // The inner query must NOT be DISTINCT: `SELECT DISTINCT {join-ids} ...
                // ORDER BY {pk}` is rejected by SQL Server because the sort (pk) columns
                // aren't in the DISTINCT projection. A non-DISTINCT inner can ORDER BY any
                // column, and the outer wrap then de-duplicates the join-id set.
                // The inner window is the parent SELECT's own window (same ORDER BY,
                // offset and clamped limit, see PagedRowWindowSql), so the two land on
                // the same rows by construction.
                var inner = query.FromTable.PagedRowWindowSql(dbModel, dialect, parameters, projection, filter);

                var joinIdNames = string.Join(", ", Enumerable.Range(0, query.Join.FromColumns.Count)
                    .Select(i => dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, query.Join.FromColumns.Count))));

                return new ParameterizedSql(
                    $"SELECT DISTINCT {joinIdNames} FROM ({inner.Sql}) {dialect.EscapeIdentifier("p")}",
                    inner.Parameters);
            }

            // A join nested beneath a many-to-many collection stays refused. The old
            // stitch matched the parent m2m set's SOURCE-key JoinIds against TARGET
            // columns and silently produced wrong/empty rows. The windowed parent set
            // below goes through the junction, but nesting under m2m is a feature no test
            // covers end to end yet, so it fails loudly rather than ship unverified.
            if (query.Parent.Join.Bridge is not null)
                throw new BifrostExecutionError(
                    $"Nesting a join ('{query.Join.Name}') beneath a many-to-many collection " +
                    $"('{query.Parent.Join.Name}') is not supported: the child cannot be correlated " +
                    "through the junction table. Query the many-to-many collection without a further nested join.");

            // The parent level's restricted set is exactly the parent rows its own statement
            // returns: the parent join's filter AND its window (per-parent limit/offset for a
            // paged collection), not every child of the ancestor rows. Joining the bare
            // relationship here spanned every child of the paged roots (10k orders per
            // customer under an `orders(limit: 5)` page) and grew with each level.
            var baseSql = GetRestrictedSqlParameterized(dbModel, dialect, parameters, query.Parent);
            var parentRows = ConnectedRowsSql(
                new SqlBuildContext(dbModel, dialect, parameters), baseSql, query.Parent.Join,
                query.Join.EmitJoinIdProjection(dialect, "b"), keepTotalCarriers: false);
            var nestedJoinIdNames = string.Join(", ", Enumerable.Range(0, query.Join.FromColumns.Count)
                .Select(i => dialect.EscapeIdentifier(JoinKeyNames.JoinIdAt(i, query.Join.FromColumns.Count))));
            return new ParameterizedSql(
                $"SELECT DISTINCT {nestedJoinIdNames} FROM ({parentRows.Sql}) {dialect.EscapeIdentifier("r")}",
                parentRows.Parameters);
        }

        /// <summary>
        /// Builds a <see cref="TableJoin"/> from this node to a resolved
        /// <paramref name="connectedTable"/> link. Centralizes the shared shape of
        /// the single-link, multi-link, and many-to-many branches in
        /// <see cref="ConnectLinks"/>; each caller supplies its own source/destination
        /// column pair(s), <see cref="QueryType"/>, and (for many-to-many) the
        /// junction <paramref name="bridge"/>. Passing <c>null</c> column lists lets
        /// the single-column branches fall back to <see cref="TableJoin"/>'s singleton
        /// default over the scalar <paramref name="fromColumn"/>/<paramref name="connectedColumn"/>.
        /// </summary>
        private TableJoin BuildTableJoin(
            GqlObjectQuery connectedTable,
            string name,
            string connectedColumn,
            IReadOnlyList<string>? connectedColumns,
            string fromColumn,
            IReadOnlyList<string>? fromColumns,
            QueryType queryType,
            JunctionBridge? bridge = null)
        {
            return new TableJoin
            {
                Alias = connectedTable.Alias,
                Name = name,
                ConnectedTable = connectedTable,
                ConnectedColumn = connectedColumn,
                ConnectedColumns = connectedColumns!,
                FromTable = this,
                FromColumn = fromColumn,
                FromColumns = fromColumns!,
                QueryType = queryType,
                Bridge = bridge,
            };
        }

        /// <summary>
        /// Converts links to joins and connects them to the parent table
        /// </summary>
        /// <param name="dbModel"></param>
        /// <param name="basePath"></param>
        /// <exception cref="BifrostExecutionError"></exception>
        public void ConnectLinks(IDbModel dbModel, string basePath = "")
        {
            foreach (var link in Links)
            {
                // The real query path sets FieldName (normalized) via QueryField; links
                // constructed directly carry only GraphQlName. Fall back so both resolve.
                var fieldName = string.IsNullOrEmpty(link.FieldName) ? link.GraphQlName : link.FieldName;
                var resolved = TableLinkResolver.TryResolveLink(DbTable, fieldName);
                if (resolved.Kind == ResolvedLinkKind.Single)
                {
                    var singleLink = resolved.Link!;
                    link.DbTable = singleLink.ParentTable;
                    link.TableName = singleLink.ParentTable.DbName;
                    link.SchemaName = singleLink.ParentTable.TableSchema;
                    Joins.Add(BuildTableJoin(
                        link, fieldName,
                        connectedColumn: singleLink.ParentId.ColumnName,
                        connectedColumns: singleLink.ParentIds.Select(c => c.ColumnName).ToArray(),
                        fromColumn: singleLink.ChildId.ColumnName,
                        fromColumns: singleLink.ChildIds.Select(c => c.ColumnName).ToArray(),
                        queryType: QueryType.Single));
                    continue;
                }
                if (resolved.Kind == ResolvedLinkKind.Multi)
                {
                    var multiLink = resolved.Link!;
                    link.DbTable = multiLink.ChildTable;
                    link.TableName = multiLink.ChildTable.DbName;
                    link.SchemaName = multiLink.ChildTable.TableSchema;
                    var join = BuildTableJoin(
                        link, fieldName,
                        connectedColumn: multiLink.ChildId.ColumnName,
                        connectedColumns: multiLink.ChildIds.Select(c => c.ColumnName).ToArray(),
                        fromColumn: multiLink.ParentId.ColumnName,
                        fromColumns: multiLink.ParentIds.Select(c => c.ColumnName).ToArray(),
                        queryType: QueryType.Join);
                    // Polymorphic link: constrain the child node to its discriminator
                    // value (e.g. notes.entity_type = 'company'). Applying it to the
                    // child node's Filter means the existing filter machinery emits it
                    // against the child in every SQL path — both when the child is the
                    // connected table and when it is the parent of a deeper nested join —
                    // keeping each parent's collection isolated to its own rows.
                    if (multiLink.TypePredicate is { } predicate)
                    {
                        var constFilter = TableFilter.FromObject(
                            new Dictionary<string, object?>
                            {
                                [predicate.Column.GraphQlName] =
                                    new Dictionary<string, object?> { ["_eq"] = predicate.Value }
                            },
                            multiLink.ChildTable);
                        link.Filter = link.Filter == null
                            ? constFilter
                            : new TableFilter { FilterType = FilterType.And, And = { link.Filter, constFilter } };
                    }
                    Joins.Add(join);
                    continue;
                }
                if (resolved.Kind == ResolvedLinkKind.ManyToMany)
                {
                    var m2mLink = resolved.ManyToMany!;
                    TableLinkResolver.RequireSingleColumnKey(m2mLink, fieldName, "a many-to-many collection");
                    // Single source->target join that bridges through the junction
                    // table. Keying by the source key (src_id = source column) keeps
                    // the collection per-parent and lets the same window-paging the
                    // multi-link path uses partition by the source — a two-node
                    // junction->target chain would instead key by the target row
                    // and lose the source partition.
                    link.DbTable = m2mLink.TargetTable;
                    link.TableName = m2mLink.TargetTable.DbName;
                    link.SchemaName = m2mLink.TargetTable.TableSchema;
                    Joins.Add(BuildTableJoin(
                        link, fieldName,
                        connectedColumn: m2mLink.TargetColumn.ColumnName,
                        connectedColumns: null,
                        fromColumn: m2mLink.SourceColumn.ColumnName,
                        fromColumns: null,
                        queryType: QueryType.Join,
                        bridge: new JunctionBridge
                        {
                            JunctionTable = m2mLink.JunctionTable.DbName,
                            JunctionSchema = m2mLink.JunctionTable.TableSchema,
                            JunctionSourceColumn = m2mLink.JunctionSourceColumn.ColumnName,
                            JunctionTargetColumn = m2mLink.JunctionTargetColumn.ColumnName,
                            JunctionDbTable = m2mLink.JunctionTable,
                        }));
                    continue;
                }
                throw new BifrostExecutionError($"Unable to find join {link.GraphQlName} on table {TableName}");
            }
            foreach (var join in Joins)
            {
                // Propagate the full path to the connected table before recursing so
                // that nested join keys (TableJoin.JoinName = "{FromTable.Path}->{Name}")
                // include the complete ancestor chain. When GqlObjectQuery objects are
                // constructed directly (e.g. in tests) rather than via QueryField.ToSqlData
                // the Path is not pre-set on child nodes, so we set it here if the child
                // has not already received a path (ToSqlData sets it before calling ConnectLinks).
                if (string.IsNullOrEmpty(join.ConnectedTable.Path))
                    join.ConnectedTable.Path = join.JoinName;
                join.ConnectedTable.ConnectLinks(dbModel);
            }
        }

        public ParameterizedSql GetFilterSqlParameterized(IDbModel model, ISqlDialect dialect, SqlParameterCollection parameters, string? alias = null)
            => RenderFilterSql(model, dialect, parameters, alias, extraPredicate: null);

        /// <summary>
        /// The node's FROM-clause joins and WHERE: <see cref="Filter"/>, ANDed with
        /// <paramref name="extraPredicate"/> when one is given (each side parenthesized,
        /// so neither can rebind the other's OR).
        /// </summary>
        private ParameterizedSql RenderFilterSql(IDbModel model, ISqlDialect dialect, SqlParameterCollection parameters,
            string? alias, ParameterizedSql? extraPredicate)
        {
            var hasExtra = extraPredicate != null && !string.IsNullOrWhiteSpace(extraPredicate.Sql);
            if (Filter == null)
                return hasExtra
                    ? new ParameterizedSql(" WHERE " + extraPredicate!.Sql, extraPredicate.Parameters)
                    : ParameterizedSql.Empty;

            // Assemble join fragments and the WHERE predicate in clause order:
            // "{joins} WHERE {where}". A relationship filter contributes an INNER
            // JOIN (which must sit before WHERE); leaf/tenant/soft-delete filters
            // contribute the predicate. Callers append this immediately after the
            // FROM table reference, so the joins land in the FROM clause and the
            // predicate in a real WHERE — never the invalid "WHERE INNER JOIN".
            var parts = Filter.RenderParts(model, dialect, parameters, alias);
            var hasWhere = !string.IsNullOrWhiteSpace(parts.Where);
            var joins = parts.Joins ?? "";
            if (string.IsNullOrWhiteSpace(joins) && !hasWhere && !hasExtra) return ParameterizedSql.Empty;

            var where = (hasWhere, hasExtra) switch
            {
                (true, true) => $"({parts.Where}) AND ({extraPredicate!.Sql})",
                (true, false) => parts.Where,
                (false, true) => extraPredicate!.Sql,
                _ => null,
            };
            var sql = joins;
            if (where != null) sql += " WHERE " + where;
            if (!sql.StartsWith(" ")) sql = " " + sql;
            var allParameters = hasExtra ? parts.Parameters.Concat(extraPredicate!.Parameters).ToList() : parts.Parameters;
            return new ParameterizedSql(sql, allParameters);
        }

        /// <summary>
        /// This node's object-key suffix as SQL text (<see cref="ISqlDialect.ObjectKeyExpression"/>),
        /// over the key columns in declared order, each qualified with the table reference. Each
        /// segment carries the column's read projection (<see cref="ColumnReadProjection"/>, as
        /// <see cref="GqlObjectColumn"/> renders it), so a column the SELECT casts to text is keyed
        /// by that very text.
        /// </summary>
        private string ObjectKeySql(IDbModel dbModel, ISqlDialect dialect)
            => dialect.ObjectKeyExpression(ObjectKeySegmentColumn.For(
                DbTable, dialect.TableReference(SchemaName, TableName), dbModel, dialect, ObjectKeyRange?.KeyReadClrTypes));

        /// <summary>
        /// <see cref="ObjectKeyRange"/>'s bounds as a predicate on the key text, every bound a
        /// parameter. Null when the range has no bounds.
        /// </summary>
        private ParameterizedSql? ObjectKeyPredicate(IDbModel dbModel, ISqlDialect dialect, SqlParameterCollection parameters)
        {
            var range = ObjectKeyRange!;
            var bounds = new List<(string Op, string Value)>();
            if (range.After != null) bounds.Add((">", range.After));
            if (range.From != null) bounds.Add((">=", range.From));
            if (range.Before != null) bounds.Add(("<", range.Before));
            if (bounds.Count == 0)
                return null;

            var key = ObjectKeySql(dbModel, dialect);
            var bound = bounds.Select(b => (b.Op, Parameter: parameters.AddParameter(b.Value))).ToList();
            return new ParameterizedSql(
                string.Join(" AND ", bound.Select(b => $"{key} {b.Op} {b.Parameter.Name}")),
                bound.Select(b => b.Parameter).ToList());
        }

        /// <summary>
        /// Fails fast when <see cref="ObjectKeyRange"/> is combined with a shape whose own
        /// window or order it would silently replace.
        /// </summary>
        private void ValidateObjectKeyRange()
        {
            if (ObjectKeyRange == null)
                return;
            if (Sort.Count > 0 || Offset != null || Joins.Count > 0 || AggregateColumns.Count > 0 || IncludeResult)
                throw new InvalidOperationException(
                    $"An object-key window on '{TableName}' cannot be combined with sort, offset, joins, aggregates, or totals.");
            if (!DbTable.KeyColumns.Any())
                throw new InvalidOperationException(
                    $"An object-key window needs a primary key; '{TableName}' has none.");
        }

        public TableJoin? GetJoin(string? alias, string name)
        {
            // Scope to this level's DIRECT joins only. Searching the flattened
            // RecurseJoins (whole subtree) matched by name lets a join at a
            // different path with the same field name shadow the right one — the
            // "same table via two paths nulls the deeper one" bug. The reader
            // resolves level by level, so the correct join is always a direct
            // child of the current node.
            //
            // Match on the response key (alias, else name), the same key JoinName
            // carries: one link selected twice (`live: posts(...)`, `drafts: posts(...)`)
            // is two joins, and also matching by link name handed the second alias the
            // first join's rows.
            var responseKey = alias ?? name;
            return Joins.FirstOrDefault(j => (j.Alias ?? j.Name) == responseKey);
        }

        public GqlAggregateColumn? GetAggregate(string? alias, string name)
        {
            // FinalColumnGraphQlName is the response key (QueryField.GetUniqueName), so
            // match on that alone: `_agg(...)` beside `total: _agg(...)` are two columns,
            // and also matching by field name handed `total` the first one's value.
            var responseKey = alias ?? name;
            return AggregateColumns.FirstOrDefault(c => c.FinalColumnGraphQlName == responseKey);
        }

        public override string ToString()
        {
            return $"{TableName}";
        }
    }
}
