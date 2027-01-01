namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// The single canonical set of BifrostQL filter-operator tokens (the GraphQL
    /// <c>_eq</c>, <c>_in</c>, <c>_contains</c>, … names). Both SQL builders consume
    /// these constants instead of scattering raw string literals: the query-filter
    /// path (<see cref="TableFilter.GetSingleFilterParameterized(ISqlDialect, SqlParameterCollection, TableFilter.FilterColumnRef, string, object?)"/>) and the visual
    /// query path (<c>VisualQueryBuilder</c>). The negated / pattern variants that
    /// only the query-filter path uses live here too so there is one home for the
    /// whole vocabulary.
    /// </summary>
    public static class FilterOperators
    {
        public const string Eq = "_eq";
        public const string Neq = "_neq";
        public const string Lt = "_lt";
        public const string Lte = "_lte";
        public const string Gt = "_gt";
        public const string Gte = "_gte";

        public const string Contains = "_contains";
        public const string NContains = "_ncontains";
        public const string StartsWith = "_starts_with";
        public const string NStartsWith = "_nstarts_with";
        public const string EndsWith = "_ends_with";
        public const string NEndsWith = "_nends_with";

        /// <summary>Case-insensitive <see cref="Contains"/>. Rendered by <see cref="ISqlDialect.CaseInsensitiveLike"/>.</summary>
        public const string IContains = "_icontains";
        /// <summary>Case-insensitive <see cref="StartsWith"/>.</summary>
        public const string IStartsWith = "_istarts_with";
        /// <summary>Case-insensitive <see cref="EndsWith"/>.</summary>
        public const string IEndsWith = "_iends_with";

        public const string Like = "_like";
        public const string NLike = "_nlike";

        public const string In = "_in";
        public const string NIn = "_nin";

        public const string Between = "_between";
        public const string NBetween = "_nbetween";

        public const string Null = "_null";

        /// <summary>
        /// Every COLUMN-scoped operator above, in the order a column's filter input lists them:
        /// the keys a <c>column: { _op: value, ... }</c> object may carry. <see cref="Search"/> is
        /// table-scoped and not one of them.
        /// </summary>
        public static readonly IReadOnlyList<string> ColumnOperators = new[]
        {
            Eq, Neq, Lt, Lte, Gt, Gte,
            Contains, NContains, StartsWith, NStartsWith, EndsWith, NEndsWith,
            IContains, IStartsWith, IEndsWith,
            Like, NLike, In, NIn, Between, NBetween, Null,
        };

        private static readonly HashSet<string> ColumnOperatorSet = new(ColumnOperators, StringComparer.Ordinal);

        /// <summary>Whether <paramref name="key"/> is one of <see cref="ColumnOperators"/>.</summary>
        public static bool IsColumnOperator(string key) => ColumnOperatorSet.Contains(key);

        /// <summary>
        /// Cross-dialect full-text search operator. Unlike every operator above — each of
        /// which is COLUMN-scoped (it appears on a column's <c>FilterType…Input</c>) —
        /// <c>_search</c> is TABLE-scoped: it matches a single query string against the set
        /// of columns a table declares searchable via the <c>search</c> table metadata
        /// (see <see cref="BifrostQL.Core.Modules.Fts.FtsConfig"/>). It is therefore surfaced
        /// on the table's filter input, not on any per-column filter type, and only for
        /// tables that declare searchable columns.
        ///
        /// SEMANTIC CONTRACT (pinned here; the per-dialect lowering slice must implement this
        /// ONE behavior across SqlServer / Postgres / MySQL / SQLite whose native full-text
        /// defaults differ, rather than each engine's default):
        ///
        ///   • The query string is tokenized on unquoted whitespace into TERMS.
        ///   • Matching is by WORD, through each engine's full-text search, not by substring:
        ///     <c>"qui"</c> does not find "Quick" (PostgreSQL, MySQL). What counts as a word, and
        ///     which words are ignored (stop words, short words), is the engine's.
        ///   • A double-quoted run (<c>"foo bar"</c>) is a single PHRASE term whose words must be
        ///     adjacent and in order in one column.
        ///   • MULTI-TERM is AND-of-terms: a row matches only when EVERY term matches in the
        ///     table's searchable columns (conjunctive — the intuitive "narrow as I type"
        ///     behavior, and the safe default because widening the semantic later is
        ///     non-breaking whereas narrowing it is).
        ///   • Matching is case-insensitive.
        ///   • A term made only of words the engine's index leaves out (stopwords) is ignored
        ///     beside another term; a search of nothing else matches no row. SQL Server does not
        ///     do this yet: there such a term still empties the result.
        ///   • Which words are stopwords, the shortest word that is indexed, and whether word
        ///     forms match each other (PostgreSQL stemming) are the engine's own.
        ///
        /// Example: <c>_search: "quick brown \"lazy dog\""</c> matches rows whose searchable
        /// columns hold the word "quick", AND the word "brown", AND the phrase "lazy dog".
        /// </summary>
        public const string Search = "_search";

        /// <summary>
        /// <see cref="Resolvers.BifrostExecutionError.ErrorCode"/> for a filter that names an operator
        /// outside this vocabulary; the dialect attaches it instead of guessing. Programmatic
        /// <see cref="TableFilter"/> callers (protocol adapters) classify on it as
        /// retry-with-different-input; a silent fallback to <c>=</c> would match
        /// the wrong rows.
        /// </summary>
        public const string InvalidOperatorErrorCode = "INVALID_FILTER_OPERATOR";
    }
}
