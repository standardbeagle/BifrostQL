using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Utils;

namespace BifrostQL.Ngsql;

/// <summary>
/// PostgreSQL dialect implementation.
/// Uses double-quote identifiers ("name"), LIMIT/OFFSET pagination,
/// '||' for string concatenation, and lastval() for last inserted identity.
/// </summary>
public sealed class PostgresDialect : StandardConcatDialectBase
{
    private static readonly RawSqlValidator RawSqlValidator = new(RawSqlLexicon.Postgres);

    /// <inheritdoc />
    /// <remarks>
    /// PostgreSQL has one two-argument <c>ROUND</c>, <c>round(numeric, integer)</c>, and neither a
    /// <c>bigint</c> count nor a binary float value converts to those implicitly. The count is
    /// always cast. A float value is cast to <c>numeric</c> and the result back to
    /// <c>double precision</c>, so the call answers in the type it was given.
    /// </remarks>
    private protected override string RenderCall(string name, SqlExpr.Fn fn, IDbTable table, IReadOnlyList<string> args)
    {
        if (fn.Name != "ROUND" || args.Count != 2)
            return base.RenderCall(name, fn, table, args);

        var isFloat = IsBinaryFloat(fn.Args[0], table);
        var value = isFloat ? $"CAST({args[0]} AS numeric)" : args[0];
        var call = base.RenderCall(name, fn, table, new[] { value, $"CAST({args[1]} AS integer)" });
        return isFloat ? $"CAST({call} AS double precision)" : call;
    }

    // COALESCE of a float and any other number is a float; ABS and ROUND answer in their
    // value's type.
    private static bool IsBinaryFloat(SqlExpr expr, IDbTable table) => expr switch
    {
        SqlExpr.Col col => table.ColumnLookup.TryGetValue(col.Name, out var column)
            && StringNormalizer.NormalizeType(column.EffectiveDataType) is "real" or "double precision" or "float4" or "float8",
        SqlExpr.Fn { Name: "ABS" or "ROUND" } fn => IsBinaryFloat(fn.Args[0], table),
        SqlExpr.Fn { Name: "COALESCE" } fn => fn.Args.Any(arg => IsBinaryFloat(arg, table)),
        _ => false,
    };

    /// <inheritdoc />
    /// <remarks>PostgreSQL: a set-returning function (<c>RETURNS TABLE</c> or <c>RETURNS SETOF</c>), which may write when declared <c>VOLATILE</c>.</remarks>
    public override string? TableFunctionSelect(string schema, string functionName, IReadOnlyList<string> parameterReferences)
        => SelectFromTableFunction(schema, functionName, parameterReferences);

    /// <inheritdoc />
    /// <remarks>PostgreSQL: <c>pg_proc.pronargs</c> (input parameters only; a <c>RETURNS TABLE</c>
    /// column is not one) and <c>pronargdefaults</c>.</remarks>
    public override string? FunctionArityQuery =>
        "SELECT p.pronargs::int AS total, p.pronargdefaults::int AS defaults FROM pg_catalog.pg_proc p " +
        "JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema AND p.proname = @name";

    /// <inheritdoc />
    public override string? TransactionSettingStatement => "SELECT set_config(@setting_name, @setting_value, true)";

    /// <inheritdoc />
    /// <remarks>A utility statement, not a <c>SELECT</c>: a query takes the snapshot after which
    /// PostgreSQL refuses <c>SET TRANSACTION ISOLATION LEVEL</c>.</remarks>
    public override string? TransactionStartProbe => "SHOW transaction_isolation";

    /// <inheritdoc />
    public override string? ListenStatement(string channel) => $"LISTEN {EscapeIdentifier(channel)}";

    /// <inheritdoc />
    /// <remarks>PostgreSQL: <c>date</c>, <c>timestamp</c> and <c>timestamptz</c> in any spelling.</remarks>
    public override bool SupportsDateGrain(string dataType)
        => StringNormalizer.NormalizeType(dataType) is "date" or "timestamp" or "timestamptz"
            or "timestamp with time zone" or "timestamp without time zone";

