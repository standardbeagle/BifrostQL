using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// The pgwire simple-query translator: parses the SAFE SQL subset
    /// (<see cref="PgSqlSubsetParser"/>), validates every table/column against the
    /// endpoint's <see cref="IDbModel"/>, and builds a PROGRAMMATIC
    /// <see cref="GqlObjectQuery"/> — the caller's SQL text is never rebuilt or
    /// forwarded. Because the query runs through <see cref="IQueryIntentExecutor"/>,
    /// the security transformer pipeline (tenant isolation, soft-delete, policy row
    /// scope) is applied unconditionally: an adapter has no API to skip it. WHERE
    /// literals become bound SQL parameters (never string-concatenated), so an
    /// injection attempt in a literal is data, not SQL. This replaces the slice-2
    /// thin recognizer with no change to the protocol loop or result encoders.
    ///
    /// <para>Table names resolve against the caller's READABLE tables
    /// (<see cref="SchemaReadVisibility.ProjectTable"/>), the same set the catalog shows: a
    /// table the caller may not read answers "relation ... does not exist." exactly like a
    /// table that is not there, in FROM and in JOIN (invariant 9; the conformance kit pins
    /// it). No column of a denied table is ever resolved, so column guesses cannot probe it
    /// either. Relationship METADATA the caller never supplied is gated the same way: a
    /// rejection message built from a link's own FK/PK column names is describing schema,
    /// so join-edge resolution checks <see cref="SchemaReadVisibility"/> column visibility
    /// (see <see cref="ResolveJoin"/>) before any such message can be composed —
    /// <see cref="PgQueryError"/> forwards these messages verbatim (invariant 3).</para>
    /// </summary>
    internal sealed class PgSubsetQueryTranslator : IPgQueryTranslator
    {
        public Task<PgQueryPlan> TranslateAsync(
            IQueryIntentExecutor executor,
            PgSql sql,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
            => TranslateAsync(executor, sql, parameters: null, userContext, endpoint, cancellationToken);

        public async Task<PgQueryPlan> TranslateAsync(
            IQueryIntentExecutor executor,
            PgSql sql,
            IReadOnlyList<object?>? parameters,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var stmt = sql.Statement;
            var binding = new ParameterBinding(parameters);
            var model = await executor.GetModelAsync(endpoint, userContext);
            var fromTable = ResolveTable(model, stmt.From, userContext);

            // Resolve an optional single schema-relationship join into a forward
            // single-column FK link on the FROM table. A join that does not map to a
            // known single-link relationship is rejected — never guessed.
            var joinLink = stmt.Join is null ? null : ResolveJoin(model, fromTable, stmt, userContext);

            var scope = new QualifierScope(stmt.From, fromTable, stmt.Join, joinLink?.ConnectedTable, userContext);

            var query = new GqlObjectQuery
            {
                DbTable = fromTable,
                SchemaName = fromTable.TableSchema,
                TableName = fromTable.DbName,
                GraphQlName = fromTable.GraphQlName,
                Path = fromTable.GraphQlName,
            };

            var outputColumns = new List<PgResultColumn>();
            var joinNode = joinLink is null ? null : BuildJoinLink(query, joinLink);

            ProjectColumns(stmt, scope, query, joinNode, joinLink, outputColumns);

            if (stmt.Where is not null)
                query.Filter = TableFilter.FromObject(BuildFilter(stmt.Where, scope, binding, depth: 0), fromTable);

            if (joinLink is not null)
            {
                var matched = MatchedRowsOnly(joinLink, fromTable);
                query.Filter = query.Filter is null ? matched : TableFilter.CombineAnd(query.Filter, matched);
            }

            foreach (var term in stmt.OrderBy)
            {
                var col = ResolveRootColumn(term.Column, scope, "ORDER BY");
                query.Sort.Add($"{col.GraphQlName}{(term.Descending ? "_desc" : "_asc")}");
            }

            // SQL without LIMIT means every row, so the probe asks for the ceiling; an
            // explicit LIMIT n asks for n. Either way the query carries the probe's Fetch
            // (one past the page), so the executed rows tell a complete answer from one the
            // max-query-rows ceiling cut short (PgQueryPlan.BoundRows).
            var rowWindow = RowProbeWindow.For(model, stmt.Limit ?? -1);
            query.Limit = rowWindow.Fetch;
            query.Offset = stmt.Offset;

            return new PgQueryPlan
            {
                Intent = new QueryIntent { Query = query, UserContext = userContext, Endpoint = endpoint },
                Columns = outputColumns,
                RowWindow = rowWindow,
                ParameterCount = stmt.ParameterCount,
            };
        }

        /// <summary>
        /// Resolves <c>$N</c> placeholders to bound values. In describe mode
        /// (<c>parameters</c> is null) every placeholder resolves to null — the filter is a
        /// throwaway used only to discover output columns. In bind mode a placeholder whose
        /// ordinal exceeds the supplied count is a mismatch and is rejected, so a hostile
        /// query can never read past the caller's bound parameter array.
        /// </summary>
        private sealed class ParameterBinding
        {
            private readonly IReadOnlyList<object?>? _parameters;
            public ParameterBinding(IReadOnlyList<object?>? parameters) => _parameters = parameters;

            public object? Resolve(PgBoundParameter marker)
            {
                if (_parameters is null) return null; // describe mode: columns don't depend on values
                if (marker.Ordinal > _parameters.Count)
                    throw Reject($"bind message supplies {_parameters.Count} parameter(s) but the statement references ${marker.Ordinal}.");
                return _parameters[marker.Ordinal - 1];
            }

            /// <summary>Resolves a value that may be a placeholder marker or a plain literal.</summary>
            public object? Value(object? literalOrMarker)
                => literalOrMarker is PgBoundParameter marker ? Resolve(marker) : literalOrMarker;
        }

        // ---- projection ------------------------------------------------------

        private static void ProjectColumns(
            PgSelectStatement stmt, QualifierScope scope, GqlObjectQuery query,
            GqlObjectQuery? joinNode, JoinResolution? joinLink, List<PgResultColumn> output)
        {
            if (stmt.IsSelectStar)
            {
                // '*' expands to the READABLE columns only — the same projection the catalog
                // lists. Expanding the raw column list put read-denied columns in the request,
                // so the pipeline refused the whole statement with 42501 and '*' became an
                // oracle for "this table has a column you may not see" (invariant 9: naming a
                // column and reaching it by wildcard resolve through one projection).
                foreach (var c in scope.FromColumns.OrderBy(c => c.OrdinalPosition))
                {
                    query.ScalarColumns.Add(new GqlObjectColumn(c.DbName));
                    output.Add(new PgResultColumn(c.DbName, c.DataType));
                }
                // A join's columns are only surfaced for '*' when the join was written,
                // qualified so they never collide with the base columns.
                if (joinNode is not null && joinLink is not null)
                    foreach (var c in scope.JoinColumns.OrderBy(c => c.OrdinalPosition))
                        AddJoinColumn(joinNode, joinLink, c, output);
                return;
            }

            foreach (var reference in stmt.Columns)
            {
                var (table, column, isJoin) = scope.Resolve(reference, "SELECT");
                if (isJoin)
                {
                    if (joinNode is null || joinLink is null)
                        throw Reject($"column reference '{reference.Qualifier}.{reference.Name}' has no matching FROM/JOIN table.");
                    AddJoinColumn(joinNode, joinLink, column, output);
                }
                else
                {
                    query.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
                    output.Add(new PgResultColumn(column.DbName, column.DataType));
                }
            }
        }

        /// <summary>
        /// Adds a joined column to the link's projection and to the pg output under a
        /// table-qualified key (<c>&lt;joinTable&gt;.&lt;col&gt;</c>). The Core intent
        /// flatten emits joined single-link columns under this exact key, so the
        /// RowDescription/DataRow projection finds them; qualification keeps them from
        /// colliding with a base column of the same name.
        /// </summary>
        private static void AddJoinColumn(GqlObjectQuery joinNode, JoinResolution joinLink, ColumnDto column, List<PgResultColumn> output)
        {
            if (joinNode.ScalarColumns.All(c => !string.Equals(c.GraphQlDbName, column.DbName, StringComparison.OrdinalIgnoreCase)))
                joinNode.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
            var key = $"{joinLink.ConnectedTable.DbName}.{column.DbName}";
            if (output.All(o => o.Name != key))
                output.Add(new PgResultColumn(key, column.DataType));
        }

        private static GqlObjectQuery BuildJoinLink(GqlObjectQuery root, JoinResolution join)
        {
            var link = new GqlObjectQuery
            {
                DbTable = join.ConnectedTable,
                SchemaName = join.ConnectedTable.TableSchema,
                TableName = join.ConnectedTable.DbName,
                GraphQlName = join.LinkFieldName,
                FieldName = join.LinkFieldName,
            };
            root.Links.Add(link);
            return link;
        }

        /// <summary>
        /// What makes the join an INNER one: only FROM rows whose joined row exists and is visible
        /// to the caller. A link alone reads as an outer join, with NULLs beside an unmatched row.
        /// Written as a filter through the relationship, so the pipeline adds the joined table's own
        /// row filters to it (<see cref="TableFilter.TraversedTableFilter"/>), and the database drops
        /// the rows before LIMIT, OFFSET and the row ceiling count them.
        /// </summary>
        private static TableFilter MatchedRowsOnly(JoinResolution join, IDbTable fromTable) =>
            TableFilter.FromObject(
                new Dictionary<string, object?>
                {
                    [join.LinkFieldName] = new Dictionary<string, object?>
                    {
                        [join.ParentKey.GraphQlName] = new Dictionary<string, object?> { [FilterOperators.Null] = false },
                    },
                },
                fromTable);

        // ---- join resolution -------------------------------------------------

        private sealed record JoinResolution(IDbTable ConnectedTable, string LinkFieldName, ColumnDto ParentKey);

        /// <summary>
        /// Resolves a written JOIN to a forward single-column FK single-link on the
        /// FROM table. The join target must be the parent ("one") side of an existing
        /// single-link, the FK must be single-column, and the ON equality must name
        /// exactly that link's child FK and parent key columns. Anything else — a
        /// one-to-many/collection direction, a composite FK, an unrelated table, or an
        /// ON clause that doesn't match the relationship — is rejected honestly rather
        /// than guessed.
        ///
        /// <para>A link whose end tables or FK/PK columns are not all readable by the
        /// caller is treated as ABSENT — the same edge rule every introspection surface
        /// applies (<see cref="SchemaReadVisibility.IsLinkVisible"/>). The rejection
        /// messages below go onto the wire verbatim (<see cref="PgQueryError"/>), and
        /// the ON-mismatch one names the link's own FK/PK columns — identifiers the
        /// caller never supplied. Gating candidacy first means that message can only
        /// ever name columns the caller may already read; a hidden edge rejects as
        /// "no schema relationship connects", disclosing nothing the emulated catalog
        /// would not (invariant 3).</para>
        /// </summary>
        private static JoinResolution ResolveJoin(
            IDbModel model, IDbTable fromTable, PgSelectStatement stmt,
            IDictionary<string, object?> userContext)
        {
            var joinRef = stmt.Join!.Table;
            // Both tables resolve only when readable, so both projections exist; a link whose
            // key columns are hidden is treated as absent (column-level edge gate).
            var target = ResolveTable(model, joinRef, userContext);
            var fromVisible = SchemaReadVisibility.ProjectTable(fromTable, userContext)!;
            var targetVisible = SchemaReadVisibility.ProjectTable(target, userContext)!;

            bool ForwardLinkVisible(TableLinkDto link) =>
                fromVisible.HasColumns(link.ChildIds) && targetVisible.HasColumns(link.ParentIds);

            bool CollectionLinkVisible(TableLinkDto link) =>
                targetVisible.HasColumns(link.ChildIds) && fromVisible.HasColumns(link.ParentIds);

            var candidates = fromTable.SingleLinks
                .Where(kv => IsSameTable(kv.Value.ParentTable, target) && ForwardLinkVisible(kv.Value))
                .ToList();

            if (candidates.Count == 0)
            {
                var isCollection = fromTable.MultiLinks.Values.Any(l =>
                    IsSameTable(l.ChildTable, target) && CollectionLinkVisible(l));
                throw RejectFeature(isCollection
                    ? $"JOIN to '{target.DbName}' is a one-to-many relationship; only forward (many-to-one) single-column FK joins are supported."
                    : $"no schema relationship connects '{fromTable.DbName}' to '{target.DbName}'.");
            }
            if (candidates.Count > 1)
                throw RejectFeature($"JOIN between '{fromTable.DbName}' and '{target.DbName}' is ambiguous (multiple relationships).");

            var (fieldName, link) = (candidates[0].Key, candidates[0].Value);
            if (link.IsComposite)
                throw RejectFeature($"JOIN to '{target.DbName}' uses a composite foreign key, which is not supported.");

            ValidateOnClause(stmt, fromTable, target, link);
            return new JoinResolution(target, fieldName, link.ParentId);
        }

        /// <summary>
        /// Table identity is the schema AND the name (AGENTS.md "Table identity is IDbTable"). A bare
        /// name match let a JOIN naming <c>dbo.users</c> ride a link to <c>archive.users</c>: the edge
        /// gate checked dbo.users' columns while the plan read archive.users.
        /// </summary>
        private static bool IsSameTable(IDbTable left, IDbTable right) =>
            ReferenceEquals(left, right)
            || (string.Equals(left.TableSchema, right.TableSchema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.DbName, right.DbName, StringComparison.OrdinalIgnoreCase));

        /// <summary>Confirms the ON equality names the link's FK (child) and key (parent) columns.</summary>
        private static void ValidateOnClause(PgSelectStatement stmt, IDbTable fromTable, IDbTable target, TableLinkDto link)
        {
            var (childRef, parentRef) = MatchSides(stmt, fromTable, target);
            if (!ColumnMatches(childRef, link.ChildId) || !ColumnMatches(parentRef, link.ParentId))
                throw RejectFeature(
                    $"JOIN ON does not match the '{fromTable.DbName}'→'{target.DbName}' relationship " +
                    $"({link.ChildId.ColumnName} = {link.ParentId.ColumnName}).");
        }

        private static (PgColumnRef Child, PgColumnRef Parent) MatchSides(PgSelectStatement stmt, IDbTable fromTable, IDbTable target)
        {
            var join = stmt.Join!;
            // Either side of `=` may name the FROM or the JOIN table, by table name or alias.
            bool LeftIsFrom() => IsQualifierFor(join.Left.Qualifier, stmt.From, fromTable);
            bool RightIsTarget() => IsQualifierFor(join.Right.Qualifier, join.Table, target);
            bool RightIsFrom() => IsQualifierFor(join.Right.Qualifier, stmt.From, fromTable);
            bool LeftIsTarget() => IsQualifierFor(join.Left.Qualifier, join.Table, target);

            if (LeftIsFrom() && RightIsTarget()) return (join.Left, join.Right);
            if (RightIsFrom() && LeftIsTarget()) return (join.Right, join.Left);
            throw RejectFeature("JOIN ON must relate the FROM table to the joined table by their key columns.");
        }

        private static bool IsQualifierFor(string? qualifier, PgTableRef reference, IDbTable table) =>
            qualifier is null
            || string.Equals(qualifier, reference.Alias, StringComparison.OrdinalIgnoreCase)
            || string.Equals(qualifier, table.DbName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(qualifier, table.GraphQlName, StringComparison.OrdinalIgnoreCase);

        private static bool ColumnMatches(PgColumnRef reference, ColumnDto column) =>
            string.Equals(reference.Name, column.DbName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(reference.Name, column.GraphQlName, StringComparison.OrdinalIgnoreCase);

        // ---- WHERE → filter dictionary --------------------------------------

        /// <summary>
        /// Walks the parsed WHERE tree into the filter dictionary. The tree is produced only by
        /// <see cref="PgSqlSubsetParser"/>, which caps nesting at
        /// <see cref="PgSqlSubsetParser.MaxExpressionDepth"/> — but a walker that RELIES on its
        /// producer's cap is one refactor away from being the unguarded one. It carries its own
        /// counter so a tree that parsed within the cap can never blow the stack on translation
        /// (protocol-adapter-security invariant 6).
        /// </summary>
        private static Dictionary<string, object?> BuildFilter(
            PgBoolExpr expr, QualifierScope scope, ParameterBinding binding, int depth)
        {
            if (depth >= PgSqlSubsetParser.MaxExpressionDepth)
                throw Reject($"expression nesting exceeds the maximum depth of {PgSqlSubsetParser.MaxExpressionDepth}.");

            switch (expr)
            {
                case PgBoolCombine combine:
                    var key = combine.IsAnd ? "and" : "or";
                    return new Dictionary<string, object?>
                    {
                        [key] = combine.Terms.Select(t => (object?)BuildFilter(t, scope, binding, depth + 1)).ToList(),
                    };
                case PgPredicate predicate:
                    return BuildLeaf(predicate, scope, binding);
                default:
                    throw Reject("unsupported WHERE expression.");
            }
        }

        private static Dictionary<string, object?> BuildLeaf(PgPredicate predicate, QualifierScope scope, ParameterBinding binding)
        {
            var column = ResolveRootColumn(predicate.Column, scope, "WHERE");
            var opMap = predicate.Op switch
            {
                PgCompareOp.Eq => (FilterOperators.Eq, binding.Value(predicate.Value)),
                PgCompareOp.Neq => (FilterOperators.Neq, binding.Value(predicate.Value)),
                PgCompareOp.Lt => (FilterOperators.Lt, binding.Value(predicate.Value)),
                PgCompareOp.Lte => (FilterOperators.Lte, binding.Value(predicate.Value)),
                PgCompareOp.Gt => (FilterOperators.Gt, binding.Value(predicate.Value)),
                PgCompareOp.Gte => (FilterOperators.Gte, binding.Value(predicate.Value)),
                PgCompareOp.Like => (FilterOperators.Like, binding.Value(predicate.Value)),
                PgCompareOp.In => (FilterOperators.In, (object?)predicate.Values!.Select(binding.Value).ToList()),
                PgCompareOp.Between => (FilterOperators.Between, (object?)predicate.Values!.Select(binding.Value).ToList()),
                PgCompareOp.IsNull => (FilterOperators.Null, (object?)true),
                PgCompareOp.IsNotNull => (FilterOperators.Null, (object?)false),
                _ => throw Reject("unsupported comparison operator."),
            };
            return new Dictionary<string, object?>
            {
                [column.GraphQlName] = new Dictionary<string, object?> { [opMap.Item1] = opMap.Item2 },
            };
        }

        // ---- shared resolution ----------------------------------------------

        private static ColumnDto ResolveRootColumn(PgColumnRef reference, QualifierScope scope, string clause)
        {
            var (_, column, isJoin) = scope.Resolve(reference, clause);
            if (isJoin)
                throw RejectFeature($"{clause} on joined-table columns is not supported; reference only the FROM table.");
            return column;
        }

        /// <summary>
        /// Resolves a FROM/JOIN table reference. A written schema qualifier is honored
        /// (the parser captures it; ignoring it bound <c>sales.items</c> to whatever
        /// table matched the bare name first). A BARE name defined in more than one
        /// schema is rejected rather than guessed — the silent first-pick would run the
        /// statement under the wrong table's policy/tenant scope, the same rule as
        /// <c>DbModel.GetTableFromDbName</c>. Only tables the caller may read are candidates,
        /// so a denied table is "does not exist", and it never makes a readable name ambiguous.
        /// </summary>
        private static IDbTable ResolveTable(IDbModel model, PgTableRef reference, IDictionary<string, object?> userContext)
        {
            var name = reference.Name;
            IDbTable? found = null;
            foreach (var table in model.Tables)
            {
                if (!string.Equals(table.DbName, name, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(table.GraphQlName, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (reference.Schema is not null
                    && !string.Equals(table.TableSchema, reference.Schema, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (SchemaReadVisibility.ProjectTable(table, userContext) is null)
                    continue;
                if (found is not null)
                    throw Reject($"relation \"{name}\" is ambiguous: qualify it with its schema (e.g. schema.{name}).");
                found = table;
            }
            if (found is null)
                throw Reject(reference.Schema is null
                    ? $"relation \"{name}\" does not exist."
                    : $"relation \"{reference.Schema}.{name}\" does not exist.");
            return found;
        }

        private static PgQueryTranslationException Reject(string detail) =>
            new($"pgwire: {detail}");

        private static PgQueryTranslationException RejectFeature(string detail) =>
            new($"pgwire: {detail}", PgWireProtocol.SqlStateFeatureNotSupported);

        /// <summary>
        /// Binds column qualifiers (table name or alias) to the FROM and optional
        /// JOIN tables and resolves a <see cref="PgColumnRef"/> to a concrete
        /// <see cref="ColumnDto"/>, flagging whether it belongs to the joined table.
        /// </summary>
        private sealed class QualifierScope
        {
            private readonly PgTableRef _fromRef;
            private readonly PgTableRef? _joinRef;
            private readonly IDbTable? _joinTable;
            private readonly VisibleTable _fromVisible;
            private readonly VisibleTable? _joinVisible;

            public IDbTable FromTable { get; }

            /// <summary>The FROM table's columns this caller may read.</summary>
            public IReadOnlyList<ColumnDto> FromColumns => _fromVisible.Columns;

            /// <summary>The joined table's columns this caller may read (empty without a join).</summary>
            public IReadOnlyList<ColumnDto> JoinColumns => _joinVisible?.Columns ?? Array.Empty<ColumnDto>();

            public QualifierScope(
                PgTableRef fromRef, IDbTable fromTable, PgJoinClause? join, IDbTable? joinTable,
                IDictionary<string, object?> userContext)
            {
                _fromRef = fromRef;
                FromTable = fromTable;
                _joinRef = join?.Table;
                _joinTable = joinTable;
                // Both tables only resolve when readable (ResolveTable), so both projections exist.
                // Every column reference resolves through them: a read-denied column answers
                // exactly like one that is not there — 42703, never the 42501 the pipeline's
                // denial would give, which confirmed the hidden column exists (invariant 9).
                _fromVisible = SchemaReadVisibility.ProjectTable(fromTable, userContext)!;
                _joinVisible = joinTable is null ? null : SchemaReadVisibility.ProjectTable(joinTable, userContext)!;
            }

            public (IDbTable Table, ColumnDto Column, bool IsJoin) Resolve(PgColumnRef reference, string clause)
            {
                var q = reference.Qualifier;
                if (q is null)
                {
                    if (TryColumn(_fromVisible, reference.Name, out var fromCol))
                        return (FromTable, fromCol, false);
                    if (_joinTable is not null && TryColumn(_joinVisible!, reference.Name, out var joinCol))
                        return (_joinTable, joinCol, true);
                    throw RejectColumn($"column \"{reference.Name}\" does not exist ({clause}).");
                }

                if (Matches(q, _fromRef, FromTable))
                    return (FromTable, RequireColumn(_fromVisible, reference.Name, clause), false);
                if (_joinTable is not null && _joinRef is not null && Matches(q, _joinRef, _joinTable))
                    return (_joinTable, RequireColumn(_joinVisible!, reference.Name, clause), true);

                throw Reject($"unknown table qualifier \"{q}\" ({clause}).");
            }

            private static bool Matches(string qualifier, PgTableRef reference, IDbTable table) =>
                string.Equals(qualifier, reference.Alias, StringComparison.OrdinalIgnoreCase)
                || string.Equals(qualifier, table.DbName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(qualifier, table.GraphQlName, StringComparison.OrdinalIgnoreCase);

            private static ColumnDto RequireColumn(VisibleTable table, string name, string clause)
            {
                if (TryColumn(table, name, out var col)) return col;
                throw RejectColumn($"column \"{name}\" does not exist on relation \"{table.Table.DbName}\" ({clause}).");
            }

            private static bool TryColumn(VisibleTable table, string name, out ColumnDto column)
            {
                column = table.Columns.FirstOrDefault(c =>
                    string.Equals(c.DbName, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.GraphQlName, name, StringComparison.OrdinalIgnoreCase))!;
                return column is not null;
            }

            private static PgQueryTranslationException RejectColumn(string detail) =>
                new($"pgwire: {detail}", PgWireProtocol.SqlStateUndefinedColumn);
        }
    }
}
