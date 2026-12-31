using BifrostQL.Core.Utils;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// A parsed RESP key: the resolved table plus its primary-key values IN SCHEMA ORDER,
    /// already coerced to each key column's CLR type. A single-column PK is just the
    /// one-element case — nothing here special-cases arity 1 in a way that would break a
    /// composite key.
    /// </summary>
    internal sealed record RespKey(IDbTable Table, IReadOnlyList<object?> KeyValues);

    /// <summary>Outcome of parsing one RESP key: either a resolved <see cref="RespKey"/> or a clean, client-safe error.</summary>
    internal readonly record struct RespKeyParse(RespKey? Key, string? Error)
    {
        public bool Ok => Error is null;
        public static RespKeyParse Success(RespKey key) => new(key, null);
        public static RespKeyParse Failure(string error) => new(null, error);
    }

    /// <summary>
    /// The shared read engine behind the RESP key-space data commands (GET/MGET/EXISTS/TYPE).
    /// Redis keys are addressed as <c>&lt;table&gt;:&lt;pk1&gt;[:&lt;pk2&gt;…]</c>; this engine
    /// parses a key against the endpoint's <see cref="IDbModel"/>, maps the ordered segments to the
    /// table's primary-key columns IN SCHEMA ORDER (via <see cref="IDbTable.KeyColumns"/> and
    /// <see cref="TableFilter.FromPrimaryKey"/> — never <c>KeyColumns.First()</c>/<c>[0]</c>), and
    /// resolves each key to at most one row THROUGH <see cref="IQueryIntentExecutor"/> under the
    /// caller's identity. Every read therefore runs the security transformer pipeline (tenant
    /// isolation, soft-delete, policy row scope) unconditionally — the engine has no code path that
    /// reaches SQL directly. A row the identity cannot see comes back as no row, indistinguishable
    /// from a truly missing key, so existence is never leaked.
    ///
    /// <para><b>Row → JSON shape.</b> A found row is rendered as a JSON object mapping each column's
    /// database name to its value, in schema ordinal order; a SQL NULL is a JSON <c>null</c>. Values
    /// are serialized with System.Text.Json defaults (numbers/booleans as JSON scalars, dates as
    /// ISO-8601 strings, byte arrays as base64). The JSON text is returned as a RESP bulk string.</para>
    /// </summary>
    internal static class RespReadEngine
    {
        // WireJson: a NaN or infinity reads as the string every JSON door writes, not a fault.
        private static readonly JsonSerializerOptions JsonOptions = BifrostQL.Core.Utils.WireJson.Options;

        /// <summary>
        /// Per-model table-name index for key parsing. Every RESP data command parses at least
        /// one key, and a linear scan over <see cref="IDbModel.Tables"/> per key is the single
        /// hottest lookup on the command path. Keyed by model identity so a reloaded model's
        /// fresh instance builds a fresh index and the old one falls away with the old model.
        /// Each name maps to EVERY distinct table it matches (DB or GraphQL name, same bare name
        /// in two schemas). Whether the name is ambiguous is decided by the caller over the set
        /// it may consider: the full schema for a write, the caller's readable tables for a read.
        /// </summary>
        private sealed record RespTableIndex(IReadOnlyDictionary<string, IDbTable[]> ByName);

        private static readonly ConditionalWeakTable<IDbModel, RespTableIndex> TableIndexCache = new();

        /// <summary>
        /// The one rule that turns a RESP table token (a key's first segment, a SCAN MATCH prefix)
        /// into an <see cref="IDbTable"/> over the FULL schema: DB or GraphQL name,
        /// case-insensitive. A token naming more than one table (same name in two schemas)
        /// resolves to nothing, never to whichever enumerates first. Writes use this (invariant 7).
        /// </summary>
        public static bool TryResolveTable(
            IDbModel model, string token, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
            => TryPickOne(token, Candidates(model, token), out table, out error);

        /// <summary>
        /// <see cref="TryResolveTable"/> for a READ, decided over the tables the caller may read
        /// (<see cref="SchemaReadVisibility.ProjectTable"/>), as
        /// <see cref="SchemaReadVisibility.FindByClientName"/> decides. Visibility filters FIRST:
        /// a name whose every match is hidden answers the unknown-table error byte for byte, so a
        /// read cannot tell a denied table from a missing one, nor learn that two hidden tables
        /// share a name (invariant 9). A name with one readable match resolves to it, whatever
        /// hidden tables share the name. Writes resolve against the full schema through
        /// <see cref="TryResolveTable"/> and let the pipeline decide (invariant 7).
        /// </summary>
        public static bool TryResolveReadableTable(
            IDbModel model, string token, IDictionary<string, object?> readerContext,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
        {
            var readable = Candidates(model, token)
                .Where(t => SchemaReadVisibility.ProjectTable(t, readerContext) is not null)
                .ToArray();
            return TryPickOne(token, readable, out table, out error);
        }

        private static IDbTable[] Candidates(IDbModel model, string token) =>
            GetTableIndex(model).ByName.TryGetValue(token, out var tables) ? tables : Array.Empty<IDbTable>();

        private static bool TryPickOne(
            string token, IDbTable[] candidates,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? error)
        {
            switch (candidates.Length)
            {
                case 1:
                    table = candidates[0];
                    error = null;
                    return true;
                case 0:
                    table = null;
                    error = UnknownTableError(token);
                    return false;
                default:
                    table = null;
                    error = $"{RespProtocol.ErrPrefix}table name '{token}' is ambiguous: more than one table matches; " +
                            "give the tables distinct names to address them over RESP";
                    return false;
            }
        }

        private static string UnknownTableError(string token) => $"{RespProtocol.ErrPrefix}unknown table '{token}'";

        private static RespTableIndex GetTableIndex(IDbModel model) =>
            TableIndexCache.GetValue(model, static m =>
            {
                var byName = new Dictionary<string, List<IDbTable>>(StringComparer.OrdinalIgnoreCase);
                foreach (var table in m.Tables)
                {
                    Register(table.DbName, table);
                    Register(table.GraphQlName, table);
                }
                return new RespTableIndex(byName.ToDictionary(
                    kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase));

                void Register(string name, IDbTable table)
                {
                    if (!byName.TryGetValue(name, out var tables))
                        byName[name] = tables = new List<IDbTable>(1);
                    // A table whose DbName equals its GraphQL name registers twice under one key.
                    if (!tables.Any(t => ReferenceEquals(t, table)))
                        tables.Add(table);
                }
            });

        /// <summary>
        /// Columns in schema ordinal order, materialized once per table instance — RowToJson,
        /// VisibleFields and BuildRowQuery each re-sorted per row/command before this.
        /// </summary>
        private static readonly ConditionalWeakTable<IDbTable, ColumnDto[]> OrderedColumnsCache = new();

        private static ColumnDto[] OrderedColumns(IDbTable table) =>
            OrderedColumnsCache.GetValue(table, static t => t.Columns.OrderBy(c => c.OrdinalPosition).ToArray());

        /// <summary>
        /// Parses <paramref name="rawKey"/> as <c>&lt;table&gt;:&lt;pk…&gt;</c> against the model.
        /// The table is validated against the model (unknown → clean error, never executed against an
        /// unvalidated name); the remaining segments must match the primary-key arity exactly
        /// (mismatch → clean error) and each is coerced to its key column's type (unparseable → clean
        /// error). Coerced values bind as query-intent parameters — a segment is never concatenated
        /// into SQL.
        /// </summary>
        /// <param name="readerContext">
        /// The reading caller's identity, for a READ command. When the caller may not read the
        /// resolved table the parse fails with the unknown-table error before any shape check
        /// runs, so a denied table answers exactly like a missing one and a malformed key on it
        /// exactly like a well-formed one (invariant 9); its key arity and types stay hidden. Writes pass
        /// null: write-path resolution uses the full schema and the pipeline decides
        /// (invariant 7).
        /// </param>
        public static RespKeyParse ParseKey(IDbModel model, string rawKey, IDictionary<string, object?>? readerContext = null)
        {
            var segments = rawKey.Split(RespProtocol.KeySeparator);
            var resolved = readerContext is null
                ? TryResolveTable(model, segments[0], out var table, out var tableError)
                : TryResolveReadableTable(model, segments[0], readerContext, out table, out tableError);
            if (!resolved || table is null)
                return RespKeyParse.Failure(tableError!);

            // Every diagnostic below is built from the CALLER'S OWN key and from counts — never from
            // the resolved model. Parsing runs against the raw model, ahead of any policy filter, so
            // this text answers callers with no read access to the table; naming its key columns or
            // their database types would make a rejected GET an introspection channel with no
            // authorization behind it (protocol-adapter-security invariant 3).
            var keyColumns = table.KeyColumns.ToList();
            if (keyColumns.Count == 0)
                return RespKeyParse.Failure($"{RespProtocol.ErrPrefix}key '{rawKey}' addresses a table with no primary key");

            var pkSegments = segments.Skip(1).ToArray();
            if (pkSegments.Length != keyColumns.Count)
                return RespKeyParse.Failure(
                    $"{RespProtocol.ErrPrefix}key '{rawKey}' supplies {pkSegments.Length} value segment(s) " +
                    $"but {keyColumns.Count} are expected");

            var values = new object?[keyColumns.Count];
            for (var i = 0; i < keyColumns.Count; i++)
            {
                if (!TryCoerceKeySegment(keyColumns[i], pkSegments[i], i + 1, out var value, out var error))
                    return RespKeyParse.Failure(error);
                values[i] = value;
            }
            return RespKeyParse.Success(new RespKey(table, values));
        }

        /// <summary>
        /// Resolves each key to at most one row, positionally aligned to <paramref name="keys"/>.
        /// Keys are grouped by table; more than one requested key against one table is batched into
        /// ONE intent (DbTableBatchResolver-style: as few round-trips as possible) — a single-column
        /// PK via <c>_in</c>, a composite PK via an OR of per-key AND branches — and results are
        /// mapped back per key. A lone key resolves with an exact primary-key-equality intent. Every intent carries the caller's
        /// <paramref name="userContext"/>, so tenant/soft-delete/policy filtering applies per key —
        /// an out-of-scope row simply yields <c>null</c>.
        ///
        /// <para>A batch reads every requested key in ONE query, so its LIMIT is the distinct key
        /// count, and that count must fit under the model's <c>max-query-rows</c> ceiling. Over it,
        /// the whole command is refused with <see cref="RespRowCeilingExceededException"/>: SQL
        /// generation would clamp the LIMIT silently and the keys past the ceiling would read as
        /// missing (nil in MGET, uncounted in EXISTS).</para>
        /// </summary>
        public static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>?>> ResolveRowsAsync(
            IQueryIntentExecutor executor,
            IDbModel model,
            IReadOnlyList<RespKey> keys,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var results = new IReadOnlyDictionary<string, object?>?[keys.Count];

            // Grouped by table IDENTITY, never by DbName: two schemas can each hold a table of that
            // name, and a name-keyed group read every key from its first key's table.
            var groups = new Dictionary<IDbTable, List<int>>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < keys.Count; i++)
            {
                if (!groups.TryGetValue(keys[i].Table, out var indices))
                    groups[keys[i].Table] = indices = new List<int>();
                indices.Add(i);
            }

            foreach (var indices in groups.Values)
            {
                var table = keys[indices[0]].Table;
                var keyColumns = table.KeyColumns.ToList();

                if (indices.Count > 1)
                {
                    if (keyColumns.Count == 1)
                        await ResolveSinglePkBatchAsync(executor, model, keys, indices, table, keyColumns[0], userContext, endpoint, results, cancellationToken);
                    else
                        await ResolveCompositePkBatchAsync(executor, model, keys, indices, table, keyColumns, userContext, endpoint, results, cancellationToken);
                    continue;
                }

                foreach (var i in indices)
                {
                    var query = BuildRowQuery(table, userContext);
                    query.Filter = TableFilter.FromPrimaryKey(keys[i].KeyValues, keyColumns, table);
                    query.Limit = 1;
                    var result = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);
                    results[i] = result.Rows.Count > 0 ? result.Rows[0] : null;
                }
            }

            return results;
        }

        /// <summary>
        /// Renders a resolved row as the documented JSON object (column DB name → value, schema
        /// ordinal order), over the columns the pipeline returned: a column the caller may not
        /// read is absent, never present as null.
        /// </summary>
        public static string RowToJson(IReadOnlyDictionary<string, object?> row, IDbTable table)
        {
            var ordered = new Dictionary<string, object?>();
            foreach (var column in OrderedColumns(table))
                if (row.TryGetValue(column.DbName, out var value))
                    ordered[column.DbName] = value;
            return JsonSerializer.Serialize(ordered, JsonOptions);
        }

        /// <summary>
        /// The authoritative visible-column set for the field/value hash surface (HGETALL/HGET): the
        /// columns the transformer pipeline ACTUALLY RETURNED for this identity, in schema ordinal order.
        /// This intersects the model's columns with the returned row's keys — a column the pipeline
        /// masked/omitted (crypto masking, column policy) is simply absent from <paramref name="row"/>
        /// and therefore never surfaces here. Reflecting the returned columns (NOT the full
        /// <see cref="IDbTable.Columns"/> set) is what keeps HGETALL from exposing more than the pipeline
        /// authorized; a masked value present in the row is returned as-is (never unmasked).
        /// </summary>
        public static IReadOnlyList<KeyValuePair<string, object?>> VisibleFields(
            IReadOnlyDictionary<string, object?> row, IDbTable table)
        {
            var fields = new List<KeyValuePair<string, object?>>();
            foreach (var column in OrderedColumns(table))
                if (row.TryGetValue(column.DbName, out var value))
                    fields.Add(new KeyValuePair<string, object?>(column.DbName, value));
            return fields;
        }

        /// <summary>
        /// Resolves a single requested HGET field to its value IFF it is a column the pipeline returned
        /// for this identity. The field name is matched against the model column set (DB name or GraphQL
        /// name), then the RETURNED <paramref name="row"/> must actually carry that column. A column that
        /// exists in the model but was masked/omitted by the pipeline is reported as absent — exactly like
        /// an unknown field — so an existing-but-denied column never leaks its existence via a distinct
        /// outcome. Returns false (→ caller emits Null) in both the unknown-field and denied-column cases.
        /// </summary>
        public static bool TryResolveVisibleField(
            IReadOnlyDictionary<string, object?> row, IDbTable table, string fieldName, out object? value)
        {
            value = null;
            var column = table.Columns.FirstOrDefault(c =>
                string.Equals(c.DbName, fieldName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.GraphQlName, fieldName, StringComparison.OrdinalIgnoreCase));
            return column is not null && row.TryGetValue(column.DbName, out value);
        }

        /// <summary>
        /// Renders one column value as its scalar text for the field/value hash surface, consistent with
        /// <see cref="RowToJson"/>'s per-value serialization: a string passes through unquoted, every other
        /// scalar uses its JSON literal (numbers/booleans as-is, dates ISO-8601, byte arrays base64). A SQL
        /// NULL has no scalar text — the caller maps it to the protocol's Null — so this is only ever
        /// called for a non-null value.
        /// </summary>
        public static string FieldValueText(object? value)
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            return json.Length >= 2 && json[0] == '"'
                ? JsonSerializer.Deserialize<string>(json)!
                : json;
        }

        /// <summary>
        /// The LIMIT a batch of <paramref name="distinctKeyCount"/> keys carries: one row per key.
        /// Refuses the command when the model's row ceiling would clamp that LIMIT, because a
        /// clamped batch drops the keys past the ceiling without a trace.
        /// </summary>
        private static int BatchRowWindow(IDbModel model, int distinctKeyCount)
        {
            var window = GqlObjectQuery.ResolveRowWindow(model, distinctKeyCount);
            if (window < distinctKeyCount)
                throw new RespRowCeilingExceededException(distinctKeyCount, window);
            return distinctKeyCount;
        }

        private static async Task ResolveSinglePkBatchAsync(
            IQueryIntentExecutor executor,
            IDbModel model,
            IReadOnlyList<RespKey> keys,
            List<int> indices,
            IDbTable table,
            ColumnDto pkColumn,
            IDictionary<string, object?> userContext,
            string? endpoint,
            IReadOnlyDictionary<string, object?>?[] results,
            CancellationToken cancellationToken)
        {
            var wanted = indices.Select(i => keys[i].KeyValues[0]).Distinct().ToList();
            var query = BuildRowQuery(table, userContext);
            query.Filter = TableFilter.FromObject(
                new Dictionary<string, object?>
                {
                    [pkColumn.GraphQlName] = new Dictionary<string, object?> { [FilterOperators.In] = wanted },
                },
                table);
            query.Limit = BatchRowWindow(model, wanted.Count);

            var result = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);

            await MapBatchRowsAsync(
                executor, keys, indices, table, new[] { pkColumn }, result.Rows, userContext, endpoint, results, cancellationToken);
        }

        /// <summary>
        /// Gives each requested key its row from a batch, then reads alone the keys whose answer the
        /// batch leaves open.
        ///
        /// <para>Keys and rows meet on a canonical token, exact for integer and decimal keys. Any
        /// other key type is compared by the DATABASE under its own rules (collation,
        /// uniqueidentifier and datetime parsing), which can equate values whose tokens differ:
        /// <c>ALICE</c> and <c>alice</c> under a case-insensitive collation, a datetime the engine
        /// rounds. So an unmatched key that could be another spelling of a returned row
        /// (<see cref="MayEqual"/>) is read alone, through the same single-key read GET uses, and the
        /// database decides. A returned row that no key claims and none could spell means the engine
        /// equates something this code does not predict, and then every unmatched key is read. A key
        /// that resembles no returned row is missing, and costs no further statement.</para>
        /// </summary>
        private static async Task MapBatchRowsAsync(
            IQueryIntentExecutor executor,
            IReadOnlyList<RespKey> keys,
            List<int> indices,
            IDbTable table,
            IReadOnlyList<ColumnDto> keyColumns,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            IDictionary<string, object?> userContext,
            string? endpoint,
            IReadOnlyDictionary<string, object?>?[] results,
            CancellationToken cancellationToken)
        {
            var rowValues = rows.Select(row => keyColumns.Select(c => row.GetValueOrDefault(c.DbName)).ToArray()).ToList();
            var byToken = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var r = 0; r < rows.Count; r++)
            {
                if (CompositeKeyToken(keyColumns, rowValues[r]) is { } token)
                    byToken.TryAdd(token, r); // a PK is unique; first row wins defensively
            }

            var claimed = new bool[rows.Count];
            var unmatched = new List<int>();
            foreach (var i in indices)
            {
                if (FindRow(keyColumns, keys[i].KeyValues, byToken, rowValues) is { } r)
                {
                    results[i] = rows[r];
                    claimed[r] = true;
                }
                else
                {
                    unmatched.Add(i);
                }
            }

            // A batch that returned nothing has nothing a key could have matched. Integer and decimal
            // tokens are exact, so an unmatched one is missing.
            if (rows.Count == 0 || keyColumns.All(c => ClassifyKeyColumn(c) is KeyColumnKind.Integer or KeyColumnKind.Decimal))
                return;

            bool Resembles(int i, int r) =>
                Enumerable.Range(0, keyColumns.Count).All(c => MayEqual(keyColumns[c], keys[i].KeyValues[c], rowValues[r][c]));

            var unexplained = Enumerable.Range(0, rows.Count)
                .Any(r => !claimed[r] && !unmatched.Any(i => Resembles(i, r)));
            var suspects = unexplained
                ? unmatched
                : unmatched.Where(i => Enumerable.Range(0, rows.Count).Any(r => Resembles(i, r))).ToList();

            var resolved = new Dictionary<string, IReadOnlyDictionary<string, object?>?>(StringComparer.Ordinal);
            foreach (var i in suspects)
            {
                // Identical requested keys share one read.
                var token = CompositeKeyToken(keyColumns, keys[i].KeyValues);
                if (token is not null && resolved.TryGetValue(token, out var known))
                {
                    results[i] = known;
                    continue;
                }

                var query = BuildRowQuery(table, userContext);
                query.Filter = TableFilter.FromPrimaryKey(keys[i].KeyValues, keyColumns, table);
                query.Limit = 1;
                var single = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);
                results[i] = single.Rows.Count > 0 ? single.Rows[0] : null;
                if (token is not null)
                    resolved[token] = results[i];
            }
        }

        /// <summary>
        /// The row a requested key names: by its own spelling, else, for a temporal value the database
        /// returned TYPED, by the instant it spells (<c>2026-01-02</c> and a date column's row). A row
        /// whose temporal value is text (SQLite) is only ever matched by spelling.
        /// </summary>
        private static int? FindRow(
            IReadOnlyList<ColumnDto> keyColumns, IReadOnlyList<object?> requested,
            Dictionary<string, int> byToken, List<object?[]> rowValues)
        {
            if (CompositeKeyToken(keyColumns, requested) is { } spelled && byToken.TryGetValue(spelled, out var row))
                return row;

            var instants = requested.ToArray();
            var parsed = new List<int>();
            for (var c = 0; c < keyColumns.Count; c++)
            {
                if (requested[c] is string text && ParseInstant(keyColumns[c], text) is { } instant)
                {
                    instants[c] = instant;
                    parsed.Add(c);
                }
            }
            return parsed.Count > 0
                && CompositeKeyToken(keyColumns, instants) is { } token
                && byToken.TryGetValue(token, out row)
                && parsed.All(c => rowValues[row][c] is DateTime or DateTimeOffset)
                    ? row
                    : null;
        }

        /// <summary>
        /// The instant <paramref name="text"/> spells, only where the database cannot read it
        /// otherwise: a datetime without a zone, or a datetimeoffset with one.
        /// </summary>
        private static object? ParseInstant(ColumnDto column, string text)
        {
            var kind = ClassifyKeyColumn(column);
            if (kind is not (KeyColumnKind.DateTime or KeyColumnKind.DateTimeOffset)
                || ExtendedInstant.Match(text) is not { Success: true } match)
                return null;
            var zoned = match.Groups[9].Success;
            if (kind == KeyColumnKind.DateTime)
                return !zoned && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
                    ? local
                    : null;
            return zoned && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)
                ? offset
                : null;
        }

        /// <summary>
        /// Whether the database could be reading <paramref name="requested"/> as the value
        /// <paramref name="stored"/>. Deliberately generous, since a false answer makes a key read as
        /// missing and a true one only costs a statement: text is compared on its ASCII letters and
        /// digits without case (collations and padding differ in the rest), anything outside printable
        /// ASCII may equal anything, times within a day may be rounded, truncated or re-zoned, and a
        /// type this code cannot compare may always be equal.
        /// </summary>
        private static bool MayEqual(ColumnDto column, object? requested, object? stored)
        {
            var kind = ClassifyKeyColumn(column);
            if (kind is KeyColumnKind.Integer or KeyColumnKind.Decimal or KeyColumnKind.Guid)
                return KeyToken(column, requested) == KeyToken(column, stored);
            if (requested is not string text)
                return true;
            if (kind is KeyColumnKind.DateTime or KeyColumnKind.DateTimeOffset)
            {
                DateTime? held = stored switch
                {
                    DateTime dateTime => dateTime,
                    DateTimeOffset offset => offset.UtcDateTime,
                    string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var p) => p,
                    _ => null,
                };
                return held is not { } value
                    || !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var asked)
                    || (asked - value).Duration() <= TimeSpan.FromDays(1);
            }
            if (stored is not string other || !IsPrintableAscii(text) || !IsPrintableAscii(other))
                return true;
            return string.Equals(
                string.Concat(text.Where(char.IsAsciiLetterOrDigit)),
                string.Concat(other.Where(char.IsAsciiLetterOrDigit)),
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPrintableAscii(string text) => text.All(c => c is >= ' ' and <= '~');

        /// <summary>
        /// Batches N composite-PK keys against one table into ONE intent: an OR whose branches each
        /// pin EVERY key column with <c>_eq</c> (sibling keys inside a branch AND together — see
        /// <c>TableFilter.StackFilters</c>), the composite counterpart of the single-PK <c>_in</c>
        /// batch. Identical requested keys collapse to one branch; rows map back per key through the
        /// same type-canonical token the single-PK batch uses, extended across all key columns. The
        /// one intent runs the full transformer pipeline under the caller's identity, so an
        /// out-of-scope row is simply absent — exactly as the per-key intents behaved.
        /// </summary>
        private static async Task ResolveCompositePkBatchAsync(
            IQueryIntentExecutor executor,
            IDbModel model,
            IReadOnlyList<RespKey> keys,
            List<int> indices,
            IDbTable table,
            IReadOnlyList<ColumnDto> keyColumns,
            IDictionary<string, object?> userContext,
            string? endpoint,
            IReadOnlyDictionary<string, object?>?[] results,
            CancellationToken cancellationToken)
        {
            var branchByToken = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var i in indices)
            {
                var token = CompositeKeyToken(keyColumns, keys[i].KeyValues);
                if (token is null || branchByToken.ContainsKey(token))
                    continue;
                var branch = new Dictionary<string, object?>();
                for (var c = 0; c < keyColumns.Count; c++)
                    branch[keyColumns[c].GraphQlName] = new Dictionary<string, object?> { [FilterOperators.Eq] = keys[i].KeyValues[c] };
                branchByToken[token] = branch;
            }

            var query = BuildRowQuery(table, userContext);
            query.Filter = TableFilter.FromObject(
                new Dictionary<string, object?> { ["or"] = branchByToken.Values.ToList() },
                table);
            query.Limit = BatchRowWindow(model, branchByToken.Count);
            var result = await executor.ExecuteAsync(NewIntent(query, userContext, endpoint), cancellationToken);

            await MapBatchRowsAsync(
                executor, keys, indices, table, keyColumns, result.Rows, userContext, endpoint, results, cancellationToken);
        }

        /// <summary>
        /// One token for a full composite key: each column's <see cref="KeyToken"/> joined
        /// length-prefixed, so a separator character appearing INSIDE a string key value can never
        /// make two distinct composite keys collide. Null when any column's value is null (a PK
        /// column value is never legitimately null — such a row is unmatchable, same as the
        /// single-PK batch's null-token handling).
        /// </summary>
        private static string? CompositeKeyToken(IReadOnlyList<ColumnDto> keyColumns, IReadOnlyList<object?> values)
        {
            var builder = new StringBuilder();
            for (var c = 0; c < keyColumns.Count; c++)
            {
                var token = KeyToken(keyColumns[c], values[c]);
                if (token is null)
                    return null;
                builder.Append(token.Length).Append(':').Append(token);
            }
            return builder.ToString();
        }

        private static QueryIntent NewIntent(GqlObjectQuery query, IDictionary<string, object?> userContext, string? endpoint) =>
            new()
            {
                Query = query,
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
            };

        /// <summary>
        /// The row read for a key: the caller's READABLE columns, through the same projection
        /// pgwire's <c>*</c> and the catalog use (<see cref="SchemaReadVisibility"/>, invariant 9).
        /// Naming every model column put <c>policy-read-deny</c> columns in the request, so the
        /// policy refused the whole read (<c>-NOPERM</c>) and no row of such a table was reachable.
        /// The key columns are always selected: the batch paths match returned rows to keys by them.
        /// A table the caller may not read keeps the full column set, so the pipeline's denial
        /// answers it exactly as before.
        /// </summary>
        private static GqlObjectQuery BuildRowQuery(IDbTable table, IDictionary<string, object?> userContext)
        {
            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
            };
            var visible = SchemaReadVisibility.ProjectTable(table, userContext);
            var readable = visible is null
                ? null
                : new HashSet<string>(visible.Columns.Select(c => c.DbName), StringComparer.Ordinal);
            foreach (var column in OrderedColumns(table))
            {
                if (readable is null || readable.Contains(column.DbName) || column.IsPrimaryKey)
                    query.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
            }
            return query;
        }

        /// <summary>
        /// Coerces one key segment to the CLR type its column compares against — SQLite in particular
        /// will not equate the string '1' with the integer 1 through a parameter. Mirrors the MCP
        /// data-tool coercion (which BifrostQL.Server cannot reference); non-numeric columns keep the
        /// raw string. A numeric segment that does not parse is a clean, client-safe error.
        /// </summary>
        internal static bool TryCoerceKeySegment(
            ColumnDto column, string segment, int position, out object? value, out string error)
        {
            error = string.Empty;
            switch (ClassifyKeyColumn(column))
            {
                case KeyColumnKind.Integer:
                    if (long.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                    {
                        value = l;
                        return true;
                    }
                    // A MySQL BIGINT UNSIGNED key holds values past long.MaxValue. Only a column the
                    // schema reader marked UNSIGNED takes them, so another engine's bigint key still
                    // refuses an out-of-range segment cleanly.
                    if (IsUnsignedInteger(column)
                        && ulong.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var u))
                    {
                        value = u;
                        return true;
                    }
                    break;
                case KeyColumnKind.Decimal:
                    if (decimal.TryParse(segment, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
                    {
                        value = d;
                        return true;
                    }
                    break;
                // A temporal segment in the basic form SCAN emits binds as the extended text it
                // stands for. Any other spelling keeps the raw string the engine has always
                // received, so a key that worked before still does.
                case KeyColumnKind.DateTime:
                case KeyColumnKind.DateTimeOffset:
                    value = ExtendedFromSegment(segment) ?? segment;
                    return true;
                default:
                    value = segment;
                    return true;
            }

            value = null;
            // Position, not identity: the caller's own segment plus where it sits is enough to fix
            // the key, while the column's name and database type stay behind the policy boundary.
            error = $"{RespProtocol.ErrPrefix}value '{segment}' is not valid for key segment {position}";
            return false;
        }

        /// <summary>The CLR comparison family a PK column belongs to, derived once from its declared SQL type.</summary>
        private enum KeyColumnKind { Integer, Decimal, DateTime, DateTimeOffset, Guid, Other }

        /// <summary>
        /// Classifies a key column's declared SQL type into the family whose canonical form both
        /// <see cref="TryCoerceKeySegment"/> (request side) and <see cref="KeyToken"/> (DB-row side) use,
        /// so equal values always produce the same token regardless of which side materialized them.
        /// </summary>
        /// <summary>
        /// True for an integer column whose type carries MySQL's <c>unsigned</c> attribute, which the
        /// MySQL schema reader reports in <see cref="ColumnDto.NativeDataType"/> (<c>bigint unsigned</c>).
        /// </summary>
        private static bool IsUnsignedInteger(ColumnDto column)
            => StringNormalizer.NormalizeType(column.EffectiveDataType).EndsWith(" unsigned", StringComparison.Ordinal);

        private static KeyColumnKind ClassifyKeyColumn(ColumnDto column)
        {
            var type = StringNormalizer.NormalizeType(column.DataType);
            // Temporal and uuid types first: "interval" and "point" contain "int". A bare
            // "timestamp" is ambiguous (SQL Server rowversion, MySQL datetime) and stays Other.
            if (type.EndsWith("[]", StringComparison.Ordinal))
                return KeyColumnKind.Other;
            if (type is "datetimeoffset" or "timestamptz" or "timestamp with time zone")
                return KeyColumnKind.DateTimeOffset;
            if (type is "datetime" or "datetime2" or "smalldatetime" or "date" or "timestamp without time zone")
                return KeyColumnKind.DateTime;
            if (type is "uniqueidentifier" or "uuid")
                return KeyColumnKind.Guid;
            if (type is "interval" or "point")
                return KeyColumnKind.Other;
            if (type.Contains("int"))
                return KeyColumnKind.Integer;
            if (type.Contains("decimal") || type.Contains("numeric") || type.Contains("real")
                || type.Contains("float") || type.Contains("double") || type.Contains("money"))
                return KeyColumnKind.Decimal;
            return KeyColumnKind.Other;
        }

        /// <summary>
        /// Enough fractional '#' placeholders to render any <see cref="decimal"/> exactly while dropping
        /// trailing zeros — so <c>1</c>, <c>1.0</c>, and <c>1.00</c> collapse to the same canonical token
        /// but <c>1</c> and <c>1.5</c> never do.
        /// </summary>
        private const string DecimalCanonicalFormat = "0.############################";

        /// <summary>
        /// A culture-invariant, TYPE-CANONICAL token for matching a requested key value against a
        /// returned row's primary-key value. Because a numeric PK can arrive as one CLR form on the
        /// request side (the coerced segment) and a different scale/type on the DB-row side (e.g. the
        /// request <c>1.0</c> vs a stored <c>1</c>/<c>1.00</c>), both sides are normalized through the
        /// column's <see cref="KeyColumnKind"/>: integers via a common long form, decimals via a
        /// trailing-zero-stripped canonical form, everything else via its invariant string. Equal values
        /// therefore always collide, and distinct values never do.
        /// </summary>
        private static string? KeyToken(ColumnDto column, object? value)
        {
            if (value is null)
                return null;
            return ClassifyKeyColumn(column) switch
            {
                // A MySQL BIGINT UNSIGNED value past long.MaxValue arrives as a ulong (from the row
                // and from the coerced key segment alike); every other integer fits a long.
                KeyColumnKind.Integer => value is ulong u
                    ? u.ToString(CultureInfo.InvariantCulture)
                    : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                KeyColumnKind.Decimal => DecimalConvert.ToDecimal(value)
                    .ToString(DecimalCanonicalFormat, CultureInfo.InvariantCulture),
                KeyColumnKind.Guid => value is Guid g ? g.ToString("D")
                    : value is string s && Guid.TryParse(s, out var parsed) ? parsed.ToString("D") : FormatKeySegment(column, value),
                _ => FormatKeySegment(column, value),
            };
        }

        /// <summary>
        /// The datetime form of a key segment: ISO 8601 basic format, <c>yyyyMMdd'T'HHmmss</c>, then a
        /// fraction of a second only when there is one (up to 100 ns), then <c>Z</c> for a UTC instant.
        /// It carries no <c>:</c> (the key separator) and loses no precision, so a key SCAN emits
        /// reads back with GET and a cursor resumes exactly after the last key it named.
        /// </summary>
        private const string CanonicalInstantFormat = "yyyyMMdd'T'HHmmss.FFFFFFF";

        // ISO 8601 extended (what databases store and return as text) and basic (the key segment)
        // spellings of the same value, part for part: date, optional time with any fraction,
        // optional zone. A space separator is written '_' in a segment. ASCII digits only, and
        // NonBacktracking on untrusted segments (protocol-adapter-security invariant 1).
        private static readonly Regex ExtendedInstant = new(
            "^([0-9]{4})-([0-9]{2})-([0-9]{2})(?:([ T])([0-9]{2}):([0-9]{2}):([0-9]{2})(\\.[0-9]+)?)?(Z|[+-][0-9]{2}:[0-9]{2})?$",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);

        private static readonly Regex BasicInstant = new(
            "^([0-9]{4})([0-9]{2})([0-9]{2})(?:([T_])([0-9]{2})([0-9]{2})([0-9]{2})(\\.[0-9]+)?)?(Z|[+-][0-9]{4})?$",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);

        /// <summary>
        /// Renders one primary-key value as the text SCAN puts in a key and in its cursor, and that
        /// <see cref="TryCoerceKeySegment"/> reads back to the same value: integers and decimals as
        /// invariant text (a decimal keeps its stored scale), uuids in lower-case <c>D</c> form,
        /// datetimes in <see cref="CanonicalInstantFormat"/> (a datetimeoffset as its UTC instant).
        /// <para>A temporal value the database returns as text (SQLite stores it that way, PostgreSQL
        /// projects it through <c>to_jsonb</c>) keeps its own spelling, only rewritten from extended
        /// to basic form. Two rows whose text differs (<c>2024-01-02 03:04:05</c> and
        /// <c>2024-01-02T03:04:05</c> on SQLite) are two rows and get two keys, and each key binds
        /// back to exactly the text its row holds.</para>
        /// </summary>
        internal static string FormatKeySegment(ColumnDto column, object? value)
        {
            var kind = ClassifyKeyColumn(column);
            switch (value)
            {
                case null:
                    return string.Empty;
                case DateTimeOffset offset:
                    return FormatInstant(offset.UtcDateTime);
                case DateTime dateTime:
                    return kind == KeyColumnKind.DateTimeOffset
                        ? FormatInstant(dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc))
                        : FormatInstant(dateTime);
                case Guid guid:
                    return guid.ToString("D");
                case double d:
                    return d.ToString("R", CultureInfo.InvariantCulture);
                case float f:
                    return f.ToString("R", CultureInfo.InvariantCulture);
                case string text when kind is KeyColumnKind.DateTime or KeyColumnKind.DateTimeOffset
                    && ExtendedInstant.Match(text) is { Success: true } extended:
                    return Rewrite(extended, dateSeparator: "", timeSeparator: "", spaceAs: "_", zoneColon: false);
                default:
                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        private static string FormatInstant(DateTime value) =>
            value.ToString(CanonicalInstantFormat, CultureInfo.InvariantCulture)
            + (value.Kind == DateTimeKind.Utc ? "Z" : string.Empty);

        /// <summary>
        /// A basic-form datetime segment as the extended text it stands for (<c>20240102_030405.1</c>
        /// is <c>2024-01-02 03:04:05.1</c>), or null when the segment is not one. The text is bound
        /// as is: a text column (SQLite) compares it with the row's own spelling, and a typed column
        /// converts it at its own precision.
        /// </summary>
        private static string? ExtendedFromSegment(string segment) =>
            BasicInstant.Match(segment) is { Success: true } basic
                ? Rewrite(basic, dateSeparator: "-", timeSeparator: ":", spaceAs: " ", zoneColon: true)
                : null;

        private static string Rewrite(Match m, string dateSeparator, string timeSeparator, string spaceAs, bool zoneColon)
        {
            var sb = new StringBuilder(40);
            sb.Append(m.Groups[1].Value).Append(dateSeparator).Append(m.Groups[2].Value).Append(dateSeparator).Append(m.Groups[3].Value);
            if (m.Groups[4].Success)
            {
                sb.Append(m.Groups[4].Value == "T" ? "T" : spaceAs);
                sb.Append(m.Groups[5].Value).Append(timeSeparator).Append(m.Groups[6].Value).Append(timeSeparator).Append(m.Groups[7].Value);
                sb.Append(m.Groups[8].Value);
            }
            if (m.Groups[9].Success)
            {
                var zone = m.Groups[9].Value;
                sb.Append(zone == "Z" ? zone
                    : zoneColon ? zone[..3] + ":" + zone[3..]
                    : zone.Replace(":", string.Empty, StringComparison.Ordinal));
            }
            return sb.ToString();
        }
    }
}