    /// <inheritdoc />
    /// <remarks>
    /// <c>date_trunc</c> over a <c>timestamp</c> (whose <c>week</c> is the ISO Monday week). A
    /// <c>timestamptz</c> is first read <c>AT TIME ZONE 'UTC'</c>, so the session's
    /// <c>TimeZone</c> setting never moves a value into another period.
    /// </remarks>
    public override string? DateBucket(string columnSql, string dataType, DateGrain grain)
    {
        if (!SupportsDateGrain(dataType))
            return null;
        var value = StringNormalizer.NormalizeType(dataType) is "timestamptz" or "timestamp with time zone"
            ? $"({columnSql} AT TIME ZONE 'UTC')"
            : $"CAST({columnSql} AS timestamp)";
        return $"date_trunc('{DateGrains.GraphQlName(grain)}', {value})";
    }

    /// <inheritdoc />
    public override RawSqlValidationResult ValidateReadOnlySql(string sql) => RawSqlValidator.Validate(sql);

    /// <inheritdoc />
    /// <remarks><c>SET TRANSACTION READ ONLY</c>: PostgreSQL refuses every write, including
    /// <c>nextval()</c> and writes inside a called function, for the rest of the transaction.</remarks>
    public override async Task<ReadOnlySqlScope> BeginReadOnlyScopeAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scope = new ReadOnlySqlScope(transaction);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SET TRANSACTION READ ONLY";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    /// <summary>Shared singleton instance.</summary>
    public static readonly PostgresDialect Instance = new();

    // `RETURNING id AS ID` assumes every table's identity column is literally
    // called `id`, which is wrong for the common `<table>_id` Postgres
    // convention. Drop the appended RETURNING clause and let the resolver
    // fall back to `SELECT lastval() ID`, which returns the sequence value
    // produced by the most recent INSERT in this session.
    public PostgresDialect() : base('"', "lastval()", null)
    {
    }

    // Npgsql sends DateTime/DateOnly/DateTimeOffset MinValue as -infinity and MaxValue as
    // infinity (unless the process sets Npgsql.DisableDateTimeInfinityConversions), so a year-0001
    // key a front door decoded to DateTime.MinValue found nothing and a write stored -infinity.
    static PostgresDialect()
    {
        DbParameterBinder.AdaptParameters(typeof(Npgsql.NpgsqlParameter), BindRangeEdgesAsText);
        // `bigint = text` has no operator. Undeclared, the parameter takes the type it is compared with.
        DbParameterBinder.BindUntypedTextWith(typeof(Npgsql.NpgsqlParameter),
            parameter => ((Npgsql.NpgsqlParameter)parameter).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown);
    }

