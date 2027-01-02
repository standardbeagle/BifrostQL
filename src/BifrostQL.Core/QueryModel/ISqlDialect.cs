using BifrostQL.Core.Model;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// Specifies the type of LIKE pattern to generate for text matching.
/// </summary>
public enum LikePatternType
{
    /// <summary>Matches text containing the value anywhere (e.g., '%value%').</summary>
    Contains,
    /// <summary>Matches text starting with the value (e.g., 'value%').</summary>
    StartsWith,
    /// <summary>Matches text ending with the value (e.g., '%value').</summary>
    EndsWith
}

/// <summary>
/// Abstracts database-specific SQL syntax for query generation.
/// Each supported database (SQL Server, PostgreSQL, MySQL, SQLite) provides its own
/// implementation to handle differences in identifier quoting, pagination, string
/// concatenation, and parameter syntax.
/// </summary>
public interface ISqlDialect
{
    /// <summary>
    /// Wraps an identifier (table name, column name) in database-specific escape characters.
    /// SQL Server uses brackets ([name]), PostgreSQL/SQLite use double quotes ("name"),
    /// and MySQL uses backticks (`name`).
    /// </summary>
    /// <param name="identifier">The raw identifier to escape.</param>
    /// <returns>The escaped identifier string.</returns>
    string EscapeIdentifier(string identifier);

    /// <summary>
    /// Generates a fully-qualified table reference with optional schema prefix.
    /// </summary>
    /// <param name="schema">The schema name, or null/empty to omit the schema prefix.</param>
    /// <param name="tableName">The table name.</param>
    /// <returns>An escaped, optionally schema-qualified table reference (e.g., [dbo].[Users]).</returns>
    string TableReference(string? schema, string tableName);

    /// <summary>
    /// The statement that selects every row of the schema-qualified table function
    /// <paramref name="schema"/>.<paramref name="functionName"/> called with
    /// <paramref name="parameterReferences"/> in order (already rendered placeholders, never
    /// values), or null when the dialect has no table-valued functions. Both identifiers go
    /// through <see cref="TableReference"/>, so they are quoted, never spliced as raw text.
    /// Used by <c>user-context-function</c>, whose model-load check refuses a dialect that
    /// answers null.
    /// </summary>
    string? TableFunctionSelect(string schema, string functionName, IReadOnlyList<string> parameterReferences) => null;

    /// <summary>
    /// A query listing, for every overload of the function named by the parameters
    /// <c>schema</c> and <c>name</c> (placeholders with <see cref="ParameterPrefix"/>), two integer
    /// columns: its input parameter count and how many of those have defaults. Null when the
    /// dialect cannot read its catalog that way. <c>user-context-function</c>'s model-load check
    /// uses it to refuse a function whose parameters do not match the configured arguments.
    /// </summary>
    string? FunctionArityQuery => null;

    /// <summary>
    /// A statement that sets a setting for the current transaction only, from the parameters
    /// <c>@setting_name</c> and <c>@setting_value</c> (with <see cref="ParameterPrefix"/>):
    /// PostgreSQL <c>set_config(name, value, true)</c>, read back with
    /// <c>current_setting(name, true)</c>. Null when the database has no such setting. The HTTP
    /// connector sink sets <c>bifrost.tenant</c> this way before it calls the result function.
    /// </summary>
    string? TransactionSettingStatement => null;

    /// <summary>
    /// A statement run first in every write transaction (and first on the connection of a set-based
    /// batch, outside a transaction), so that a dead pooled connection shows
    /// before the write's own work starts and the transaction can begin on a new one. Null when the
    /// driver's <c>BeginTransaction</c> already waits for the server's answer (SQL Server, MySQL) or
    /// there is no server (SQLite). PostgreSQL returns one, because Npgsql sends <c>BEGIN</c> only
    /// with the first command. The statement must take no snapshot and hold no lock: a hook may
    /// still set the transaction's isolation level after it.
    /// </summary>
    string? TransactionStartProbe => null;

    /// <summary>
    /// The statement that subscribes the current connection to the notification channel
    /// <paramref name="channel"/> (PostgreSQL <c>LISTEN "channel"</c>, the name quoted through
    /// <see cref="EscapeIdentifier"/>), or null when the database has no notification channels.
    /// Used by <c>schema-reload-channel</c>, whose model-load check refuses a dialect that
    /// answers null.
    /// </summary>
    string? ListenStatement(string channel) => null;

    /// <summary>
    /// True when a column of <paramref name="dataType"/> can be bucketed by
    /// <see cref="DateBucket"/>: a date or date-time type of this engine. False by default,
    /// so a dialect that does not implement bucketing offers no <c>groupByGrain</c> column.
    /// </summary>
    bool SupportsDateGrain(string dataType) => false;

    /// <summary>
    /// The expression that maps <paramref name="columnSql"/> (an already escaped column
    /// reference of <paramref name="dataType"/>) to the first instant of its
    /// <paramref name="grain"/> period: a quarter of 2025-05-14 10:30 is 2025-04-01 00:00,
    /// a week starts on the ISO Monday. The value is bucketed as stored, never shifted through
    /// the session time zone; an offset-carrying type is bucketed on its UTC instant. Null when
    /// <see cref="SupportsDateGrain"/> is false. The grain is an enum and the column a model
    /// column, so no client text reaches the expression.
    /// </summary>
    string? DateBucket(string columnSql, string dataType, DateGrain grain) => null;

