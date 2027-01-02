using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.QueryModel
{
    public enum FilterType
    {
        And,
        Or,
        Relation,
        Join,
        /// <summary>
        /// The table-scoped <c>_search</c> full-text operator. Unlike every other node
        /// (which targets a single column), a Search node carries the raw query string in
        /// <see cref="TableFilter.Value"/> and lowers to the dialect's full-text predicate
        /// over the table's validated searchable columns (see <c>FtsConfig</c>).
        /// </summary>
        Search
    }
    public sealed class TableFilter
    {
        internal TableFilter() { }
        public IDbTable? Table { get; init; }
        public string? TableName => Table?.DbName;
        public string ColumnName { get; init; } = null!;
        public string RelationName { get; set; } = null!;
        public object? Value { get; set; }
        public FilterType FilterType { get; init; }
        public TableFilter? Next { get; set; }

        /// <summary>
        /// True on filter nodes the SERVER injected (the blind-index equality
        /// rewrite). Guard collection skips these leaves: the caller never named
        /// the column, and the guards instead bind to the ORIGINAL column the
        /// rewrite recorded — a client-authored reference to the same column is
        /// a distinct, unmarked node and is still guarded.
        /// </summary>
        internal bool ServerDerived { get; init; }
        public List<TableFilter> And { get; init; } = new();
        public List<TableFilter> Or { get; init; } = new();

        /// <summary>
        /// When this node is a relationship TRAVERSAL (<see cref="ColumnName"/> names a
        /// <see cref="IDbTable.SingleLinks"/> entry rather than a column), this carries
        /// the TRAVERSED PARENT table's own transformer-derived row filter — tenant
        /// scoping, soft-delete, policy — ANDed into the sub-query the traversal renders.
        ///
        /// Without it the sub-query was <c>SELECT DISTINCT id AS joinid FROM parent WHERE
        /// &lt;caller predicate&gt;</c> over the WHOLE parent table, so a caller matched
        /// child rows through parent rows it could not see. The parent's existence and
        /// field values then leak through the child result set: probing
        /// <c>comments(filter: { posts: { title: {_eq: …} } })</c> reads another tenant's
        /// (or a soft-deleted) post title one guess at a time. The column guards already
        /// recurse into these sub-filters and assert each column against ITS OWN table's
        /// policy; this is the row-filter half of the same traversal.
        ///
        /// Populated by <c>QueryTransformerService</c> (the only component holding the
        /// user context and transformer set) at the same time it computes the node
        /// query's own filter, and consumed by <see cref="BuildSqlParameterized"/>. Null
        /// when no transformer applies to the traversed table.
        ///
        /// OWNERSHIP — the scope for a hop lives on the node whose
        /// <see cref="ColumnName"/> NAMES that hop's link, never on the nested node the
        /// hop leads to. In <c>{ posts: { authors: { name: … } } }</c> the <c>posts</c>
        /// node holds the posts table's scope and the <c>authors</c> node holds the
        /// authors table's; the leaf <c>name</c> predicate holds none.
        /// <c>ScopeFilterTraversals</c> assigns while walking <c>filter -&gt; filter.Next</c>,
        /// and <see cref="BuildSqlParameterized"/> ENFORCES the same reading rather than
        /// trusting it: it takes the naming node as its ONLY filter argument, reads that
        /// node's scope, and derives the nested node itself. A caller therefore cannot
        /// hand it the nested node's scope, so the off-by-one hop that silently dropped a
        /// traversed table's tenant/soft-delete/policy filter (finding C1) is no longer
        /// expressible.
        /// </summary>
        internal TableFilter? TraversedTableFilter { get; set; }

        /// <summary>
        /// True when this node is a LEAF column predicate — <c>column: { _op: value }</c>,
        /// whose <see cref="Next"/> is the terminal <see cref="FilterType.Relation"/>
        /// operator node. False for an AND/OR wrapper (<see cref="Next"/> is null) and
        /// for a relationship traversal, whose <see cref="Next"/> is a nested column or
        /// an implicit/explicit AND/OR wrapper.
        ///
        /// This is the SINGLE notion of "leaf predicate vs relationship traversal",
        /// shared by the SQL renderer (<see cref="RenderParts(SqlBuildContext, string?, JoinAliasAllocator, bool)"/>)
        /// and by the column read/filter-guard collector
        /// (<c>QueryTransformerService.CollectFilterColumns</c>). They previously
        /// disagreed: the collector keyed on <c>Next.Next == null</c>, which is true for
        /// the AND wrapper that sibling relationship predicates produce
        /// (<c>customer: { ssn: {_eq}, active: {_eq} }</c>), so the collector treated the
        /// relationship NAME as a column, resolved it to null, and never recursed — while
        /// the renderer emitted the <c>ssn</c> predicate for real. A caller denied read on
        /// <c>ssn</c> (or holding only an encrypted-column projection of it) could then
        /// filter on it and read the value back out of which rows matched. Keeping one
        /// predicate for both callers is what makes the guarded column set and the emitted
        /// SQL structurally unable to diverge again.
        /// </summary>
        internal bool IsLeafColumnPredicate => Next is { FilterType: FilterType.Relation };

        /// <summary>
        /// ANDs two filters into one node — the single combinator behind every "narrow,
        /// never replace" composition: the mutation transformer chain folding successive
        /// <c>AdditionalFilter</c>s, the query transformer service, the query field's
        /// filter+<c>_primaryKey</c> merge, and the filtered-update pipeline ANDing the
        /// caller's WHERE onto the transformers' row scope.
        /// </summary>
        /// <summary>
        /// A predicate the mutation path renders itself (the write-scope check, whose membership
        /// subquery no column/operator node can express, and the self-deny rule's
        /// <c>(col IS NULL OR col &lt;&gt; @uid)</c>). It renders through
        /// <see cref="RenderForMutation"/>, or an unaliased single-table filtered update, with the
        /// statement's own parameter collection, so its values are bound parameters like every
        /// other node's. Engine-built only.
        /// </summary>
        internal static TableFilter MutationPredicate(Func<ISqlDialect, SqlParameterCollection, ParameterizedSql> render) =>
            new()
            {
                FilterType = FilterType.And,
                MutationRenderer = render ?? throw new ArgumentNullException(nameof(render)),
            };

        /// <summary>Set only by <see cref="MutationPredicate"/>.</summary>
        internal Func<ISqlDialect, SqlParameterCollection, ParameterizedSql>? MutationRenderer { get; private init; }

        /// <summary>
        /// A predicate on one column of <paramref name="table"/> that no operator node expresses. It
        /// renders with the query's own parameters and the column's qualified reference, in a read
        /// only. Engine-built only.
        /// </summary>
        internal static TableFilter ReadPredicate(
            IDbTable table, string column, Func<ISqlDialect, SqlParameterCollection, string, ParameterizedSql> render) =>
            new()
            {
                FilterType = FilterType.And,
                Table = table,
                ColumnName = column,
                ServerDerived = true,
                ReadRenderer = render ?? throw new ArgumentNullException(nameof(render)),
            };

        /// <summary>Set only by <see cref="ReadPredicate"/>.</summary>
        internal Func<ISqlDialect, SqlParameterCollection, string, ParameterizedSql>? ReadRenderer { get; private init; }

        public static TableFilter CombineAnd(TableFilter first, TableFilter second) =>
            new()
            {
                And = new List<TableFilter> { first, second },
                FilterType = FilterType.And,
            };

        public static TableFilter FromPrimaryKey(IEnumerable<object?> values, IEnumerable<ColumnDto> keyColumns, IDbTable table)
        {
            var tableName = table.DbName;
            var keyColumnList = keyColumns.ToList();
            var valueList = values.ToList();

            if (keyColumnList.Count == 0)
                throw new BifrostExecutionError($"Table '{tableName}' has no primary key columns.");

            if (valueList.Count != keyColumnList.Count)
                throw new BifrostExecutionError(
                    $"_primaryKey for '{tableName}' expects {keyColumnList.Count} value(s) " +
                    $"({string.Join(", ", keyColumnList.Select(c => c.GraphQlName))}) but received {valueList.Count}.");

            if (keyColumnList.Count == 1)
            {
                return FromObject(new Dictionary<string, object?>
                {
                    { keyColumnList[0].GraphQlName, new Dictionary<string, object?> { { "_eq", valueList[0] } } }
                }, table);
            }

            var andFilters = keyColumnList.Zip(valueList, (col, val) =>
                (object?)new Dictionary<string, object?>
                {
                    { col.GraphQlName, new Dictionary<string, object?> { { "_eq", val } } }
                }).ToList();

            return FromObject(new Dictionary<string, object?> { { "and", andFilters } }, table);
        }

        public static TableFilter FromObject(object? value, IDbTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            var tableName = table.DbName;
            var dictValue = value as Dictionary<string, object?> ?? throw new BifrostExecutionError($"Error filtering {tableName}, null filter value");

            var filter = StackFilters(dictValue, table);
            // A lone table-scoped _search node has no And/Or/Next but is still a valid
            // filter (it lowers to the dialect full-text predicate), so it is exempt from
            // the empty-shape guard.
            if (filter.And.Count == 0 && filter.Or.Count == 0 && filter.Next == null
                && filter.FilterType != FilterType.Search)
                // BifrostExecutionError like every sibling throw in this parse path: this is a
                // CLIENT-shape fault (e.g. `and: []`), and only that type's text is forwarded to
                // the GraphQL error. As a bare ArgumentException it fell through resolvers'
                // catches into the engine's generic unexpected-error path.
                throw new BifrostExecutionError($"Error filtering {tableName}, invalid filter object");
            return filter;
        }

        private static TableFilter StackFilters(IDictionary<string, object?> filter, IDbTable? table)
        {
            var tableName = table?.DbName;
            if (!filter.Any()) throw new BifrostExecutionError($"Filter on {tableName} has no properties");

            // Sibling keys form an implicit AND: `{ status: {_eq:...}, owner_id: {_eq:...} }`
            // must constrain on BOTH columns. Previously only `filter.FirstOrDefault()`
            // was taken and every remaining key was silently dropped, producing an
            // over-broad WHERE clause (a security/correctness hazard). Wrap each entry
            // in an AND so no sibling is lost.
            if (filter.Count > 1)
            {
                return new TableFilter
                {
                    And = filter.Select(kv => StackSingle(kv, table)).ToList(),
                    FilterType = FilterType.And,
                };
            }

            return StackSingle(filter.First(), table);
        }

        private static TableFilter StackSingle(KeyValuePair<string, object?> kv, IDbTable? table)
        {
            var tableName = table?.DbName;
            if (string.IsNullOrWhiteSpace(kv.Key)) throw new BifrostExecutionError($"Filter on {tableName} has empty property name");
            return kv switch
            {
                // The table-scoped full-text operator. Its value is the raw query STRING
                // (not a nested `{ _op: value }` object like a column predicate), so it is
                // captured verbatim here and lowered to the dialect's full-text predicate
                // over the table's searchable columns at render time.
                { Key: FilterOperators.Search } => new TableFilter
                {
                    FilterType = FilterType.Search,
                    Table = table,
                    RelationName = FilterOperators.Search,
                    Value = kv.Value,
                },
                { Key: "and" } => new TableFilter
                {
                    And = ((IEnumerable<object>)kv.Value!).Select(v => StackFilters((IDictionary<string, object?>)v, table)).ToList(),
                    FilterType = FilterType.And,
                },
                { Key: "or" } => new TableFilter
                {
                    Or = ((IEnumerable<object>)kv.Value!).Select(v => StackFilters((IDictionary<string, object?>)v, table)).ToList(),
                    FilterType = FilterType.Or,
                },
                // Several operators on one column, `day: { _gte: a, _lte: b }`: each is its own
                // leaf predicate on that column, ANDed. Stacked as one nested object they formed an
                // AND wrapper under the column, which the renderer reads as a relationship sub-filter
                // ("unknown single-link relationship 'day'"; harvest m1b's week read, 2026-11-22).
                { Value: IDictionary<string, object?> ops } when ops.Count > 1 && ops.Keys.All(FilterOperators.IsColumnOperator) => new TableFilter
                {
                    And = ops.Select(op => new TableFilter
                    {
                        ColumnName = kv.Key!,
                        Next = new TableFilter { RelationName = op.Key, Value = op.Value, FilterType = FilterType.Relation },
                        Table = table,
                        FilterType = FilterType.Join,
                    }).ToList(),
                    FilterType = FilterType.And,
                },
                { Value: IDictionary<string, object?> val } => new TableFilter
                {
                    ColumnName = kv.Key!,
                    Next = StackFilters(val, null),
                    Table = table,
                    FilterType = FilterType.Join,
                },
                { Value: null, Key: null } => throw new BifrostExecutionError($"Filter on {tableName} has null key and value."),
                { Key: null } => throw new BifrostExecutionError($"Filter on {tableName} has null key."),
                _ => new TableFilter
                {
                    RelationName = kv.Key,
                    Value = kv.Value,
                    FilterType = FilterType.Relation,
                },
            };
        }

        /// <summary>
        /// Identifies the column a single filter predicate targets, bundling the
        /// loose values (<paramref name="Table"/> alias/name, <paramref name="Field"/>
        /// DB column, <paramref name="ColumnType"/> for dialect casts,
        /// <paramref name="Collation"/> for <see cref="ISqlDialect.PlanTextComparison"/>)
        /// that were previously threaded as separate arguments.
        /// </summary>
        internal readonly record struct FilterColumnRef(string? Table, string Field, string? ColumnType, string? Collation = null)
        {
            /// <summary>The model column, where the caller has it: decides whether a zero date counts as null (<see cref="NoDate"/>).</summary>
            public ColumnDto? Column { get; init; }

            public static FilterColumnRef Of(string? table, ColumnDto column)
                => new(table, column.DbName, column.ParameterDataType, column.Collation) { Column = column };
        }

        /// <summary>
        /// The value of an engine's <c>_eq</c> or <c>_neq</c> leaf that asks whether the column holds no text at all
        /// (<see cref="ISqlDialect.IsEmptyText"/>). A client's <c>""</c> compares under the column's collation.
        /// </summary>
        internal sealed class EmptyText
        {
            internal static readonly EmptyText Instance = new();

            private EmptyText() { }
        }

        /// <summary>Coarse operator families used to dispatch a single predicate.</summary>
        private enum OperatorKind { WildcardLike, RawLike, InList, Between, Comparison }

        private static OperatorKind Classify(string op) => op switch
        {
            FilterOperators.Contains or FilterOperators.NContains
                or FilterOperators.StartsWith or FilterOperators.NStartsWith
                or FilterOperators.EndsWith or FilterOperators.NEndsWith
                or FilterOperators.IContains or FilterOperators.IStartsWith
                or FilterOperators.IEndsWith => OperatorKind.WildcardLike,
            FilterOperators.Like or FilterOperators.NLike => OperatorKind.RawLike,
            FilterOperators.In or FilterOperators.NIn => OperatorKind.InList,
            FilterOperators.Between or FilterOperators.NBetween => OperatorKind.Between,
            _ => OperatorKind.Comparison,
        };

        public static ParameterizedSql GetSingleFilterParameterized(
            ISqlDialect dialect,
            SqlParameterCollection parameters,
            string? table,
            string field,
            string op,
            object? value,
            string? columnType = null,
            string? columnCollation = null)
            => GetSingleFilterParameterized(dialect, parameters, new FilterColumnRef(table, field, columnType, columnCollation), op, value);

        internal static ParameterizedSql GetSingleFilterParameterized(
            ISqlDialect dialect,
            SqlParameterCollection parameters,
            FilterColumnRef column,
            string op,
            object? value)
        {
            var columnRef = column.Table == null
                ? dialect.EscapeIdentifier(column.Field)
                : $"{dialect.EscapeIdentifier(column.Table)}.{dialect.EscapeIdentifier(column.Field)}";

            value = FloatLiteral.ForColumn(value, column.ColumnType);

            // Handle NULL comparisons (no parameters needed)
            if (op == FilterOperators.Eq && value == null)
                return new ParameterizedSql(NoDate.IsNull(dialect, column.Column, columnRef), Array.Empty<SqlParameterInfo>());
            if (op == FilterOperators.Neq && value == null)
                return new ParameterizedSql(NoDate.IsNotNull(dialect, column.Column, columnRef), Array.Empty<SqlParameterInfo>());

            // The schema-advertised `_null: Boolean` operator: `_null: true` tests
            // for NULL, `_null: false` for NOT NULL. It never binds a parameter and
            // must not fall through to a `column = @param` comparison.
            if (op == FilterOperators.Null)
            {
                var wantsNull = value is not bool b || b;
                return new ParameterizedSql(
                    wantsNull ? NoDate.IsNull(dialect, column.Column, columnRef) : NoDate.IsNotNull(dialect, column.Column, columnRef),
                    Array.Empty<SqlParameterInfo>());
            }

            var comparison = CompareWithValue(dialect, parameters, column, columnRef, op, value);
            // `_nin: []` names no value to differ from, so every row meets it, one with no date too.
            if (op == FilterOperators.NIn && comparison.Parameters.Count == 0)
                return comparison;
            return new ParameterizedSql(NoDate.Compared(dialect, column.Column, columnRef, comparison.Sql), comparison.Parameters);
        }

        private static ParameterizedSql CompareWithValue(
            ISqlDialect dialect, SqlParameterCollection parameters, FilterColumnRef column, string columnRef, string op, object? value)
        {
            // Handle FieldRef (column-to-column comparison, no parameters)
            if (value is FieldRef fieldRef)
            {
                var refSql = fieldRef.TableName == null
                    ? dialect.EscapeIdentifier(fieldRef.ColumnName)
                    : $"{dialect.EscapeIdentifier(fieldRef.TableName)}.{dialect.EscapeIdentifier(fieldRef.ColumnName)}";
                return new ParameterizedSql($"{columnRef} {dialect.GetOperator(op)} {refSql}", Array.Empty<SqlParameterInfo>());
            }

            if (value is EmptyText)
            {
                var isEmpty = dialect.IsEmptyText(columnRef);
                return new ParameterizedSql(op == FilterOperators.Eq ? isEmpty : $"NOT ({isEmpty})", Array.Empty<SqlParameterInfo>());
            }

            var kind = Classify(op);
            // A binary column reads as base64, so a client compares it with that text: bind the
            // bytes it names, as a write does (BinaryInputDecoder). The text itself matched nothing.
            if (kind is OperatorKind.Comparison or OperatorKind.InList or OperatorKind.Between)
                value = Modules.BinaryInputDecoder.DecodeFilterValue(column.ColumnType, value, dialect);

            // A pattern matches text. A column the read projection casts to text (a
            // Postgres timestamp, uuid or enum, typed String) is matched as that text:
            // `timestamp LIKE text` has no operator, and a quick search on a Postgres
            // timestamp failed the whole grid read (UI-009).
            var likeRef = kind is OperatorKind.WildcardLike or OperatorKind.RawLike
                && column.ColumnType is { Length: > 0 } likeType && dialect.RequiresTextCast(likeType)
                ? dialect.TextCast(columnRef, likeType)
                : columnRef;

            // A character the column's collation gives no weight compares as absent (SQL Server's
            // default collation ignores emoji: `_icontains: "😀"` matched every row). The dialect
            // names the collation to compare under and the characters that must occur as given.
            // An ordering (_lt, _between) keeps the column's collation: it must agree with the
            // ORDER BY a keyset cursor pages by (RESP SCAN's `key > @cursor`).
            var texts = ComparedText(kind, op, value);
            var plan = texts.Count == 0 ? TextComparisonPlan.Unchanged : dialect.PlanTextComparison(column.Collation, texts);
            if (!plan.IsUnchanged)
                return BuildCollated(dialect, parameters, column, columnRef, likeRef, kind, op, value, plan);

            return kind switch
            {
                OperatorKind.WildcardLike => BuildWildcardLike(dialect, parameters, likeRef, op, value),
                OperatorKind.RawLike => BuildRawLike(dialect, parameters, likeRef, op, value),
                OperatorKind.InList => BuildInList(dialect, parameters, columnRef, column.ColumnType, op, value),
                OperatorKind.Between => BuildBetween(dialect, parameters, columnRef, column.ColumnType, op, value),
                _ => BuildComparison(dialect, parameters, columnRef, column.ColumnType, op, value),
            };
        }

        /// <summary>The client text a predicate of <paramref name="kind"/> compares the column with.</summary>
        /// <remarks>None for an ordering: it compares under the column's own collation.</remarks>
        private static IReadOnlyList<string> ComparedText(OperatorKind kind, string op, object? value) => kind switch
        {
            OperatorKind.Comparison when op is not (FilterOperators.Eq or FilterOperators.Neq) => Array.Empty<string>(),
            OperatorKind.WildcardLike or OperatorKind.RawLike or OperatorKind.Comparison => value is string s ? new[] { s } : Array.Empty<string>(),
            OperatorKind.InList => value is IEnumerable<object?> values ? values.OfType<string>().ToArray() : Array.Empty<string>(),
            _ => Array.Empty<string>(),
        };

        /// <summary>
        /// A text predicate under <paramref name="plan"/>: the column compares under the plan's
        /// collation, and each required character must also occur in the value
        /// (<see cref="ISqlDialect.TextContainsExactly"/>). A negated operator becomes
        /// <c>NOT (positive AND required)</c>, so a row missing the character passes it. Orderings
        /// never reach here (<see cref="ComparedText"/>).
        /// </summary>
        private static ParameterizedSql BuildCollated(
            ISqlDialect dialect, SqlParameterCollection parameters, FilterColumnRef column,
            string columnRef, string likeRef, OperatorKind kind, string op, object? value, TextComparisonPlan plan)
        {
            var collatedColumn = plan.Collation is null ? columnRef : dialect.CollateText(columnRef, plan.Collation);
            var collatedLike = plan.Collation is null ? likeRef : dialect.CollateText(likeRef, plan.Collation);
            var positiveOp = PositiveOf(op);
            var negated = positiveOp != op;

            if (kind == OperatorKind.InList && plan.RequiredCharacters.Count == 0)
                return BuildInList(dialect, parameters, collatedColumn, column.ColumnType, op, value);

            if (kind == OperatorKind.InList)
            {
                // Each value requires its own characters: `col IN (a, b)` becomes
                // `(col = a AND required(a)) OR (col = b AND required(b))`.
                var values = ((value as IEnumerable<object?>) ?? Array.Empty<object?>()).ToList();
                var alternatives = values.Select(v => Required(
                    BuildComparison(dialect, parameters, collatedColumn, column.ColumnType, FilterOperators.Eq, v),
                    v is string s ? plan.RequiredIn(s) : Enumerable.Empty<string>(),
                    columnRef)).ToList();
                var any = new ParameterizedSql(
                    "(" + string.Join(" OR ", alternatives.Select(a => a.Sql)) + ")",
                    alternatives.SelectMany(a => a.Parameters).ToList());
                return negated ? Not(any) : any;
            }

            var positive = kind switch
            {
                OperatorKind.WildcardLike => Required(BuildWildcardLike(dialect, parameters, collatedLike, positiveOp, value), plan.RequiredCharacters, likeRef),
                OperatorKind.RawLike => Required(BuildRawLike(dialect, parameters, collatedLike, positiveOp, value), plan.RequiredCharacters, likeRef),
                _ => Required(BuildComparison(dialect, parameters, collatedColumn, column.ColumnType, positiveOp, value), plan.RequiredCharacters, columnRef),
            };
            return negated ? Not(positive) : positive;

            ParameterizedSql Required(ParameterizedSql predicate, IEnumerable<string> characters, string textRef)
            {
                var bound = predicate.Parameters.ToList();
                var sql = TextComparisonPlan.Require(dialect, predicate.Sql, textRef, characters, character =>
                {
                    var p = parameters.AddParameter(character);
                    bound.Add(p);
                    return p.Name;
                });
                return new ParameterizedSql(sql, bound);
            }

            static ParameterizedSql Not(ParameterizedSql predicate) => new($"NOT {predicate.Sql}", predicate.Parameters);
        }

        /// <summary>The operator a negated operator negates (<c>_neq</c> → <c>_eq</c>); any other operator itself.</summary>
        private static string PositiveOf(string op) => op switch
        {
            FilterOperators.Neq => FilterOperators.Eq,
            FilterOperators.NContains => FilterOperators.Contains,
            FilterOperators.NStartsWith => FilterOperators.StartsWith,
            FilterOperators.NEndsWith => FilterOperators.EndsWith,
            FilterOperators.NLike => FilterOperators.Like,
            FilterOperators.NIn => FilterOperators.In,
            _ => op,
        };

        // LIKE patterns. These operators wrap the user's VALUE in wildcards, so the
        // value itself must match literally: escape LIKE metacharacters in the bound
        // value and declare the escape character, otherwise `_contains: "100%"`
        // matches everything starting with "100" and a bare "%" matches the whole
        // table.
        //
        // The case-insensitive family (_icontains/_istarts_with/_iends_with) escapes the
        // value the same way and hands the column and pattern to the dialect's
        // CaseInsensitiveLike (ILIKE on Postgres, LOWER(col) LIKE LOWER(pattern) elsewhere).
        private static ParameterizedSql BuildWildcardLike(ISqlDialect dialect, SqlParameterCollection parameters, string columnRef, string op, object? value)
        {
            var patternType = op is FilterOperators.Contains or FilterOperators.NContains or FilterOperators.IContains ? LikePatternType.Contains
                : op is FilterOperators.StartsWith or FilterOperators.NStartsWith or FilterOperators.IStartsWith ? LikePatternType.StartsWith
                : LikePatternType.EndsWith;
            var escapedValue = value is string s ? dialect.EscapeLikeValue(s) : value;
            var param = parameters.AddParameter(escapedValue);
            var pattern = dialect.LikePattern(param.Name, patternType);
            var predicate = op is FilterOperators.IContains or FilterOperators.IStartsWith or FilterOperators.IEndsWith
                ? dialect.CaseInsensitiveLike(columnRef, pattern)
                : $"{columnRef} {dialect.GetOperator(op)} {pattern}";
            return new ParameterizedSql($"{predicate}{dialect.LikeEscapeClause}", new[] { param });
        }

        // _like/_nlike intentionally pass the raw pattern through — the caller owns
        // the wildcards there.
        private static ParameterizedSql BuildRawLike(ISqlDialect dialect, SqlParameterCollection parameters, string columnRef, string op, object? value)
        {
            var sqlOp = dialect.GetOperator(op);
            var param = parameters.AddParameter(value);
            return new ParameterizedSql($"{columnRef} {sqlOp} {param.Name}",
                new[] { param });
        }

        // IN clause. Each parameter is cast to the column type (Postgres: a text-bound
        // value won't compare against e.g. a date column — see CastParameterReference).
        private static ParameterizedSql BuildInList(ISqlDialect dialect, SqlParameterCollection parameters, string columnRef, string? columnType, string op, object? value)
        {
            var sqlOp = dialect.GetOperator(op);
            // Materialize once: the value is enumerated for the empty check and the
            // parameter bind. A lazy/single-use source would otherwise re-run (or,
            // worse, yield a different count than was bound).
            var values = ((value as IEnumerable<object?>) ?? Array.Empty<object?>()).ToList();
            // An empty list makes "col IN ()" / "col NOT IN ()" — a syntax error every
            // dialect rejects, turning a client-supplied empty array into a 500. Emit
            // the equivalent constant predicate instead: nothing is IN an empty set
            // (always false); everything is NOT IN it (always true).
            if (values.Count == 0)
                return new ParameterizedSql(op == FilterOperators.In ? "1 = 0" : "1 = 1", Array.Empty<SqlParameterInfo>());
            // AddParameter returns the info it bound; keep it directly instead of
            // re-reading the collection (TakeLast re-sorted the whole set per bind).
            var added = values.Select(v => parameters.AddParameter(v)).ToList();
            var paramRefs = string.Join(",", added.Select(p => DbParameterBinder.ComparisonPlaceholder(dialect, p.Name, columnType, p.Value)));
            // The column takes the form its values are compared in. A list mixing a DateTime with
            // text has no one form, so the column stays as stored.
            var column = values.TrueForAll(v => v?.GetType() == values[0]?.GetType())
                ? DbParameterBinder.ComparisonColumn(dialect, columnRef, columnType, values[0])
                : columnRef;
            return new ParameterizedSql($"{column} {sqlOp} ({paramRefs})", added);
        }

        private static ParameterizedSql BuildBetween(ISqlDialect dialect, SqlParameterCollection parameters, string columnRef, string? columnType, string op, object? value)
        {
            var sqlOp = dialect.GetOperator(op);
            var values = ((value as IEnumerable<object?>) ?? Array.Empty<object?>()).ToArray();
            if (values.Length != 2)
                // Fewer than two bounds cannot form a BETWEEN. Falling through to the
                // default comparison would emit `col BETWEEN @p` with the whole array
                // bound to one parameter — malformed SQL surfacing as an opaque 500.
                // More than two is refused too: silently using the first two would run
                // a different query than the caller wrote.
                throw new BifrostExecutionError(
                    $"Operator '{op}' requires exactly two values (lower and upper bound); got {values.Length}.");

            var p1 = parameters.AddParameter(values[0]);
            var p2 = parameters.AddParameter(values[1]);
            var r1 = DbParameterBinder.ComparisonPlaceholder(dialect, p1.Name, columnType, p1.Value);
            var r2 = DbParameterBinder.ComparisonPlaceholder(dialect, p2.Name, columnType, p2.Value);
            var column = values[0]?.GetType() == values[1]?.GetType()
                ? DbParameterBinder.ComparisonColumn(dialect, columnRef, columnType, values[0])
                : columnRef;
            return new ParameterizedSql($"{column} {sqlOp} {r1} AND {r2}",
                new[] { p1, p2 });
        }

        // Simple comparison (default)
        private static ParameterizedSql BuildComparison(ISqlDialect dialect, SqlParameterCollection parameters, string columnRef, string? columnType, string op, object? value)
        {
            var sqlOp = dialect.GetOperator(op);
            var param = parameters.AddParameter(value);
            var reference = DbParameterBinder.ComparisonPlaceholder(dialect, param.Name, columnType, value);
            var column = DbParameterBinder.ComparisonColumn(dialect, columnRef, columnType, value);
            return new ParameterizedSql($"{column} {sqlOp} {reference}",
                new[] { param });
        }

        /// <summary>
        /// Renders this filter as a parameterized WHERE-clause fragment for the
        /// mutation resolver path, which operates entirely in database-name
        /// space (no GraphQL-name lookup, no joins). It supports exactly the
        /// shapes mutation transformers produce on
        /// <see cref="Modules.MutationTransformResult.AdditionalFilter"/>:
        /// a single <c>column = value</c> / <c>column IS NULL</c> equality
        /// (built by <see cref="Modules.TableFilterFactory.Equals"/> /
        /// <see cref="Modules.TableFilterFactory.IsNull"/>), a single
        /// <c>column &lt;&gt; value</c> inequality, a single <c>column IN (values)</c>
        /// (an array-claim <c>auto-filter</c>, <see cref="Modules.TableFilterFactory.In"/>),
        /// an AND of such filters (built
        /// by the transformer wraps when more than one transformer contributes a
        /// filter), and an OR of such filters (the <c>|</c> alternatives of an
        /// <c>auto-filter</c>). Any other shape — joins, other operators — throws
        /// <see cref="BifrostExecutionError"/> because no mutation transformer
        /// produces it today; widening the grammar further is intentionally out
        /// of scope.
        /// </summary>
        public ParameterizedSql RenderForMutation(ISqlDialect dialect, SqlParameterCollection parameters)
        {
            ArgumentNullException.ThrowIfNull(dialect);
            ArgumentNullException.ThrowIfNull(parameters);

            if (MutationRenderer is not null)
                return MutationRenderer(dialect, parameters);

            // AND combination: every branch is itself a mutation filter.
            if (Next == null && And.Count > 0)
            {
                var rendered = And.Select(f => f.RenderForMutation(dialect, parameters)).ToArray();
                var sql = string.Join(" AND ", rendered.Select(r => $"({r.Sql})"));
                return new ParameterizedSql(sql, rendered.SelectMany(r => r.Parameters).ToList());
            }

            // OR combination: the alternatives of an `auto-filter` (`a:x | b:y`), each itself a
            // mutation filter. Parenthesized as a whole so it cannot bind looser than a
            // sibling AND.
            if (Next == null && Or.Count > 0)
            {
                var rendered = Or.Select(f => f.RenderForMutation(dialect, parameters)).ToArray();
                var sql = $"({string.Join(" OR ", rendered.Select(r => $"({r.Sql})"))})";
                return new ParameterizedSql(sql, rendered.SelectMany(r => r.Parameters).ToList());
            }

            // Single comparison: FilterType.Join with a relation Next holding the
            // operator and value, as produced by TableFilterFactory.Equals or the
            // self-deny rule's TableFilterBuilder.Compare(_neq).
            if (FilterType == FilterType.Join && Next is { Next: null })
            {
                if (Next.RelationName is not (FilterOperators.Eq or FilterOperators.Neq or FilterOperators.In))
                    throw new BifrostExecutionError(
                        "Mutation additional filter only supports equality, inequality or IN comparisons.");

                // The column's type and collation, when the filter knows its table, as a read's filter
                // passes them: PostgreSQL compares no uuid or timestamp with uncast text, and a scope value
                // holding a character the collation ignores must not match the value without it.
                var scoped = Table is not null && Table.ColumnLookup.TryGetValue(ColumnName, out var found) ? found : null;
                return GetSingleFilterParameterized(
                    dialect, parameters,
                    scoped is null ? new FilterColumnRef(null, ColumnName, null) : FilterColumnRef.Of(null, scoped),
                    Next.RelationName, Next.Value);
            }

            throw new BifrostExecutionError(
                "Mutation additional filter has an unsupported shape.");
        }

        /// <summary>
        /// A rendered filter split into its FROM-clause join fragments and its
        /// WHERE predicate. Relationship filters (nested-table columns) inject an
        /// <c>INNER JOIN</c> that belongs after the table reference; leaf filters
        /// produce a WHERE predicate. Keeping them separate is what lets a filter
        /// tree mix the two — e.g. a tenant leaf ANDed onto a relationship join —
        /// without emitting the invalid <c>WHERE INNER JOIN ...</c> that a single
        /// combined fragment produced.
        /// <para><paramref name="Traverses"/> is true when the WHERE predicate itself reads a
        /// related table: a relationship sub-filter under an <c>or</c> renders as an
        /// OR-composable <c>fk IN (SELECT … FROM parent …)</c> predicate instead of a join.
        /// Callers that refuse relationship filters test <see cref="HasRelationship"/>, not
        /// <paramref name="Joins"/> alone, so the predicate form cannot slip past them.</para>
        /// </summary>
        internal readonly record struct FilterParts(string Joins, string Where, List<SqlParameterInfo> Parameters, bool Traverses = false)
        {
            /// <summary>True when the rendered filter reads a related table, as a join or as a predicate.</summary>
            public bool HasRelationship => Traverses || !string.IsNullOrWhiteSpace(Joins);
        }

        /// <summary>Allocates unique relationship-join aliases (j0, j1, …) across a
        /// single render pass so two relationship sub-filters at the same combine
        /// level don't collide on one alias.</summary>
        private sealed class JoinAliasAllocator { private int _n; public string Next() => $"j{_n++}"; }

        internal FilterParts RenderParts(IDbModel model, ISqlDialect dialect, SqlParameterCollection parameters, string? alias)
            => RenderParts(new SqlBuildContext(model, dialect, parameters), alias, new JoinAliasAllocator());

        /// <param name="asPredicate">Render a relationship sub-filter as an OR-composable
        /// predicate (<c>(alias.fk IN (SELECT … FROM parent …))</c>) rather than an INNER JOIN.
        /// Set for every node under an <c>or</c> whose branches include a relationship, and
        /// inherited by the whole branch, because a join cannot be ORed.</param>
        private FilterParts RenderParts(SqlBuildContext ctx, string? alias, JoinAliasAllocator aliases, bool asPredicate = false)
        {
            var dialect = ctx.Dialect;
            var parameters = ctx.Parameters;

            // The table-scoped _search operator lowers to a dialect full-text predicate
            // over the table's validated searchable columns — not a per-column leaf.
            if (FilterType == FilterType.Search)
                return RenderSearchParts(ctx, alias);

            // A write-path predicate reads the table's columns unqualified, so it renders only
            // where the statement reads the one table without an alias: a filtered set-update.
            if (MutationRenderer is not null)
            {
                if (!string.IsNullOrEmpty(alias))
                    throw new BifrostExecutionError("A write-path predicate renders only on a single-table write.");
                var rendered = MutationRenderer(dialect, parameters);
                return new FilterParts("", $"({rendered.Sql})", rendered.Parameters.ToList());
            }

            if (ReadRenderer is not null)
            {
                var rendered = ReadRenderer(dialect, parameters,
                    $"{dialect.EscapeIdentifier((alias ?? TableName)!)}.{dialect.EscapeIdentifier(ColumnName)}");
                return new FilterParts("", $"({rendered.Sql})", rendered.Parameters.ToList());
            }

            if (Next == null)
            {
                if (And.Count > 0) return CombineParts(And, "AND", ctx, alias, aliases, asPredicate);
                if (Or.Count > 0) return CombineParts(Or, "OR", ctx, alias, aliases, asPredicate);
                throw new BifrostExecutionError("Filter object missing all required fields.");
            }

            var table = Table ?? throw new BifrostExecutionError("TableFilter with undefined Table");
            // A leaf predicate is `column: { _op: value }` — `Next` is the terminal
            // operator (Relation) node. A relationship sub-filter instead has a nested
            // column (`Join`) or an implicit/explicit AND/OR wrapper as `Next`, and must
            // route to the join branch below. Keying on `Next.Next == null` misrouted the
            // AND-wrapper produced by sibling relationship predicates
            // (`posts: { published: {_eq:true}, featured: {_eq:true} }`) — its `Next` is
            // null — into the leaf path, where the relationship name ("posts") was looked
            // up as a column and threw "unknown column". Key on the node type instead,
            // via the shared predicate the column guards also use.
            if (IsLeafColumnPredicate)
            {
                // Resolve the column tolerant of both name spaces: user filters key
                // by GraphQL name, but security transformers (tenant, soft-delete)
                // build filters keyed by the raw DB column name. A GraphQlLookup-only
                // lookup threw KeyNotFoundException whenever the two names differ.
                var column = table.GraphQlLookup.TryGetValue(ColumnName, out var byGraphQl) ? byGraphQl
                    : table.ColumnLookup.TryGetValue(ColumnName, out var byDb) ? byDb
                    : throw new BifrostExecutionError(
                        $"Filter references unknown column '{ColumnName}' on table '{TableName}'.");
                var leaf = GetSingleFilterParameterized(dialect, parameters, FilterColumnRef.Of(alias ?? TableName, column), Next.RelationName, Next.Value);
                return new FilterParts("", leaf.Sql, leaf.Parameters.ToList());
            }

            // Relationship filter: the nested-column predicate lives inside the
            // joined sub-query, so this contributes an INNER JOIN fragment (for
            // the FROM clause) and no WHERE predicate of its own. Each join gets a
            // unique alias so sibling relationship filters at one AND level don't
            // both emit `[j]` (a duplicate-alias syntax error).
            // Tolerate an unknown/relationship-typed column with a clear error rather
            // than a raw KeyNotFoundException 500. A multi-link (one-to-many) target is
            // not filterable through this single-link INNER JOIN path.
            if (!table.SingleLinks.TryGetValue(ColumnName, out var link))
            {
                var hint = table.MultiLinks.ContainsKey(ColumnName)
                    ? " It is a one-to-many relationship, which cannot be used as a single-link filter target."
                    : "";
                throw new BifrostExecutionError(
                    $"Filter references unknown single-link relationship '{ColumnName}' on table '{TableName}'.{hint}");
            }
            TableLinkResolver.RequireSingleColumnKey(link, ColumnName, "a relationship filter");
            var (joinSql, joinParams) = BuildSqlParameterized(this, link, ctx, aliases, includeValue: false);
            var childKey = $"{dialect.EscapeIdentifier(alias ?? table.DbName)}.{dialect.EscapeIdentifier(link.ChildId.ColumnName)}";
            if (asPredicate)
            {
                // The same sub-query the join form uses — the caller's parent predicates
                // AND the traversed table's own scope (tenant, soft-delete, policy), both
                // rendered by BuildSqlParameterized — as a membership test. Parenthesized
                // so the OR it joins, and the security filters ANDed around that OR, bind
                // exactly as written. A NULL foreign key matches nothing, as with the join.
                var member = NoDate.Compared(dialect, link.ChildId, childKey, $"{childKey} IN ({joinSql})");
                return new FilterParts("", $"({member})", joinParams.ToList(), Traverses: true);
            }
            var ej = dialect.EscapeIdentifier(aliases.Next());
            var on = NoDate.Compared(dialect, link.ChildId, childKey, $"{ej}.{dialect.EscapeIdentifier("joinid")} = {childKey}");
            var fullJoin = $" INNER JOIN ({joinSql}) {ej} ON {on}";
            return new FilterParts(fullJoin, "", joinParams.ToList());
        }

        /// <summary>
        /// Lowers a <see cref="FilterType.Search"/> node to its dialect full-text predicate.
        /// Columns come only from the table's validated <c>FtsConfig</c> (schema-derived,
        /// never client input); the query string is tokenized and each term's value is
        /// bound as a parameter by the dialect. The predicate is wrapped in parentheses so
        /// that when it is ANDed with the security filters (tenant/policy in band 0-99,
        /// soft-delete in band 100-199) it can never bind more loosely than they do — an
        /// unwrapped <c>a MATCH x OR b MATCH y</c> ANDed with <c>tenant = @t</c> would leak
        /// across tenants.
        /// </summary>
        private FilterParts RenderSearchParts(SqlBuildContext ctx, string? alias)
        {
            var dialect = ctx.Dialect;
            var table = Table ?? throw new BifrostExecutionError("Search filter with undefined Table");

            var fts = Modules.Fts.FtsConfig.FromTable(table);
            if (!fts.IsSearchable)
                throw new BifrostExecutionError(
                    $"Table '{table.DbName}' declares no searchable columns ('search' metadata); " +
                    "the _search operator is not available on it.");

            var terms = FtsQueryParser.Parse(Value as string);
            // An empty/whitespace search contributes no predicate, so it composes
            // harmlessly with the security filters rather than matching all-or-nothing.
            if (terms.Count == 0)
                return new FilterParts("", "", new List<SqlParameterInfo>());

            var request = new FtsPredicateRequest(
                TableAlias: alias ?? table.DbName,
                TableSchema: table.TableSchema,
                TableName: table.DbName,
                ColumnNames: fts.SearchColumns,
                KeyColumnNames: table.KeyColumns.Select(c => c.ColumnName).ToList(),
                Terms: terms,
                Language: fts.Language,
                Parameters: ctx.Parameters);

            var predicate = dialect.SearchPredicate(request);
            return new FilterParts("", $"({predicate.Sql})", predicate.Parameters.ToList());
        }

        private FilterParts CombineParts(List<TableFilter> children, string op, SqlBuildContext ctx, string? alias, JoinAliasAllocator aliases, bool asPredicate)
        {
            // A relationship sub-filter normally contributes an INNER JOIN, which narrows
            // (AND semantics) and cannot be ORed: concatenating joins drops the OR and
            // returns AND'd rows. So when an OR has a relationship in any of its branches,
            // every branch renders in predicate form — each relationship becomes an
            // `fk IN (sub-query)` WHERE term — and the OR composes in WHERE. An AND keeps
            // the join form unless an enclosing OR already asked for predicates.
            var predicates = asPredicate
                || (op == "OR" && children.Count > 1 && children.Any(ReadsRelationship));
            var rendered = children.Select(f => f.RenderParts(ctx, alias, aliases, predicates)).ToList();

            // Backstop: predicate form never yields a join at this level, so a join under
            // an OR means a branch ignored the flag. Refuse rather than return AND'd rows.
            if (op == "OR" && rendered.Count > 1 && rendered.Any(r => !string.IsNullOrWhiteSpace(r.Joins)))
                throw new BifrostExecutionError(
                    "OR over relationship (nested-table) filters could not be rendered.");

            var joins = string.Concat(rendered.Select(r => r.Joins));
            var wheres = rendered.Where(r => !string.IsNullOrWhiteSpace(r.Where)).Select(r => r.Where).ToArray();
            var where = wheres.Length switch
            {
                0 => "",
                1 => wheres[0],
                _ => $"(({string.Join($") {op} (", wheres)}))",
            };
            return new FilterParts(joins, where, rendered.SelectMany(r => r.Parameters).ToList(),
                Traverses: rendered.Any(r => r.Traverses));
        }

        /// <summary>
        /// True when <paramref name="filter"/> traverses a relationship anywhere in its
        /// AND/OR tree — the same leaf-vs-traversal reading the renderer uses
        /// (<see cref="IsLeafColumnPredicate"/>).
        /// </summary>
        private static bool ReadsRelationship(TableFilter filter)
        {
            if (filter.FilterType == FilterType.Search || filter.MutationRenderer is not null || filter.ReadRenderer is not null)
                return false;
            if (filter.Next == null)
                return filter.And.Any(ReadsRelationship) || filter.Or.Any(ReadsRelationship);
            return !filter.IsLeafColumnPredicate;
        }

        /// <summary>
        /// Resolves a filter column against a relationship's parent table, tolerant of
        /// both name spaces exactly like the leaf <see cref="RenderParts(SqlBuildContext, string?, JoinAliasAllocator, bool)"/> path: user
        /// filters key by GraphQL name, security transformers by raw DB name. Returns
        /// the resolved column so callers use its <c>DbName</c> in SQL (renamed columns
        /// broke when the raw GraphQL name was emitted) and its <c>DataType</c> for
        /// dialect casts (a DB-name-keyed lookup on a GraphQL name missed the type,
        /// e.g. skipping Postgres <c>::date</c> casts).
        /// </summary>
        private static ColumnDto ResolveRelationshipColumn(TableLinkDto link, string columnName)
        {
            var parent = link.ParentTable;
            if (parent.GraphQlLookup.TryGetValue(columnName, out var byGraphQl))
                return byGraphQl;
            if (parent.ColumnLookup.TryGetValue(columnName, out var byDb))
                return byDb;
            throw new BifrostExecutionError(
                $"Relationship filter references unknown column '{columnName}' on table '{parent.DbName}'.");
        }

        /// <summary>
        /// Builds the shared <c>SELECT DISTINCT {ParentId} AS joinid [, {value}] FROM
        /// {parentTableRef} {tail}</c> skeleton every relationship sub-query starts
        /// from. Schema-qualifies the FROM so non-default-schema parents resolve to
        /// the right table; column references stay table-name-qualified because a
        /// schema-qualified FROM without an alias still exposes the bare table name in
        /// every supported dialect. <paramref name="valueProjection"/> (already
        /// including its leading comma) adds the optional value column for
        /// value-returning contexts; <paramref name="joins"/> carries any
        /// <c>INNER JOIN …</c> fragments (empty for none) and <paramref name="wheres"/>
        /// the predicates ANDed into the sub-query's WHERE.
        ///
        /// Joins and WHERE are assembled here rather than by the callers so that the
        /// traversed table's security predicate cannot be dropped by a branch that
        /// happens to build only a join — every branch goes through one assembler.
        /// </summary>
        private static string RelationshipSubquery(
            TableLinkDto link, ISqlDialect dialect, string joins, IReadOnlyList<string> wheres, string valueProjection = "")
        {
            var ejoinid = dialect.EscapeIdentifier("joinid");
            var parentTableRef = dialect.TableReference(link.ParentTable.TableSchema, link.ParentTable.DbName);
            var joinPart = string.IsNullOrWhiteSpace(joins) ? "" : " " + joins.Trim();
            var kept = wheres.Where(w => !string.IsNullOrWhiteSpace(w)).ToList();
            var wherePart = kept.Count == 0 ? "" : " WHERE " + string.Join(" AND ", kept.Select(w => $"({w})"));
            return $"SELECT DISTINCT {dialect.EscapeIdentifier(link.ParentId.ColumnName)} AS {ejoinid}{valueProjection} FROM {parentTableRef}{joinPart}{wherePart}";
        }

        /// <summary>
        /// Renders the traversed parent table's own transformer filter
        /// (<see cref="TraversedTableFilter"/>) as a fragment for the relationship
        /// sub-query. The filter is evaluated against the PARENT table, aliased by its
        /// bare table name to match how <see cref="RelationshipSubquery"/> qualifies
        /// columns in an unaliased FROM. A transformer may itself emit a
        /// relationship-shaped filter, so joins are returned alongside the predicate
        /// rather than assumed away.
        /// </summary>
        private static FilterParts RenderTraversedTableFilter(
            TableFilter? traversedFilter, TableLinkDto link, SqlBuildContext ctx, JoinAliasAllocator aliases)
            => traversedFilter == null
                ? new FilterParts("", "", new List<SqlParameterInfo>())
                : traversedFilter.RenderParts(ctx, link.ParentTable.DbName, aliases);

        /// <summary>
        /// Renders one relationship hop as a sub-query. <paramref name="hop"/> is the node
        /// whose <see cref="ColumnName"/> NAMES <paramref name="link"/>; it is the SINGLE
        /// filter argument by design, so the scope rendered here is always that hop's own
        /// (<see cref="TraversedTableFilter"/>) and the nested predicate node is always
        /// derived here as <c>hop.Next</c>. There is no second node parameter a caller
        /// could pair with the wrong scope — see the ownership note on
        /// <see cref="TraversedTableFilter"/>.
        /// </summary>
        private static (string sql, List<SqlParameterInfo> parameters) BuildSqlParameterized(
            TableFilter hop,
            TableLinkDto link,
            SqlBuildContext ctx,
            JoinAliasAllocator aliases,
            bool includeValue = false)
        {
            var dialect = ctx.Dialect;
            var parameters = ctx.Parameters;
            var scope = RenderTraversedTableFilter(hop.TraversedTableFilter, link, ctx, aliases);
            var filter = hop.Next ?? throw new BifrostExecutionError(
                $"Relationship filter on '{link.ChildTable.DbName}' via link '{link.Name}' " +
                "has no nested predicate and cannot be rendered.");
            if (filter is { Next: { } } || (filter.Next == null && filter.And.Count > 0) || (filter.Next == null && filter.Or.Count > 0))
            {
                var ej = dialect.EscapeIdentifier("j");
                var ejoinid = dialect.EscapeIdentifier("joinid");
                var evalue = dialect.EscapeIdentifier("value");

                // Multiple sibling predicates on one relationship form an implicit AND
                // (`posts: { published: {_eq:true}, featured: {_eq:true} }`) or an explicit
                // `and` block. Combine them into ONE subquery WHERE so every predicate
                // constrains the relationship, instead of dropping into the leaf path
                // (which resolved the relationship name as a column and threw
                // "unknown column"). OR across relationship predicates is not expressible
                // as a single narrowing join and still falls through to the shape error.
                if (filter.Next == null && filter.And.Count > 0)
                {
                    if (includeValue)
                        throw new BifrostExecutionError(
                            $"Relationship filter on '{link.ChildTable.DbName}' via link '{link.Name}' " +
                            "cannot combine multiple predicates in a value-returning context.");
                    var pred = BuildRelationshipLeafPredicate(filter, link, dialect, parameters);
                    var combined = RelationshipSubquery(link, dialect, scope.Joins, new[] { pred.Sql, scope.Where });
                    return (combined, pred.Parameters.Concat(scope.Parameters).ToList());
                }

                switch (filter.FilterType)
                {
                    case FilterType.Join
                        when link.ParentTable.SingleLinks.TryGetValue(filter.ColumnName, out var nextLink):
                        {
                            // `filter` NAMES `nextLink`, so it is the next hop — pass it
                            // and nothing else. The callee reads its scope and derives its
                            // nested node, so the hop and the scope cannot be paired
                            // wrongly: the off-by-one that ran every hop past the first
                            // unscoped (finding C1) is unrepresentable, not merely avoided.
                            var (nextSql, nextParams) = BuildSqlParameterized(
                                filter, nextLink, ctx, aliases);
                            var nextKey = $"{dialect.EscapeIdentifier(link.ParentTable.DbName)}.{dialect.EscapeIdentifier(nextLink.ChildId.ColumnName)}";
                            var innerJoin = $"INNER JOIN ({nextSql}) {ej} ON {NoDate.Compared(dialect, nextLink.ChildId, nextKey, $"{ej}.{ejoinid} = {nextKey}")}";
                            var sql = RelationshipSubquery(
                                link, dialect, $"{innerJoin}{scope.Joins}", new[] { scope.Where },
                                valueProjection: includeValue ? $", {evalue}" : "");
                            return (sql, nextParams.Concat(scope.Parameters).ToList());
                        }
                    case FilterType.Join:
                        // Map the GraphQL column name to its DB name (and pick up its
                        // DataType) so renamed columns emit the real identifier and get
                        // dialect casts — the DB-name-keyed ColumnLookup missed both.
                        var parentColumn = ResolveRelationshipColumn(link, filter.ColumnName);
                        if (includeValue)
                        {
                            return (
                                RelationshipSubquery(link, dialect, scope.Joins, new[] { scope.Where },
                                    valueProjection: $", {dialect.EscapeIdentifier(parentColumn.DbName)} AS {evalue}"),
                                scope.Parameters.ToList());
                        }
                        else
                        {
                            var filterResult = GetSingleFilterParameterized(dialect, parameters, FilterColumnRef.Of(link.ParentTable.DbName, parentColumn), filter.Next!.RelationName, filter.Next.Value);
                            return (
                                RelationshipSubquery(link, dialect, scope.Joins, new[] { filterResult.Sql, scope.Where }),
                                filterResult.Parameters.Concat(scope.Parameters).ToList());
                        }
                }
            }

            // No branch produced a sub-query. Returning ("", empty) here let the
            // caller splice an empty parenthesis into `INNER JOIN () ...`, a syntax
            // error surfacing as an opaque 500. Fail loudly with the shape instead,
            // mirroring the guards above.
            throw new BifrostExecutionError(
                $"Relationship filter on '{link.ChildTable.DbName}' via link '{link.Name}' " +
                $"has an unsupported shape (filter type '{filter.FilterType}') and cannot be rendered.");
        }

        /// <summary>
        /// Renders one sibling predicate of a relationship's implicit/explicit AND as a
        /// WHERE fragment evaluated against the relationship's (parent) table, so several
        /// predicates can be combined into a single relationship subquery. Only plain
        /// column comparisons and nested ANDs of them are supported; an OR block or a
        /// further nested relationship on the same relationship throws a clear shape error
        /// rather than silently dropping a constraint.
        /// </summary>
        private static ParameterizedSql BuildRelationshipLeafPredicate(
            TableFilter filter, TableLinkDto link, ISqlDialect dialect, SqlParameterCollection parameters)
        {
            if (filter.Next == null && filter.And.Count > 0)
            {
                var predicates = new List<string>();
                var combinedParams = new List<SqlParameterInfo>();
                foreach (var child in filter.And)
                {
                    var childPred = BuildRelationshipLeafPredicate(child, link, dialect, parameters);
                    predicates.Add($"({childPred.Sql})");
                    combinedParams.AddRange(childPred.Parameters);
                }
                return new ParameterizedSql(string.Join(" AND ", predicates), combinedParams);
            }

            if (filter.FilterType == FilterType.Join && filter.Next is { Next: null, FilterType: FilterType.Relation } rel)
            {
                // Map GraphQL name -> DB name and carry the DataType so renamed columns
                // render correctly and receive dialect casts (see ResolveRelationshipColumn).
                var parentColumn = ResolveRelationshipColumn(link, filter.ColumnName);
                return GetSingleFilterParameterized(
                    dialect, parameters, FilterColumnRef.Of(link.ParentTable.DbName, parentColumn), rel.RelationName, rel.Value);
            }

            throw new BifrostExecutionError(
                $"Relationship filter on '{link.ChildTable.DbName}' via link '{link.Name}' combines multiple predicates " +
                $"but one has an unsupported shape (filter type '{filter.FilterType}'); only column comparisons and nested AND are supported.");
        }

    }
}