    /// <summary>
    /// Rebinds a year-0001 or year-9999 temporal value as the text PostgreSQL reads as that value,
    /// with no declared type, so the server types it from its context (the column it is assigned
    /// to or compared with, or an explicit cast). PostgreSQL stores microseconds, so MaxValue's
    /// last tick is truncated as Npgsql truncates every other value.
    /// </summary>
    internal static void BindRangeEdgesAsText(System.Data.Common.DbParameter parameter)
    {
        var text = parameter.Value switch
        {
            DateTime dt when dt == DateTime.MinValue => "0001-01-01 00:00:00" + (dt.Kind == DateTimeKind.Utc ? "+00" : ""),
            DateTime dt when dt == DateTime.MaxValue => "9999-12-31 23:59:59.999999" + (dt.Kind == DateTimeKind.Utc ? "+00" : ""),
            DateOnly d when d == DateOnly.MinValue => "0001-01-01",
            DateOnly d when d == DateOnly.MaxValue => "9999-12-31",
            DateTimeOffset o when o == DateTimeOffset.MinValue => "0001-01-01 00:00:00+00",
            DateTimeOffset o when o == DateTimeOffset.MaxValue => "9999-12-31 23:59:59.999999+00",
            _ => null,
        };
        if (text is null || parameter is not Npgsql.NpgsqlParameter npgsql)
            return;
        npgsql.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown;
        npgsql.Value = text;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Postgres locks a selected row with the standard trailing <c>FOR UPDATE</c> clause,
    /// held until the transaction ends. The change-history before-image read uses it so a
    /// concurrent writer blocks instead of committing between the pre-image read and the
    /// UPDATE it precedes.
    /// </remarks>
    public override string UpdateLockClause => " FOR UPDATE";

    /// <inheritdoc />
    /// <remarks>
    /// <c>FOR KEY SHARE</c> blocks a delete or a key change of the parent, the lock Postgres's own
    /// foreign-key check takes; <c>FOR SHARE</c> also blocks any update of it, for a checked
    /// non-key column. Neither conflicts with another reader of the same parent, so two writes
    /// that reference one row (every row of a tenant references its account) do not queue on it,
    /// and cannot deadlock on it.
    /// </remarks>
    public override string ReferenceLockClause(bool keyColumnsOnly) => keyColumnsOnly ? " FOR KEY SHARE" : " FOR SHARE";

    /// <inheritdoc />
    public override string SkipLockedClause => " FOR UPDATE SKIP LOCKED";

    /// <inheritdoc />
    public override string UtcNowSql => "CURRENT_TIMESTAMP";

    /// <inheritdoc />
    public override string UtcNowPlusSecondsSql(int seconds) => $"(CURRENT_TIMESTAMP + INTERVAL '{seconds} seconds')";

    /// <inheritdoc />
    /// <remarks>
    /// For a single-column primary key, RETURNING the real key column makes the insert
    /// work for ANY key type — serial/bigserial, uuid (server-default gen_random_uuid()),
    /// or a client-supplied value — because it reads the row's own key rather than the
    /// session's <c>lastval()</c>, which is only defined when a sequence was advanced and
    /// throws "lastval is not yet defined in this session" for uuid/non-sequence keys.
    ///
    /// A composite (or absent) primary key can't be projected into the single scalar identity
    /// the caller reads via ExecuteScalar, so the insert returns <c>NULL</c> as its identity:
    /// the written key columns name the row (<c>MutationCommandExecutor.InsertedKey</c>). It
    /// must not fall back to <c>lastval()</c>: on a session that has advanced no sequence that
    /// throws "lastval is not yet defined in this session", so the insert failed with
    /// <c>DATABASE_ERROR</c>, and on a pooled session that has, it returns some other table's
    /// sequence value.
    /// </remarks>
    public override string? ReturningIdentityClauseFor(IReadOnlyList<string> keyColumns)
    {
        if (keyColumns.Count != 1)
            return " RETURNING NULL AS ID";
        return $" RETURNING {EscapeIdentifier(keyColumns[0])} AS ID";
    }

    /// <inheritdoc />
    /// <remarks>PostgreSQL: the clause lifts <c>GENERATED ALWAYS</c> and changes nothing for a
    /// <c>GENERATED BY DEFAULT</c> or serial column, so the model need not tell them apart.</remarks>
    public override IdentityInsertSyntax IdentityInsert(string tableReference) => new() { BeforeValues = " OVERRIDING SYSTEM VALUE" };

    /// <inheritdoc />
    /// <remarks>A single-column key is returned by <see cref="ReturningIdentityClauseFor"/> itself.</remarks>
    public override bool InsertReturnsKeyColumn(IReadOnlyList<string> keyColumns) => keyColumns.Count == 1;

    /// <inheritdoc />
    /// <remarks>
    /// PostgreSQL's wire protocol carries at most 65535 parameters per statement, and a
    /// multi-row <c>INSERT … VALUES … RETURNING</c> returns its rows in VALUES order (the
    /// order Npgsql's and EF Core's batched inserts map keys by).
    /// </remarks>
    public override int? OrderedInsertReturningParameterLimit => 65535;

    /// <inheritdoc />
    /// <remarks>
    /// Every update stores a new row version at a new place (<c>ctid</c>), in another partition's
    /// table perhaps (<c>tableoid</c>), and no place is reused while the transaction that wrote it runs.
    /// </remarks>
    public override string? StoredRowVersionExpression => "tableoid::text || ctid::text";

    /// <summary><see cref="StoredRowVersionExpression"/> of the table under <paramref name="alias"/>.</summary>
    internal static string StoredRowVersionOf(string alias) => $"{alias}.tableoid::text || {alias}.ctid::text";

    /// <inheritdoc />
    public override bool ComparesAsUuid(string? dataType) => StringNormalizer.NormalizeType(dataType) is "uuid";

    /// <inheritdoc />
    /// <remarks>
    /// Npgsql binds a CLR string parameter as an explicit <c>text</c> type. Postgres
    /// applies a cast to an <em>unknown</em>-typed literal but NOT to a text-typed bind
    /// parameter, so <c>SET started_at = $1</c> (assignment) and <c>week_of = $1</c>
    /// (comparison) both fail with a string value ("expression is of type text" /
    /// "operator does not exist: date = text") even though the equivalent literal succeeds.
    /// Casting the reference to the column's type (<c>$1::date</c>) restores the literal-like
    /// behavior. Drives both <see cref="ISqlDialect.AssignmentPlaceholder"/> (writes) and
    /// WHERE-clause filter parameters (reads).
    ///
    /// A comparison asks only for a value that binds as text: casting a number would round it
    /// into the column's type, so <c>$1::integer</c> with 2.4 finds row 2.
    /// <c>DbParameterBinder.ComparisonPlaceholder</c> holds that rule.
    ///
    /// Uses an allow-list of types that (a) genuinely need the cast — Postgres won't
    /// implicitly compare/assign them against a text parameter — and (b) name a real
    /// Postgres type. Anything else stays bare: string types (text/varchar) compare to a
    /// text parameter fine, and an unrecognised type name (e.g. a model carrying the
    /// SqlServer-style <c>nvarchar</c> for a column that is really <c>text</c> in PG) must
    /// NOT be emitted as <c>::nvarchar</c> — that raises 42704 "type does not exist".
    /// Array casts are emitted when the reader resolved a known scalar element type (<c>text[]</c>)
    /// or named the column's own array type from the catalog (<c>"public"."_citext"</c>, an array
    /// of an extension type or an enum, through the quoted branch below); a bare ARRAY with no
    /// catalog name stays bare because its cast target is unknown.
    /// The cast target is the normalized type, which for these entries is always valid PG
    /// syntax (e.g. <c>timestamp with time zone</c>, <c>uuid</c>, <c>jsonb</c>).
    /// </remarks>
    public override string CastParameterReference(string placeholder, string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
            return placeholder;

        // A user-defined column type (ColumnDto.ParameterDataType: an enum such as
        // "public"."order_side", or an array of an extension type such as "public"."_citext",
        // already quoted from the catalog). Postgres has no implicit cast from a text parameter
        // to either, so without this the write fails with "column is of type order_side but
        // expression is of type text" (42804).
        if (dataType[0] == '"')
            return $"{placeholder}::{dataType}";

        var t = StringNormalizer.NormalizeType(dataType);
        // A char(n) value is read back padded, and against a text parameter the column loses its padding while
        // the parameter keeps it. The cast names bpchar: character without a length is char(1).
        if (t is "character" or "bpchar")
            return $"{placeholder}::bpchar";
        return NeedsParameterCast(t) ? $"{placeholder}::{t}" : placeholder;
    }

    /// <summary>
    /// Whether a text-bound parameter must be cast to compare against / assign to a column
    /// of this (normalized) Postgres type. Restricted to real PG type names so the cast is
    /// always valid SQL; unknown/string/user-defined/unresolved array types stay bare.
    /// </summary>
    internal static bool NeedsParameterCast(string normalizedType) =>
        IsTemporalType(normalizedType)
        || normalizedType is "uuid"
            or "json" or "jsonb"
            or "boolean" or "bool"
            or "smallint" or "integer" or "int" or "int2" or "int4" or "int8" or "bigint"
            or "numeric" or "decimal" or "real" or "double precision" or "float4" or "float8"
             or "money" or "bytea" or "inet" or "cidr" or "macaddr" or "macaddr8"
            // Text-input types with no implicit cast from a text parameter: a write of the
            // client's string failed "column is of type xml but expression is of type text".
            // (Not bit: information_schema reports bit(n) as "bit", and $1::bit is bit(1).)
            or "xml" or "point" or "line" or "lseg" or "box" or "path" or "polygon" or "circle"
            or "bit varying" or "varbit" or "tsvector" or "tsquery"
        || IsKnownArrayType(normalizedType);

    private static bool IsKnownArrayType(string type) => type switch
    {
        "text[]" or "smallint[]" or "integer[]" or "bigint[]" or "boolean[]"
            or "real[]" or "double precision[]" or "numeric[]" or "uuid[]" => true,
        _ => false,
    };

    /// <inheritdoc />
    /// <remarks>
    /// information_schema reports custom types (Apache AGE's graphid/agtype, and any
    /// other user-defined type) as data_type 'USER-DEFINED'. Npgsql cannot read these
    /// as object, so they are cast to text in the SELECT and surfaced as GraphQL String.
    /// Temporal and other non-character PostgreSQL values that resolve to GraphQL String
    /// are also cast so GraphQL receives an actual CLR string, not a provider-specific
    /// CLR value such as DateTime, Guid, IPAddress, or TimeSpan.
    /// <para>A character type is never cast, including an extension one named by its
    /// catalog type (<c>"public"."citext"</c>, the name a filter passes): a pattern then
    /// compares as the column does, so <c>_contains</c> on a <c>citext</c> column stays
    /// case-insensitive (X-22). The read projection passes <c>USER-DEFINED</c>, which
    /// still casts.</para>
    /// </remarks>
    public override bool RequiresTextCast(string dataType) =>
        RequiresTextCast(dataType, PostgresTypeMapper.Instance.GetGraphQlType(dataType));

    /// <inheritdoc />
    public override bool RequiresTextCast(string dataType, string graphQlType)
    {
        var t = StringNormalizer.NormalizeType(dataType);
        // bytea is read as its bytes, which every door writes as base64 like any other
        // engine's binary column; a text cast rendered PostgreSQL's \x hex instead.
        if (t is "json" or "jsonb" or "bytea")
            return false;

        if (IsTemporalType(t) || t is "user-defined")
            return true;

        if (IsCharacterTypeName(dataType))
            return false;

        return string.Equals(graphQlType, "String", StringComparison.Ordinal)
            && !IsNativeStringType(t);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Uses format('%s', expr) rather than expr::text. The ::text cast only works on
    /// scalar agtype — a non-scalar agtype map/list (Apache AGE node/edge properties)
    /// raises "agtype argument must resolve to a scalar value". format('%s', ...) routes
    /// through the type's output function, which serializes graphid, scalar agtype, and
    /// agtype maps/lists alike (and leaves ordinary types unchanged).
    /// <para>format renders a NULL argument as an empty string, so NULL is passed through
    /// explicitly: without the guard every NULL uuid, bytea, enum, date or timestamp read as "".</para>
    /// </remarks>
    public override string TextCast(string columnExpression) =>
        $"CASE WHEN {columnExpression} IS NULL THEN NULL ELSE format('%s', {columnExpression}) END";

    /// <inheritdoc />
    /// <remarks>PostgreSQL's <c>ILIKE</c> folds case under the database's locale, so it needs no <c>LOWER()</c>.</remarks>
    public override string CaseInsensitiveLike(string columnRef, string patternExpression) =>
        $"{columnRef} ILIKE {patternExpression}";

    /// <inheritdoc />
    /// <remarks>
    /// A column the read projection casts to text (temporal types through
    /// <c>to_jsonb</c>, uuid, money, enums, …) is keyed by that very projection.
    /// Native types: integers and numeric by their text (numeric keeps its scale, as the
    /// CLR decimal does), boolean as <c>True</c>/<c>False</c>, <c>char(n)</c> through
    /// <c>format</c> (a cast to text would strip the padding Npgsql returns), and floats
    /// from PostgreSQL's shortest round-trip text (12+, <c>extra_float_digits</c> &gt; 0,
    /// which Npgsql sets) re-laid out in .NET notation, and bytea as base64.
    /// </remarks>
    protected override KeySegmentText RenderKeySegment(ObjectKeySegmentColumn segment)
    {
        var x = segment.ColumnExpression;
        var type = KeyTypeName(segment);
        if (segment.ReadsAsText)
            return type == "uuid" ? KeySegmentText.Ascii(segment.ReadExpression) : KeySegmentText.AnyText(segment.ReadExpression);

        switch (type)
        {
            case "smallint" or "integer" or "int" or "bigint" or "int2" or "int4" or "int8"
                or "smallserial" or "serial" or "bigserial":
                return KeySegmentText.Ascii($"CAST({x} AS text)");
            case "boolean" or "bool":
                return KeySegmentText.Ascii($"CASE WHEN {x} THEN 'True' ELSE 'False' END");
            case "numeric" or "decimal":
                return ClrDecimalText(segment, $"CAST({x} AS text)");
            case "real" or "float4":
                return KeySegmentText.Ascii(DotNetFloatText($"CAST({x} AS text)", single: true), ".+");
            case "double precision" or "float8":
                return KeySegmentText.Ascii(DotNetFloatText($"CAST({x} AS text)", single: false), ".+");
            case "character varying" or "varchar" or "text" or "name" or "citext":
                return KeySegmentText.AnyText($"CAST({x} AS text)");
            case "character" or "char" or "bpchar":
                return KeySegmentText.AnyText($"format('%s', {x})");
            case "bytea":
                // Base64 as the reader writes a byte[]; encode() breaks lines every 76 chars.
                return KeySegmentText.Ascii($"replace(encode({x}, 'base64'), chr(10), '')", "+/=");
            default:
                return Unrenderable(segment);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The UTF-8 bytes as uppercase hex, every byte pair prefixed with <c>%</c>, then the
    /// unreserved bytes restored (<see cref="SqlDialectBase.RestoreUnreservedKeyBytes"/>).
    /// </remarks>
    protected override string PercentEncodeUtf8(string textExpression) => RestoreUnreservedKeyBytes(
        $"regexp_replace(upper(encode(convert_to({textExpression}, 'UTF8'), 'hex')), '(..)', '%\\1', 'g')");

    /// <inheritdoc />
    protected override string KeyTextLength(string text) => $"length({text})";

    /// <inheritdoc />
    protected override string KeyTextPosition(char needle, string text) => $"strpos({text}, '{needle}')";

    /// <inheritdoc />
    protected override string KeyTextSubstring(string text, string start, string length) => $"substr({text}, {start}, {length})";

    /// <inheritdoc />
    protected override string KeyIntText(string integer) => $"CAST({integer} AS text)";

    /// <inheritdoc />
    protected override string KeyTextInt(string text) => $"CAST({text} AS integer)";

    /// <inheritdoc />
    protected override string KeyTrimLeadingZeros(string text) => $"ltrim({text}, '0')";

    /// <inheritdoc />
    protected override string KeyTrimTrailingZeros(string text) => $"rtrim({text}, '0')";

    /// <inheritdoc />
    /// <remarks>The <c>"C"</c> collation compares bytes, which is UTF-8 order.</remarks>
    protected override string BinaryOrder(string textExpression) => $"({textExpression}) COLLATE \"C\"";

    /// <inheritdoc />
    public override string TextCast(string columnExpression, string dataType)
    {
        var t = StringNormalizer.NormalizeType(dataType);
        return IsTemporalType(t)
            ? $"to_jsonb({columnExpression}) #>> '{{}}'"
            : TextCast(columnExpression);
    }

    internal static bool IsTemporalType(string dataType)
    {
        var t = StringNormalizer.NormalizeType(dataType);
        return t is "date" or "time" or "timetz"
            or "time with time zone" or "time without time zone"
            or "timestamp" or "timestamptz"
            or "timestamp with time zone" or "timestamp without time zone"
            or "interval";
    }

    /// <summary>
    /// Whether <paramref name="dataType"/> names a PostgreSQL character type that compares as the
    /// column does: a built-in one by its bare name (<c>character varying</c>, <c>varchar</c>,
    /// <c>character</c>, <c>char</c>, <c>bpchar</c>, <c>text</c>, <c>citext</c>), or the
    /// <c>citext</c> extension type by the quoted catalog name a user-defined type carries
    /// (<c>"public"."citext"</c>). Any other catalog name (an enum, a composite, a type merely
    /// named <c>clob</c>) is not: it has no <c>LIKE</c> and is matched as its text.
    /// </summary>
    private static bool IsCharacterTypeName(string? dataType)
    {
        var t = StringNormalizer.NormalizeType(dataType);
        if (t is "character varying" or "varchar" or "character" or "char" or "bpchar" or "text" or "citext")
            return true;
        return dataType is not null && TryParseQualifiedName(dataType.Trim(), out _, out var name)
            && string.Equals(name, "citext", StringComparison.Ordinal);
    }

    /// <summary>
    /// Parses <c>"schema"."name"</c>, two double-quoted identifiers joined by a dot, each with
    /// <c>""</c> as an escaped quote, into their unescaped text. False for anything else.
    /// </summary>
    private static bool TryParseQualifiedName(string text, out string schema, out string name)
    {
        schema = name = string.Empty;
        var at = 0;
        if (!TryReadQuoted(text, ref at, out schema) || at >= text.Length || text[at] != '.')
            return false;
        at++;
        return TryReadQuoted(text, ref at, out name) && at == text.Length;
    }

    private static bool TryReadQuoted(string text, ref int at, out string identifier)
    {
        identifier = string.Empty;
        if (at >= text.Length || text[at] != '"')
            return false;
        var builder = new System.Text.StringBuilder();
        for (var i = at + 1; i < text.Length; i++)
        {
            if (text[i] != '"')
            {
                builder.Append(text[i]);
                continue;
            }
            if (i + 1 < text.Length && text[i + 1] == '"')
            {
                builder.Append('"');
                i++;
                continue;
            }
            at = i + 1;
            identifier = builder.ToString();
            return identifier.Length > 0;
        }
        return false;
    }

    private static bool IsNativeStringType(string dataType)
    {
        var t = StringNormalizer.NormalizeType(dataType);
        return t is "character varying" or "varchar"
            or "character" or "char"
            or "text";
    }

    /// <summary>Singular interval unit for <c>INTERVAL '1 &lt;unit&gt;'</c> arithmetic.</summary>
    private static string IntervalUnit(DateUnit unit) => unit switch
    {
        DateUnit.Year => "year",
        DateUnit.Month => "month",
        DateUnit.Day => "day",
        DateUnit.Hour => "hour",
        DateUnit.Minute => "minute",
        DateUnit.Second => "second",
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null)
    };

    /// <summary>The <c>EXTRACT(&lt;field&gt; FROM …)</c> field name.</summary>
    private static string ExtractField(DateUnit unit) => unit switch
    {
        DateUnit.Year => "YEAR",
        DateUnit.Month => "MONTH",
        DateUnit.Day => "DAY",
        DateUnit.Hour => "HOUR",
        DateUnit.Minute => "MINUTE",
        DateUnit.Second => "SECOND",
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null)
    };

    /// <inheritdoc />
    /// <remarks>
    /// Interval arithmetic: <c>(&lt;source&gt; + (&lt;amount&gt; * INTERVAL '1 day'))</c>. Multiplying
    /// a unit interval by the bound amount handles any signed count; the interval unit is a fixed
    /// keyword, never client text.
    /// </remarks>
    protected override string LowerDateAdd(SqlExpr.DateAdd node, Func<SqlExpr, string> lowerOperand)
    {
        var amount = lowerOperand(node.Amount);
        var source = lowerOperand(node.Source);
        return $"({source} + ({amount} * INTERVAL '1 {IntervalUnit(node.Unit)}'))";
    }

    /// <inheritdoc />
    /// <remarks>
    /// PostgreSQL has no single <c>DATEDIFF</c> primitive. For the epoch-computable units
    /// (day/hour/minute/second) the difference is <c>FLOOR(EXTRACT(EPOCH FROM (end - (start +
    /// INTERVAL '0'))) / &lt;seconds&gt;)</c>. <c>date - date</c> is an integer, which has no epoch;
    /// adding a zero interval makes a <c>date</c> start a <c>timestamp</c>, so the subtraction is
    /// always an interval, and leaves <c>timestamp</c>, <c>timestamptz</c> and <c>time</c> as they
    /// are. Taking the epoch of each operand instead would read a <c>date</c> or <c>timestamp</c>
    /// beside a <c>timestamptz</c> as UTC, not as the session's zone. Whole months/years are NOT epoch-computable — a fixed seconds divisor
    /// cannot count calendar boundaries — so they fail fast with
    /// <see cref="SqlExprLoweringNotSupportedException"/> rather than emit a silently-wrong
    /// approximation.
    /// </remarks>
    protected override string LowerDateDiff(SqlExpr.DateDiff node, Func<SqlExpr, string> lowerOperand)
    {
        var secondsPerUnit = node.Unit switch
        {
            DateUnit.Day => 86400,
            DateUnit.Hour => 3600,
            DateUnit.Minute => 60,
            DateUnit.Second => 1,
            _ => throw new SqlExprLoweringNotSupportedException(
                nameof(SqlExpr.DateDiff), "PostgreSQL",
                $"whole-{node.Unit.ToString().ToLowerInvariant()} difference cannot be computed exactly " +
                "from an epoch delta (calendar boundaries vary); use DatePart-based arithmetic instead.")
        };

        var start = lowerOperand(node.Start);
        var end = lowerOperand(node.End);
        return $"FLOOR(EXTRACT(EPOCH FROM ({end} - ({start} + INTERVAL '0'))) / {secondsPerUnit})";
    }

    /// <inheritdoc />
    /// <remarks><c>EXTRACT(YEAR FROM &lt;source&gt;)</c>. Seconds are floored: PostgreSQL's
    /// <c>EXTRACT(SECOND ...)</c> keeps the fraction, and the node answers an integer.</remarks>
    protected override string LowerDatePart(SqlExpr.DatePart node, Func<SqlExpr, string> lowerOperand)
    {
        var source = lowerOperand(node.Source);
        var field = $"EXTRACT({ExtractField(node.Unit)} FROM {source})";
        return node.Unit == DateUnit.Second ? $"FLOOR({field})" : field;
    }

    /// <inheritdoc />
    /// <remarks>
    /// jsonb path traversal with the <c>-&gt;</c> / <c>-&gt;&gt;</c> operators: each intermediate
    /// segment uses <c>-&gt;</c> (returns jsonb) and the final segment uses <c>-&gt;&gt;</c>
    /// (returns the scalar as text). Segments are <see cref="JsonPath"/>-validated, so the
    /// single-quoted key literals cannot break out.
    /// </remarks>
    protected override string LowerJsonGet(SqlExpr.JsonGet node, Func<SqlExpr, string> lowerOperand)
    {
        var expr = lowerOperand(node.Source);
        var segments = node.Path.Segments;
        for (var i = 0; i < segments.Count; i++)
        {
            var op = i == segments.Count - 1 ? "->>" : "->";
            expr = $"({expr} {op} '{segments[i]}')";
        }
        return expr;
    }

    /// <inheritdoc />
    /// <remarks>
    /// PostgreSQL full-text search matches <c>to_tsvector(cfg, doc) @@ tsquery</c> against a
    /// GIN index on the tsvector of the concatenated searchable columns (the prerequisite
    /// the FTS guide documents). The term VALUES are fed through <c>plainto_tsquery</c> /
    /// <c>phraseto_tsquery</c>, which take PLAIN TEXT and normalize it into a tsquery
    /// safely — they are NOT injectable (unlike raw <c>to_tsquery</c>), so a bound term can
    /// carry any characters without breaking out. Terms are ANDed with the tsquery operator
    /// <c>&amp;&amp;</c> to honor the pinned multi-term AND semantic (rather than
    /// <c>websearch_to_tsquery</c>, whose operator handling differs). A stopword parses to an
    /// empty tsquery: <c>&amp;&amp;</c> leaves it out, where a <c>@@</c> of its own is false for
    /// every row. A search of stopwords alone still matches nothing. A phrase term uses
    /// <c>phraseto_tsquery</c> so its words must be adjacent, and is checked against each column
    /// too: in the concatenated document the end of one column is adjacent to the start of the
    /// next. The optional language is written as a <c>regconfig</c> constant, so
    /// the planner can match an index on <c>to_tsvector('english', ...)</c>; when
    /// absent the server's default text-search config applies. to_tsvector lower-cases via
    /// the config, so matching is case-insensitive.
    /// </remarks>
    public override ParameterizedSql SearchPredicate(FtsPredicateRequest request)
    {
        RequireSearchable(request);
        var start = request.Parameters.Parameters.Count();

        // Alias-qualified so the tsvector is built from the searched table's columns and
        // not from a same-named column of another relation in scope.
        var doc = string.Join(" || ' ' || ",
            request.ColumnNames.Select(c => $"coalesce({SearchColumnRef(request, c)}, '')"));

        // The configuration is a constant, not a bound parameter: a GIN index built on
        // to_tsvector('english', ...) matches only a query whose configuration is the same
        // constant. A bound value cast to regconfig is a run-time text-to-regconfig coercion
        // the planner never folds, so a bound configuration always scans the whole table.
        // FtsConfig accepts only an unquoted (optionally schema-qualified) identifier; the
        // quote doubling keeps the literal closed for any other caller of this public seam.
        string? langRef = null;
        if (!string.IsNullOrWhiteSpace(request.Language))
            langRef = $"'{request.Language.Trim().Replace("'", "''")}'::regconfig";

        string TsVector(string text) => langRef == null ? $"to_tsvector({text})" : $"to_tsvector({langRef}, {text})";

        var tsvector = TsVector(doc);
        var queries = request.Terms.Select(term =>
        {
            var p = request.Parameters.AddParameter(term.Text).Name;
            var fn = term.IsPhrase ? "phraseto_tsquery" : "plainto_tsquery";
            return (Sql: langRef == null ? $"{fn}({p})" : $"{fn}({langRef}, {p})", term.IsPhrase);
        }).ToList();

        // The concatenated document stays the first condition: it is the one an index covers.
        var combined = string.Join(" && ", queries.Select(q => q.Sql));
        var predicates = new List<string> { $"({tsvector}) @@ {(queries.Count == 1 ? combined : $"({combined})")}" };
        if (request.ColumnNames.Count > 1)
        {
            predicates.AddRange(queries.Where(q => q.IsPhrase).Select(q =>
                $"(numnode({q.Sql}) = 0 OR " + string.Join(" OR ", request.ColumnNames.Select(c =>
                    $"{TsVector($"coalesce({SearchColumnRef(request, c)}, '')")} @@ {q.Sql}")) + ")"));
        }

        return new ParameterizedSql(
            string.Join(" AND ", predicates),
            request.Parameters.Parameters.Skip(start).ToList());
    }
}