    /// <summary>
    /// Generates the ORDER BY, OFFSET, and LIMIT/FETCH clauses for pagination.
    /// SQL Server uses OFFSET/FETCH NEXT syntax (requires ORDER BY).
    /// PostgreSQL, MySQL, and SQLite use LIMIT/OFFSET syntax.
    /// A null limit defaults to 100 rows; a limit of -1 means no limit.
    /// </summary>
    /// <param name="sortColumns">Column expressions to sort by, or null for no explicit ordering.</param>
    /// <param name="offset">Number of rows to skip, or null for 0.</param>
    /// <param name="limit">Maximum rows to return. Null defaults to 100, -1 means unlimited.</param>
    /// <returns>The pagination SQL fragment to append to a SELECT statement.</returns>
    string Pagination(IEnumerable<string>? sortColumns, int? offset, int? limit);

    /// <summary>
    /// A metadata-backed row count for a table when the query has NO filter, or
    /// null to use <c>SELECT COUNT(*)</c>. Only consulted for unfiltered totals:
    /// with any predicate present the count must reflect the predicate, and a
    /// catalog counter cannot. SQL Server overrides this — COUNT(*) scans the
    /// whole table per page (~340ms on 13M rows, re-paid on EVERY page turn),
    /// while the partition catalog answers instantly.
    /// </summary>
    /// <param name="schema">The schema name, or null/empty for the default schema.</param>
    /// <param name="tableName">The table name.</param>
    /// <returns>A complete single-value SELECT statement, or null when the dialect has no fast path.</returns>
    string? UnfilteredCountSql(string? schema, string tableName);

    /// <summary>
    /// Builds a per-parent paged connected-collection query. Each parent gets
    /// its own paged window: a per-parent row number (for offset/limit) and a
    /// per-parent total carried as a column. The window columns are computed at
    /// the join level — where the source (<paramref name="partitionColumns"/>)
    /// and child (<paramref name="orderColumns"/>) columns are directly
    /// available — then an outer SELECT filters on the row number. This keeps
    /// parent A's limit from consuming parent B's rows; a flat global LIMIT
    /// cannot do that.
    ///
    /// All four supported dialects implement the SQL:2003 window functions
    /// (ROW_NUMBER / COUNT OVER) identically, so the default suffices for every
    /// dialect; override only if a dialect needs different syntax.
    /// </summary>
    /// <param name="projection">The inner SELECT column list (source ids + child columns).</param>
    /// <param name="fromAndWhere">The FROM/JOIN/WHERE body (no SELECT, no ORDER BY/LIMIT).</param>
    /// <param name="partitionColumns">Partition-by expressions valid in the inner FROM (parent join-id columns).</param>
    /// <param name="orderColumns">ORDER BY expressions valid in the inner FROM, or null for a stable fallback.</param>
    /// <param name="rowNumberAlias">Alias for the per-parent row number column.</param>
    /// <param name="totalAlias">Alias for the per-parent total column.</param>
    /// <param name="offset">Rows to skip per parent (null → 0).</param>
    /// <param name="limit">Max rows per parent (null → 100 default, -1 → unlimited).</param>
    /// <param name="keepTotalCarriers">When true, a parent whose window keeps no row (a zero
    /// limit, or an offset at or past its row count) keeps its row number 1 anyway, outside
    /// the window, so its total still reaches the reader. The caller must drop every row
    /// outside the window (<see cref="GqlObjectQuery.IsInPagedWindow"/>).</param>
    string ConnectedPaging(
        string projection,
        string fromAndWhere,
        IEnumerable<string> partitionColumns,
        IEnumerable<string>? orderColumns,
        string rowNumberAlias,
        string totalAlias,
        int? offset,
        int? limit,
        bool keepTotalCarriers = false)
    {
        var partition = string.Join(", ", partitionColumns);
        var order = orderColumns?.Any() == true
            ? string.Join(", ", orderColumns)
            : "(SELECT 1)";
        var rn = EscapeIdentifier(rowNumberAlias);
        var total = EscapeIdentifier(totalAlias);
        var window =
            $"SELECT {projection}, ROW_NUMBER() OVER (PARTITION BY {partition} ORDER BY {order}) AS {rn}, " +
            $"COUNT(*) OVER (PARTITION BY {partition}) AS {total} {fromAndWhere}";

        var actualLimit = limit switch { null => 100, -1 => (int?)null, _ => limit };
        // Bounds are summed as long: an offset near int.MaxValue wrapped a 32-bit sum negative,
        // so `offset + 1` admitted every row and dropped the total carriers.
        long actualOffset = offset ?? 0;
        var lower = actualOffset + 1;
        var rnFilter = actualLimit.HasValue
            ? $"{rn} BETWEEN {lower} AND {actualOffset + actualLimit.Value}"
            : $"{rn} >= {lower}";
        if (keepTotalCarriers && actualLimit == 0)
            rnFilter = $"{rn} = 1";
        else if (keepTotalCarriers && lower > 1)
            rnFilter = $"({rnFilter}) OR ({rn} = 1 AND {total} < {lower})";
        return $"SELECT * FROM ({window}) {EscapeIdentifier("p")} WHERE {rnFilter}";
    }

    /// <summary>
    /// Checks client-authored SQL (<c>_rawQuery</c>) before it runs: it must be one
    /// SELECT, lexed with this engine's own quoting and comment rules
    /// (<see cref="Resolvers.RawSqlValidator"/>), so text the engine runs as code
    /// cannot hide inside what a generic lexer reads as a string or comment.
    /// </summary>
    Resolvers.RawSqlValidationResult ValidateReadOnlySql(string sql);

    /// <summary>
    /// Opens the transaction client-authored SQL (<c>_rawQuery</c>) runs in on an open
    /// <paramref name="connection"/>. Where the engine has one, the transaction is
    /// read-only, so the database itself refuses a write the lexical check let through
    /// (a SELECT calling a function that writes). Disposing the scope always rolls back,
    /// which is SQL Server's whole guard: it has no read-only transaction, so its
    /// <see cref="ValidateReadOnlySql"/> also parses the text with ScriptDom.
    /// </summary>
    Task<ReadOnlySqlScope> BeginReadOnlyScopeAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// The prefix character for parameterized query parameters. All dialects use "@".
    /// </summary>
    string ParameterPrefix { get; }

    /// <summary>
    /// The SQL expression to retrieve the last inserted identity value.
    /// SQL Server: SCOPE_IDENTITY(), PostgreSQL: lastval(),
    /// MySQL: LAST_INSERT_ID(), SQLite: last_insert_rowid().
    /// </summary>
    string LastInsertedIdentity { get; }

    /// <summary>
    /// What follows the table reference in an INSERT that supplies no columns, so the
    /// database fills every column from its default or identity. Standard SQL (SQL Server,
    /// PostgreSQL, SQLite): <c> DEFAULT VALUES</c>. MySQL has no such clause and takes
    /// <c>() VALUES()</c>. An empty column list rendered as <c>() VALUES()</c> is a syntax
    /// error everywhere but MySQL.
    /// </summary>
    string EmptyInsertValues => " DEFAULT VALUES";

    /// <summary>
    /// What an INSERT into <paramref name="tableReference"/> (as <see cref="TableReference"/>
    /// renders it) needs to store the value it names for a column the database numbers itself.
    /// The default is nothing: MySQL and SQLite take the value. SQL Server and PostgreSQL's
    /// <c>GENERATED ALWAYS AS IDENTITY</c> refuse it without this.
    /// <para>Only the undo of a delete asks, to put a row back under its old number. An ordinary
    /// insert never does: a client must not gain the choice of a number the database refuses it.</para>
    /// </summary>
    IdentityInsertSyntax IdentityInsert(string tableReference) => IdentityInsertSyntax.None;

    /// <summary>
    /// Generates a LIKE pattern expression using database-specific string concatenation.
    /// SQL Server uses '+', PostgreSQL/SQLite use '||', and MySQL uses CONCAT().
    /// </summary>
    /// <param name="paramName">The parameter name (including prefix) to wrap in the pattern.</param>
    /// <param name="patternType">The type of LIKE pattern (contains, starts with, or ends with).</param>
    /// <returns>A SQL expression for use in a LIKE clause.</returns>
    string LikePattern(string paramName, LikePatternType patternType);

    /// <summary>
    /// Escapes LIKE metacharacters (<c>%</c>, <c>_</c>, the escape character
    /// itself, and dialect extras such as SQL Server's <c>[</c>) inside a value
    /// destined for a <see cref="LikePattern"/> comparison, using backslash as
    /// the escape character. Applied to the bound parameter VALUE (not the SQL
    /// text) for the _contains/_starts_with/_ends_with operator family so the
    /// user's text matches literally; the raw _like/_nlike operators bypass it.
    /// Must be paired with <see cref="LikeEscapeClause"/> in the emitted SQL.
    /// </summary>
    string EscapeLikeValue(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>
    /// The <c>ESCAPE</c> clause (with leading space) declaring backslash as the
    /// LIKE escape character, matching <see cref="EscapeLikeValue"/>. MySQL
    /// overrides it because its string literals themselves treat backslash as
    /// an escape and need it doubled in the SQL text.
    /// </summary>
    string LikeEscapeClause => " ESCAPE '\\'";

    /// <summary>
    /// Renders a case-insensitive LIKE comparison of <paramref name="columnRef"/> against
    /// <paramref name="patternExpression"/> (a <see cref="LikePattern"/> expression over an
    /// escaped parameter), for the <c>_icontains</c> / <c>_istarts_with</c> / <c>_iends_with</c>
    /// operators. The caller appends <see cref="LikeEscapeClause"/>.
    /// <para>The default folds both sides with <c>LOWER()</c>, so the match is case-insensitive
    /// whatever the column's collation (SQL Server <c>_CS_</c> collations, MySQL <c>_bin</c>
    /// collations, SQLite with <c>PRAGMA case_sensitive_like</c>). PostgreSQL overrides it with
    /// <c>ILIKE</c>. SQLite's built-in <c>LOWER()</c> folds ASCII letters only.</para>
    /// </summary>
    string CaseInsensitiveLike(string columnRef, string patternExpression) =>
        $"LOWER({columnRef}) LIKE LOWER({patternExpression})";

    /// <summary>
    /// Decides how a text filter compares a column of collation <paramref name="columnCollation"/>
    /// with the client text <paramref name="comparedText"/>, so that a character the collation
    /// gives no weight (SQL Server's default collation ignores emoji) does not compare as absent.
    /// The default keeps the column's collation: PostgreSQL's deterministic collations and SQLite
    /// compare every character.
    /// <para>Change the collation only when the text holds such a character: a <c>COLLATE</c> on
    /// the column stops an index seek on it.</para>
    /// </summary>
    /// <param name="columnCollation">The column's collation as the schema reader read it, or null when unknown.</param>
    /// <param name="comparedText">Every text value the predicate compares the column with.</param>
    TextComparisonPlan PlanTextComparison(string? columnCollation, IReadOnlyList<string> comparedText)
        => TextComparisonPlan.Unchanged;

    /// <summary>
    /// <paramref name="textExpression"/> compared under <paramref name="collation"/>, a name
    /// <see cref="PlanTextComparison"/> returned: <c>expr COLLATE name</c>.
    /// </summary>
    string CollateText(string textExpression, string collation) => $"{textExpression} COLLATE {collation}";

    /// <summary>
    /// A predicate true when <paramref name="textExpression"/> contains the bound text
    /// <paramref name="parameterReference"/> code unit for code unit, whatever the collation:
    /// the condition a <see cref="TextComparisonPlan.RequiredCharacters"/> entry adds. Only a
    /// dialect whose <see cref="PlanTextComparison"/> returns required characters implements it.
    /// </summary>
    string TextContainsExactly(string textExpression, string parameterReference)
        => throw new NotSupportedException($"{GetType().Name} plans no required characters.");

    /// <summary>
    /// Whether <paramref name="textExpression"/> is empty text, by its length: a collation that gives a character
    /// no weight calls a text of such characters equal to <c>''</c>. Blanks that pad a fixed-length column do not count.
    /// </summary>
    internal string IsEmptyText(string textExpression) => $"{textExpression} = ''";

    /// <summary>
    /// Maps a Directus-style filter operator string to its SQL operator equivalent.
    /// Supported operators: _eq (=), _neq (!=), _lt, _lte, _gt, _gte,
    /// _contains/_like (LIKE), _ncontains/_nlike (NOT LIKE),
    /// _in (IN), _nin (NOT IN), _between (BETWEEN), _nbetween (NOT BETWEEN).
    /// </summary>
    /// <param name="op">The Directus-style operator (e.g., "_eq", "_contains").</param>
    /// <returns>The corresponding SQL operator string.</returns>
    /// <exception cref="Resolvers.BifrostExecutionError">
    /// The operator is not in the supported set (thrown with
    /// <see cref="FilterOperators.InvalidOperatorErrorCode"/> so programmatic callers can
    /// classify it; a silent fallback to <c>=</c> would match the wrong rows).
    /// </exception>
    string GetOperator(string op);

    /// <summary>
    /// Generates a SQL clause that returns the identity value from a mutation statement
    /// using the dialect's native RETURNING syntax (e.g., SQLite's <c>RETURNING rowid AS ID</c>).
    /// Returns null if the dialect does not support RETURNING, in which case the caller
    /// should fall back to a separate <c>SELECT LastInsertedIdentity</c> statement.
    /// </summary>
    /// <returns>
    /// A SQL fragment to append to INSERT/UPSERT statements (e.g., " RETURNING rowid AS ID"),
    /// or null if not supported.
    /// </returns>
    string? ReturningIdentityClause => null;

    /// <summary>
    /// Table-aware variant of <see cref="ReturningIdentityClause"/>: emits the identity
    /// using the table's actual primary-key column(s) so non-sequence primary keys
    /// (uuid, client-supplied values) return their real value instead of relying on the
    /// session's last-inserted-identity (e.g. PostgreSQL's <c>lastval()</c>, which is
    /// only defined after a sequence is touched).
    /// </summary>
    /// <param name="keyColumns">The table's primary-key column names (unescaped).</param>
    /// <returns>
    /// A RETURNING fragment built from the real key column(s), or null to fall back to a
    /// separate <c>SELECT LastInsertedIdentity</c>. The default delegates to the
    /// table-agnostic <see cref="ReturningIdentityClause"/> so dialects opt in by overriding.
    /// </returns>
    string? ReturningIdentityClauseFor(IReadOnlyList<string> keyColumns) => ReturningIdentityClause;

    /// <summary>
    /// True when the value <see cref="ReturningIdentityClauseFor"/> returns for
    /// <paramref name="keyColumns"/> is the inserted row's key column itself (so it identifies
    /// the row whatever fills the key: a sequence, a uuid default, a trigger), rather than a
    /// session identity that names the row only for an identity column. False by default.
    /// </summary>
    bool InsertReturnsKeyColumn(IReadOnlyList<string> keyColumns) => false;

    /// <summary>
    /// The most bound parameters one multi-row <c>INSERT … VALUES (…),(…) RETURNING &lt;keys&gt;</c>
    /// may carry, on an engine that returns that statement's keys one per VALUES row in row
    /// order. Null when the engine cannot (no RETURNING, or no row order), and an insert of many
    /// rows in one statement (a run of inserts in a batch, a <c>delta</c> or <c>DeltaAsync</c>) goes row by row on it
    /// rather than guess which key belongs to which row.
    /// </summary>
    int? OrderedInsertReturningParameterLimit => null;

    /// <summary>
    /// An expression, valid in a <c>SELECT</c> from one table and in its <c>RETURNING</c>, whose value
    /// changes whenever the row is written again in the same transaction, even back to the values it
    /// held; null (the default) where the engine has none. A run of inserts on a table with change
    /// history is recorded together only where it can tell that no trigger wrote a row twice.
    /// </summary>
    string? StoredRowVersionExpression => null;

    /// <summary>
    /// Renders the bound-parameter placeholder for an assignment context (INSERT VALUES /
    /// UPDATE SET) targeting a column of the given SQL type. The default returns the bare
    /// <c>@column</c>. Dialects whose driver binds string values as an explicit text type —
    /// and which therefore get no implicit assignment cast (PostgreSQL: a text-typed bind
    /// parameter is rejected for a <c>timestamptz</c>/<c>uuid</c>/<c>jsonb</c>/… column even
    /// though the equivalent literal succeeds) — override this to append a cast so the value
    /// lands in the column's real type.
    /// </summary>
    /// <param name="columnName">The unescaped column name; sanitized via <see cref="SqlParameterNames.Sanitize"/> to form the parameter name.</param>
    /// <param name="dataType">The column's SQL data type, or null when unknown.</param>
    /// <returns>The placeholder SQL fragment, e.g. <c>@started_at</c> or <c>@started_at::timestamp with time zone</c>.</returns>
    string AssignmentPlaceholder(string columnName, string? dataType)
        => CastParameterReference($"{ParameterPrefix}{SqlParameterNames.Sanitize(columnName)}", dataType);

    /// <summary>
    /// Whether this engine stores a column of <paramref name="dataType"/> as a uuid value, so two
    /// spellings of one uuid address one row. The declared name alone does not say so: SQLite keeps
    /// a column declared <c>UUID</c> as text, where they are two rows. The default is false.
    /// </summary>
    /// <param name="dataType">The column's SQL data type, or null when unknown.</param>
    bool ComparesAsUuid(string? dataType) => false;

    /// <summary>
    /// Casts an already-rendered bound-parameter reference to a column's SQL type when the
    /// dialect's driver would otherwise bind a string value as text — the same problem
    /// <see cref="AssignmentPlaceholder"/> solves for writes, applied to any context that
    /// compares or assigns a parameter (e.g. a WHERE-clause filter <c>week_of = @p0</c>,
    /// which Postgres rejects with "operator does not exist: date = text"). The default
    /// returns the reference unchanged; PostgreSQL overrides it to append <c>::&lt;type&gt;</c>.
    /// </summary>
    /// <param name="placeholder">The full parameter reference, e.g. <c>@p0</c> or <c>@started_at</c>.</param>
    /// <param name="dataType">The target column's SQL data type, or null when unknown (no cast).</param>
    /// <returns>The (possibly cast) parameter reference, e.g. <c>@p0::date</c>.</returns>
    string CastParameterReference(string placeholder, string? dataType) => placeholder;

    /// <summary>
    /// Renders the reference for a <see cref="DateTime"/> parameter compared to a column of
    /// <paramref name="dataType"/>. The default returns it unchanged. SQL Server binds every
    /// <see cref="DateTime"/> as <c>datetime2</c> so a <c>datetime2</c> column compares and
    /// stores it exactly, and casts the parameter back to <c>datetime</c> /
    /// <c>smalldatetime</c> for a column of that type, so the parameter rounds the way the
    /// stored value did and a client's <c>.123</c> still matches.
    /// </summary>
    string DateTimeComparisonReference(string placeholder, string? dataType) => placeholder;

    /// <summary>
    /// Renders the column side of a comparison with <paramref name="value"/>, the counterpart of
    /// the parameter reference (<see cref="CastParameterReference"/> for text,
    /// <see cref="DateTimeComparisonReference"/> for a <see cref="DateTime"/>). The default
    /// returns the column reference unchanged. SQLite stores a datetime as text in whatever
    /// spelling its writer chose, so it rewrites the column to the form it rewrites the value to.
    /// </summary>
    /// <param name="columnReference">The escaped (possibly alias-qualified) column reference.</param>
    /// <param name="dataType">The column's SQL data type, or null when unknown.</param>
    /// <param name="value">The value the column is compared with (its CLR type decides the form).</param>
    string ComparisonColumnReference(string columnReference, string? dataType, object? value) => columnReference;

    /// <summary>
    /// DDL that creates an internal Bifrost table only if it does not already exist,
    /// mapping each <see cref="SqlColumnDefinition"/>'s portable <see cref="SqlColumnKind"/>
    /// to the dialect's concrete storage type. Interpreted dialects emit
    /// <c>CREATE TABLE IF NOT EXISTS</c>; SQL Server (which lacks that form) guards with
    /// an existence check. Concrete dialects supply the real implementation via
    /// <see cref="SqlDialectBase"/>; this default guards against a hand-rolled dialect.
    /// </summary>
    /// <param name="tableReference">The escaped, optionally schema-qualified table reference.</param>
    /// <param name="columns">Column definitions, in order; primary-key columns flagged.</param>
    string CreateTableIfNotExistsSql(string tableReference, IReadOnlyList<SqlColumnDefinition> columns)
        => throw new NotSupportedException("This dialect does not support internal table provisioning.");

    /// <summary>
    /// <c>AVG</c> of a column (or column expression) of database type <paramref name="dataType"/>,
    /// as the dialect computes it exactly: the average of 6 and 7 is 6.5. The default is plain
    /// <c>AVG(expr)</c>, which PostgreSQL, MySQL and SQLite already return as a fraction for an
    /// integer column. SQL Server returns the operand's own type, so its dialect widens an
    /// integer operand first.
    /// </summary>
    /// <param name="operand">The escaped column reference or expression to average.</param>
    /// <param name="dataType">The averaged column's database type, or null when unknown.</param>
    string Average(string operand, string? dataType) => $"AVG({operand})";

    /// <summary>
    /// A query returning one integer: the rows the connection's INSERT, UPDATE and DELETE
    /// statements have changed so far. Null (the default) when the provider's
    /// <c>DbDataReader.RecordsAffected</c> is already right after a statement that changes no
    /// rows. SQLite's is not: after DDL it repeats the count of the connection's last DML
    /// statement, so a raw-SQL run reads this before and after and reports the difference.
    /// </summary>
    string? ChangedRowCountSql => null;

    /// <summary>
    /// The expression that is, in a SELECT directly after an INSERT, UPDATE or DELETE in the same
    /// command, the number of rows that statement changed, without the rows its triggers wrote.
    /// Null (the default) when the count the provider reports (<c>DbCommand.ExecuteNonQuery</c>) is
    /// already that. SQL Server's is not: <c>SET NOCOUNT ON</c> hides it and a trigger's own writes
    /// are added to it.
    /// </summary>
    string? StatementRowCountExpression => null;

    /// <summary>
    /// Whether a column of this type is a row version: bytes the database sets on every write,
    /// which a client reads and filters by as base64. Defaults to false; SQL Server answers true
    /// for <c>rowversion</c> and its synonym <c>timestamp</c>, a date-time on every other engine.
    /// </summary>
    /// <param name="dataType">The column's database data type.</param>
    bool IsRowVersion(string dataType) => false;

    /// <summary>
    /// A predicate true of a stored date that stands for "no date" and reads as null
    /// (<see cref="Resolvers.DbCell"/>), or null (the default) where a column of
    /// <paramref name="dataType"/> holds none. MySQL answers it for its zero date. Filters,
    /// aggregates and pivots ask only for a column whose
    /// <see cref="Model.ColumnDto.MayHoldZeroDate"/> is set.
    /// </summary>
    /// <param name="columnReference">The escaped (possibly alias-qualified) column reference.</param>
    /// <param name="dataType">The column's database data type.</param>
    string? ZeroDatePredicate(string columnReference, string dataType) => null;

    /// <summary>
    /// Whether an UPDATE that matches a row but changes no value in it can report zero rows. False
    /// (the default) where every matched row counts. MySQL's count depends on the connection:
    /// <c>UseAffectedRows=true</c> leaves unchanged rows out.
    /// </summary>
    bool UpdateCountMayOmitUnchangedRows => false;

    /// <summary>
    /// Whether a column of the given database type cannot be materialized directly by
    /// the provider (read as a CLR object) and must be cast to text in the SELECT.
    /// Defaults to false. PostgreSQL returns true for 'USER-DEFINED' types such as
    /// Apache AGE's graphid/agtype, which Npgsql refuses to read as object.
    /// </summary>
    /// <param name="dataType">The column's database data type (e.g. "USER-DEFINED").</param>
    bool RequiresTextCast(string dataType) => false;

    /// <summary>
    /// Whether a column of the given database type and resolved GraphQL type must be
    /// cast to text in the SELECT before GraphQL serialization.
    /// </summary>
    /// <param name="dataType">The column's database data type.</param>
    /// <param name="graphQlType">The resolved GraphQL type without nullability suffix.</param>
    bool RequiresTextCast(string dataType, string graphQlType) => RequiresTextCast(dataType);

    /// <summary>
    /// Wraps a (already-escaped) column expression in a cast to the dialect's text type.
    /// Used together with <see cref="RequiresTextCast(string, string)"/> to read otherwise-unreadable
    /// columns as strings. Default uses ANSI CAST(expr AS varchar); providers can
    /// override with dialect-specific text extraction.
    /// </summary>
    string TextCast(string columnExpression) => $"CAST({columnExpression} AS varchar)";

    /// <summary>
    /// Wraps a column expression in a data-type-aware cast to text. Dialects can
    /// override this when some types need different text extraction than the default.
    /// </summary>
    string TextCast(string columnExpression, string dataType) => TextCast(columnExpression);

    /// <summary>
    /// Table hint placed immediately after the table reference in a SELECT's FROM clause
    /// when the read must take an update (write-intent) lock on the selected row for the
    /// rest of the current transaction. Used by the change-history before-image capture
    /// read: under READ COMMITTED a plain SELECT releases its lock immediately, so a
    /// concurrent transaction could commit between the pre-image read and the UPDATE it
    /// precedes — the trail would then attribute the other writer's changes to this actor
    /// and record a 'before' that disagrees with the actual pre-write state.
    ///
    /// Per-dialect forms (a dialect uses EITHER the hint OR the clause, never both):
    /// <list type="bullet">
    ///   <item>SQL Server: <c>" WITH (UPDLOCK)"</c> — T-SQL locks via table hints, which
    ///     sit after the FROM table reference, not at the end of the statement.</item>
    ///   <item>PostgreSQL / MySQL: empty — they lock via the trailing
    ///     <see cref="UpdateLockClause"/> instead.</item>
    ///   <item>SQLite: empty — write locking is whole-database, so the transaction that
    ///     opened with BEGIN already serializes concurrent writers; a row lock adds
    ///     nothing.</item>
    /// </list>
    /// Includes its leading space (matching <see cref="LikeEscapeClause"/>) so an empty
    /// value composes to exactly the unlocked statement.
    /// </summary>
    string UpdateLockTableHint => "";

    /// <summary>
    /// Whether trailing spaces in a fixed-length character column (<c>CHAR</c>) are padding and not part of the value.
    /// SQLite has no such type and keeps the text as it was written.
    /// </summary>
    internal bool PadsFixedLengthText => true;

    /// <summary>
    /// Table hint for a locked read of a whole child SET (tree sync's child-collection
    /// read: every row whose foreign key is one of the synced parents), which must also
    /// keep a NEW child out of that set until the transaction ends. Defaults to
    /// <see cref="UpdateLockTableHint"/>.
    /// <list type="bullet">
    ///   <item>SQL Server: <c>" WITH (UPDLOCK, HOLDLOCK)"</c>. UPDLOCK alone locks only the
    ///     rows read, and a concurrent child INSERT's foreign-key check takes a shared lock
    ///     on the parent, which an update lock does not block, so the insert lands inside
    ///     the sync. HOLDLOCK adds key-range locks over the range the read scanned, which the
    ///     insert's range-insert lock waits on. That range is the plan's: an index seek on the
    ///     foreign key locks that parent's key range; a scan (no such index, or a table small
    ///     enough that the optimizer prefers one) locks the whole child table, and every child
    ///     insert on that table waits for the sync.</item>
    ///   <item>PostgreSQL / MySQL: unchanged (empty; <see cref="UpdateLockClause"/>). On
    ///     PostgreSQL the parent's FOR UPDATE already blocks the insert's key-share
    ///     foreign-key check.</item>
    /// </list>
    /// Includes its leading space, like <see cref="UpdateLockTableHint"/>.
    /// </summary>
    string ChildSetLockTableHint => UpdateLockTableHint;

    /// <summary>
    /// Locking clause appended after the WHERE clause when the read must take an update
    /// lock — the counterpart of <see cref="UpdateLockTableHint"/> for dialects that lock
    /// via a statement suffix. PostgreSQL and MySQL emit <c>" FOR UPDATE"</c>; SQL Server
    /// (hint-based) and SQLite (whole-database write locking) emit nothing. Includes its
    /// leading space; empty composes to exactly the unlocked statement.
    /// </summary>
    string UpdateLockClause => "";

    /// <summary>
    /// Table hint for a locked read of a row a write REFERENCES (a foreign-key parent whose
    /// tenancy the write checks), held until the transaction ends. The check needs the parent to
    /// stay as read until the write commits, not to exclude other writers that reference the
    /// same parent, so a dialect should take the weakest lock that keeps that.
    /// Defaults to <see cref="UpdateLockTableHint"/>; SQL Server keeps <c>UPDLOCK</c>, because a
    /// held shared lock there turns two writers that later update the same parent into a
    /// lock-conversion deadlock. Use with <see cref="ReferenceLockClause"/>.
    /// </summary>
    string ReferenceLockTableHint => UpdateLockTableHint;

    /// <summary>
    /// Locking clause for a read of a row a write REFERENCES (see
    /// <see cref="ReferenceLockTableHint"/>). <paramref name="keyColumnsOnly"/> is true when the
    /// only thing that must not change is the row's existence and its key columns (the checked
    /// value is part of the parent's primary key); false when a non-key column (a tenant column
    /// that is not part of the key) must not change either. Defaults to
    /// <see cref="UpdateLockClause"/>.
    /// <list type="bullet">
    ///   <item>PostgreSQL: <c>" FOR KEY SHARE"</c> (the lock its own foreign-key check takes),
    ///     else <c>" FOR SHARE"</c>. Neither conflicts with another writer's, so writes that
    ///     reference one parent run side by side instead of queueing on it.</item>
    ///   <item>MySQL: <c>" FOR SHARE"</c> either way, the shared lock InnoDB's own foreign-key
    ///     check holds on the parent.</item>
    ///   <item>SQL Server, SQLite: empty (see <see cref="ReferenceLockTableHint"/>).</item>
    /// </list>
    /// Includes its leading space; empty composes to exactly the unlocked statement.
    /// </summary>
    string ReferenceLockClause(bool keyColumnsOnly) => UpdateLockClause;

    /// <summary>
    /// Table hint for a queue-claim read: take an update lock on each row read and skip rows
    /// another transaction has locked, instead of waiting for them. SQL Server emits
    /// <c>" WITH (UPDLOCK, READPAST, ROWLOCK)"</c>; dialects that lock with a statement suffix
    /// use <see cref="SkipLockedClause"/> instead. Includes its leading space; empty composes to
    /// the plain read. The CDC outbox dispatcher claims rows with it.
    /// </summary>
    string SkipLockedTableHint => "";

    /// <summary>
    /// Statement suffix for a queue-claim read, the counterpart of
    /// <see cref="SkipLockedTableHint"/>: PostgreSQL and MySQL 8 emit
    /// <c>" FOR UPDATE SKIP LOCKED"</c>; SQL Server (hint-based) and SQLite (one writer at a
    /// time) emit nothing. Includes its leading space.
    /// </summary>
    string SkipLockedClause => "";

    /// <summary>
    /// Table hint for a read that takes the committed rows only and passes over a row another
    /// transaction is writing, instead of waiting for it. SQL Server emits
    /// <c>" WITH (READCOMMITTEDLOCK, READPAST)"</c>, which holds with and without
    /// READ_COMMITTED_SNAPSHOT; the other dialects' plain reads never wait for a writer. Includes
    /// its leading space.
    /// </summary>
    string CommittedRowsTableHint => "";

    /// <summary>
    /// SQL expression for the database server's current UTC time, comparable with a UTC
    /// timestamp column. SQL Server emits <c>SYSUTCDATETIME()</c>, PostgreSQL
    /// <c>CURRENT_TIMESTAMP</c> (for <c>TIMESTAMPTZ</c>), MySQL <c>UTC_TIMESTAMP(6)</c> and SQLite
    /// <c>datetime('now')</c>. The CDC outbox dispatcher stamps and compares row claims with it,
    /// so hosts whose clocks disagree still agree on when a claim lapses.
    /// </summary>
    string UtcNowSql => "CURRENT_TIMESTAMP";

    /// <summary>
    /// SQL expression for <see cref="UtcNowSql"/> plus a whole number of seconds. The seconds
    /// come from the engine, never from a client.
    /// </summary>
    string UtcNowPlusSecondsSql(int seconds) => $"(CURRENT_TIMESTAMP + INTERVAL '{seconds}' SECOND)";

    /// <summary>
    /// The statement that opens an explicit transaction, emitted directly as SQL
    /// on the connection (rather than the ADO.NET DbTransaction API) so the
    /// transaction boundary is visible in the generated SQL. SQL Server uses
    /// <c>BEGIN TRANSACTION;</c>; PostgreSQL, MySQL, and SQLite use <c>BEGIN;</c>.
    /// </summary>
    string BeginTransactionSql => "BEGIN TRANSACTION;";

    /// <summary>The statement that commits the current transaction.</summary>
    string CommitTransactionSql => "COMMIT;";

    /// <summary>The statement that rolls back the current transaction.</summary>
    string RollbackTransactionSql => "ROLLBACK;";

    /// <summary>
    /// Lowers a <c>_search</c> (full-text) operator into this engine's native full-text
    /// predicate. Deliberately has NO default implementation — unlike
    /// <see cref="ConnectedPaging"/> (whose default is legitimate precisely because all
    /// four engines implement SQL:2003 window functions identically), the four engines'
    /// full-text facilities disagree completely (SQL Server <c>CONTAINS</c>, PostgreSQL
    /// <c>to_tsvector @@ tsquery</c>, MySQL <c>MATCH … AGAINST</c>, SQLite FTS5
    /// <c>MATCH</c>). A shared default would either pick one engine's syntax (broken on
    /// the other three) or silently emit a non-searching predicate; forcing every dialect
    /// to override makes "a new dialect forgot to implement search" a compile error rather
    /// than a runtime data-leak or a silent no-op.
    ///
    /// Contract for implementers:
    /// <list type="bullet">
    ///   <item>Reference ONLY <see cref="FtsPredicateRequest.ColumnNames"/> (schema-derived,
    ///     validated) in the emitted SQL — never client-supplied identifiers.</item>
    ///   <item>Bind every term's VALUE through <see cref="FtsPredicateRequest.Parameters"/>;
    ///     emit only parameter placeholders in the SQL text. The engines' query grammars
    ///     (tsquery, FTS5 MATCH, CONTAINS conditions, boolean-mode AGAINST) are injectable
    ///     even as text, so a term is neutralized at the VALUE level (e.g. wrapped as a
    ///     quoted phrase, or fed through a plain-text query builder such as
    ///     <c>plainto_tsquery</c>) — never by concatenating it into SQL.</item>
    ///   <item>Honor the ONE pinned semantic (see <see cref="FilterOperators.Search"/>):
    ///     AND across terms, contiguous match for phrase terms, case-insensitive — rather
    ///     than falling through to the engine's native default (which differs per engine).</item>
    ///   <item>Throw <see cref="Resolvers.BifrostExecutionError"/> with an actionable message naming
    ///     the required full-text index/prerequisite when the predicate cannot be formed.</item>
    /// </list>
    /// </summary>
    ParameterizedSql SearchPredicate(FtsPredicateRequest request);

    /// <summary>
    /// Lowers a dialect-agnostic <see cref="SqlExpr"/> tree into this dialect's concrete,
    /// PARAMETERIZED SQL fragment, binding every literal/parameter value into
    /// <paramref name="parameters"/> and returning only the SQL text (with parameter
    /// placeholders). The concrete Template-Method implementation lives on
    /// <see cref="SqlDialectBase"/> so all four shipped dialects inherit Fn/Case/Cast/Concat
    /// lowering for free; this interface default guards a hand-rolled dialect (mirroring
    /// <see cref="CreateTableIfNotExistsSql"/>).
    ///
    /// Trust boundary: a <see cref="SqlExpr.Col"/> is validated against
    /// <paramref name="table"/>'s real columns, and a <see cref="SqlExpr.Fn"/> against the
    /// closed function allow-list; an unknown column or function fails fast with an
    /// actionable <see cref="Resolvers.BifrostExecutionError"/> naming the offending symbol.
    /// No client-supplied identifier or literal ever reaches the SQL string as raw text.
    /// </summary>
    /// <param name="expr">The expression tree to lower.</param>
    /// <param name="table">The table whose columns a <see cref="SqlExpr.Col"/> must reference.</param>
    /// <param name="parameters">The parameter collection every literal/param value binds into.</param>
    /// <param name="tableAlias">The alias <paramref name="table"/> carries in the enclosing query
    /// (e.g. <c>b</c> for a joined table); every column reference is qualified with it. Null for an
    /// unaliased root select.</param>
    /// <returns>The parameterized SQL fragment (e.g. <c>CASE UPPER("Name") WHEN @p0 THEN ... END</c>).</returns>
    string LowerExpression(SqlExpr expr, IDbTable table, SqlParameterCollection parameters, string? tableAlias = null)
        => throw new NotSupportedException("This dialect does not support SqlExpr lowering.");

    /// <summary>
    /// The SQL text of a row's S3 object-key suffix: each primary-key segment rendered as
    /// <see cref="Storage.S3ObjectKeyMap"/> renders it in C# (byte for byte), joined with
    /// <c>/</c> by this dialect's own concatenation, and collated so comparisons and
    /// ORDER BY run in binary order. The text is percent-encoded ASCII, so binary order is
    /// S3's UTF-8 key order on every engine, including SQL Server's UTF-16 <c>_BIN2</c>.
    /// The expression carries no parameters and no client text: its only inputs are the
    /// escaped column references in <paramref name="segments"/>.
    /// </summary>
    /// <param name="segments">The key columns in declared key order, already escaped and table-qualified.</param>
    string ObjectKeyExpression(IReadOnlyList<ObjectKeySegmentColumn> segments)
        => throw new NotSupportedException("This dialect does not compute object keys in SQL.");

    /// <summary>
    /// Why <see cref="ObjectKeyExpression"/> cannot render <paramref name="segments"/> byte for
    /// byte, or null when it can. Decided by the declared key column types, without touching
    /// the database, so a caller picks its listing strategy before it builds a query. Never
    /// throws for a type.
    /// </summary>
    string? ObjectKeyRefusal(IReadOnlyList<ObjectKeySegmentColumn> segments)
        => "This dialect does not compute object keys in SQL.";
}
