using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Enforces <c>policy-write-scope</c> on one write, inside the write's transaction. Run by
/// <see cref="MutationTransformersWrap.TransformAsync"/> after the transformer chain, so every
/// write path that runs the chain (single-row insert/update/delete and upsert, <c>_batch</c>,
/// save/sync, server operations, and <see cref="IMutationIntentExecutor"/> for the protocol
/// adapters) is covered, and no host transformer list can drop it.
///
/// <para>Insert: judged after the INSERT, in its transaction, against the row as the database
/// stored it (<see cref="InsertedRowCheck"/>): re-read by its key, so a column the database
/// filled (a default, an identity, a BEFORE trigger) and a membership row an AFTER INSERT
/// trigger wrote both count. An out-of-scope row throws <c>ACCESS_DENIED</c>, which rolls the
/// whole write back before any in-transaction hook or post-commit observer runs. Update: the stored row and the row as the update leaves it (stored
/// columns, with the SET columns replaced by their bound values) must both be in scope. Delete:
/// the stored row. For an update or delete the predicate is also ANDed onto the statement's
/// WHERE, and when the write names its full key a locked probe reads the row under the scope
/// every earlier transformer put on the write (tenant, policy, soft-delete, concurrency token):
/// a row there that is out of write scope is refused, a key that matches nothing there stays the
/// zero-row no-op the zero-row policy (<see cref="MutationCommandExecutor.EnsureAffectedRows"/>)
/// gives it. So a row in another tenant reads exactly like a row that does not exist, and a stale
/// concurrency token still answers CONFLICT.</para>
///
/// <para>The SQL reads the write's own connection and transaction, so membership rows written
/// earlier in the same save count. A context with no connection (a hand-built context) is refused,
/// never waved through. A batch that writes adjacent rows together asks for the run, not per row
/// (<see cref="InsertRunCheck"/>, <see cref="WriteRunScope"/>).</para>
/// </summary>
internal static class WriteScopeGuard
{
    /// <summary>
    /// The outcome: a predicate to AND onto an update or delete, the check an insert runs once
    /// its row is written, or a refusal.
    /// </summary>
    internal readonly record struct Outcome(TableFilter? Filter, bool Denied, InsertedRowCheck? InsertCheck = null);

    public static async ValueTask<Outcome> EvaluateAsync(
        IDbTable table,
        MutationType mutationType,
        IReadOnlyDictionary<string, object?> data,
        TableFilter? priorScope,
        MutationTransformContext context)
    {
        var terms = WriteScope.Resolve(context.Model, table);
        var values = WriteScope.ContextValues(context.Model, table, terms, context.UserContext);

        if (context.Connection is null || context.Dialect is null)
            return new Outcome(null, Denied: true);

        // An insert has no stored row yet: the database may still fill the scoped column (a
        // default, an identity) or the membership row (an AFTER INSERT trigger). Judged after the
        // statement, by the insert path, against the row as written.
        if (mutationType == MutationType.Insert)
            return new Outcome(null, Denied: false, new InsertedRowCheck(table, terms, values, context));

        if (context.WriteRunScope is { } run)
            return new Outcome(run.Accept(table, terms, values, mutationType, data, priorScope, context), Denied: false);

        // The predicate the UPDATE/DELETE carries. Rendered at statement build time with the
        // statement's own parameter collection.
        var filter = TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var sql = RenderRowPredicate(terms, values, mutationType, data, dialect, parameters);
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });

        // A row there and out of write scope is refused. No row under the prior scope is not this
        // guard's answer: the write reaches no row and the zero-row policy answers it, exactly as
        // for a key that does not exist.
        var inScope = await KeyedRowProbe.EvaluateAsync(table, data, priorScope, context,
            (dialect, parameters) => RenderRowPredicate(terms, values, mutationType, data, dialect, parameters));
        return new Outcome(filter, Denied: inScope == false);
    }

    private static string RenderRowPredicate(
        IReadOnlyList<ResolvedWriteScopeTerm> terms, IReadOnlyList<IReadOnlyList<object>> values,
        MutationType mutationType, IReadOnlyDictionary<string, object?> data,
        ISqlDialect dialect, SqlParameterCollection parameters)
    {
        var stored = WriteScope.Render(terms, values, WriteScope.StoredRow, dialect, parameters);
        if (mutationType != MutationType.Update)
            return stored;
        var updated = WriteScope.Render(terms, values, WriteScope.NewRow(data), dialect, parameters);
        return $"({stored}) AND ({updated})";
    }

    private static bool IsOne(object? value)
        => value is not null and not DBNull && Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 1;

    /// <summary>
    /// One insert's write-scope check, run by the insert path right after its statement and
    /// before any in-transaction hook: the row is re-read by its key (the one
    /// <see cref="MutationCommandExecutor.InsertedKey"/> resolves from the written values and the
    /// identity read-back) in the write's transaction, and the scope is evaluated over the stored
    /// columns. A row out of scope, or one whose key cannot be resolved or read back, throws
    /// <c>ACCESS_DENIED</c> (fail closed); the throw rolls the write back. A statement that wrote
    /// no row (a trigger dropped it) has nothing to judge.
    /// </summary>
    internal sealed class InsertedRowCheck
    {
        private readonly IDbTable _table;
        private readonly IReadOnlyList<ResolvedWriteScopeTerm> _terms;
        private readonly IReadOnlyList<IReadOnlyList<object>> _values;
        private readonly MutationTransformContext _context;

        internal InsertedRowCheck(
            IDbTable table, IReadOnlyList<ResolvedWriteScopeTerm> terms,
            IReadOnlyList<IReadOnlyList<object>> values, MutationTransformContext context)
        {
            _table = table;
            _terms = terms;
            _values = values;
            _context = context;
        }

        public async ValueTask EnsureInScopeAsync(IReadOnlyDictionary<string, object?> data, object? identity, int affectedRows)
        {
            if (affectedRows <= 0)
                return;
            var dialect = _context.Dialect!;
            var key = MutationCommandExecutor.InsertedKey(dialect, _table, data, identity);
            if (key is null)
                throw Denied(_table);
            var parameters = new SqlParameterCollection();
            var predicate = WriteScope.Render(_terms, _values, WriteScope.StoredRow, dialect, parameters);
            var tableRef = dialect.TableReference(_table.TableSchema, _table.DbName);
            var sql = $"SELECT CASE WHEN ({predicate}) THEN 1 ELSE 0 END FROM {tableRef} " +
                      $"WHERE {MutationCommandExecutor.BuildKeyPredicate(dialect, _table, key)};";
            if (!IsOne(await ScalarAsync(_context, sql, parameters, key)))
                throw Denied(_table);
        }

        /// <summary>
        /// Whether a row holding <paramref name="data"/> would be in scope, judged before it exists
        /// (<c>_canCreate</c>): the same terms and caller values this check holds, rendered over
        /// <see cref="WriteScope.ProposedRow"/> by the same <see cref="WriteScope.Render"/>, in one
        /// <c>SELECT</c> that reads the membership tables and writes nothing. A column the values
        /// leave out is NULL and matches no term; a default or trigger the database would apply is
        /// not seen, so such a row can still be refused, or admitted, at the write.
        /// </summary>
        public async ValueTask<bool> ProposedRowInScopeAsync(IReadOnlyDictionary<string, object?> data)
        {
            var parameters = new SqlParameterCollection();
            var predicate = WriteScope.Render(_terms, _values, WriteScope.ProposedRow(data), _context.Dialect!, parameters);
            var sql = $"SELECT CASE WHEN ({predicate}) THEN 1 ELSE 0 END;";
            return IsOne(await ScalarAsync(_context, sql, parameters, keyData: null));
        }

        /// <summary>
        /// The check of a whole insert run, or null when a row carries none (the caller is not
        /// bound). Every row of a run is of one table and one caller, so the rows share the terms
        /// and the caller's values.
        /// </summary>
        internal static InsertRunCheck? ForRun(
            IReadOnlyList<(IReadOnlyDictionary<string, object?> Data, InsertedRowCheck? Check)> rows, int parameterLimit)
            => rows.Count == 0 || rows[0].Check is not { } check
                ? null
                : new InsertRunCheck(
                    check._table, check._terms, check._values, check._context, rows.Select(r => r.Data).ToList(), parameterLimit);

        private static BifrostExecutionError Denied(IDbTable table)
            => new(WriteScope.RefusalFor(table, WriteScope.DeniedMessage)) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
    }

    /// <summary>
    /// The write scope of rows inserted together. The per-row check asks after each row; one check
    /// after the last row would also count a membership that a later row's trigger wrote. So the
    /// run is asked twice: before it is written, whether every row as proposed is in scope, and
    /// after, whether every stored row is in scope and still holds the scoped values that were
    /// asked about. What goes unseen is a row that was out of scope only at its own turn: triggers
    /// of the run took a membership away and gave it, or another one, back, or moved a scoped value
    /// out and back. A false answer is not a refusal (a default, a trigger or an earlier row may
    /// bring a row into scope): the caller undoes the run and writes its rows one by one, each
    /// judged by <see cref="InsertedRowCheck"/>.
    /// </summary>
    internal sealed class InsertRunCheck
    {
        private const int MaxProposalsPerStatement = 50;

        private readonly IDbTable _table;
        private readonly IReadOnlyList<ResolvedWriteScopeTerm> _terms;
        private readonly IReadOnlyList<IReadOnlyList<object>> _values;
        private readonly MutationTransformContext _context;
        private readonly IReadOnlyList<ColumnDto> _columns;
        // The rows by the scoped values they propose; only the first of a group is asked about.
        private readonly List<IGrouping<object?[], (object?[] Scoped, int Row)>> _proposals;
        private readonly IReadOnlyList<IReadOnlyDictionary<string, object?>> _rows;
        private readonly int _parameterLimit;
        private readonly int _scopeParameters;

        internal InsertRunCheck(
            IDbTable table, IReadOnlyList<ResolvedWriteScopeTerm> terms, IReadOnlyList<IReadOnlyList<object>> values,
            MutationTransformContext context, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int parameterLimit)
        {
            _table = table;
            _terms = terms;
            _values = values;
            _context = context;
            _columns = terms.Select(t => t.Column).DistinctBy(c => c.DbName, StringComparer.OrdinalIgnoreCase).ToList();
            _proposals = rows
                .Select((row, i) => (Scoped: _columns.Select(c => ValueOf(row, c)).ToArray(), Row: i))
                // By value and by text: values that print alike may differ (byte arrays, fractions of a
                // second), and so may equal ones the database tells apart (one instant in two offsets).
                .GroupBy(r => r.Scoped.Concat(r.Scoped.Select(v =>
                    (object?)Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))).ToArray(), RowValues.Comparer)
                .ToList();
            _rows = rows;
            _parameterLimit = parameterLimit;
            // The most one rendering binds: each term's caller values, its flag and its column.
            _scopeParameters = values.Sum(v => v.Count) + 2 * terms.Count;
        }

        /// <summary>Whether every row, as proposed, is in scope before any of the run is written.</summary>
        public async ValueTask<bool> ProposedInScopeAsync()
        {
            var dialect = _context.Dialect!;
            foreach (var page in _proposals.Chunk(Math.Clamp(_parameterLimit / _scopeParameters, 1, MaxProposalsPerStatement)))
            {
                var parameters = new SqlParameterCollection();
                var all = page.Select(p => "(" + WriteScope.Render(
                    _terms, _values, WriteScope.ProposedRow(DataOf(p.First().Scoped)), dialect, parameters) + ")").ToList();
                var sql = $"SELECT CASE WHEN {string.Join(" AND ", all)} THEN 1 ELSE 0 END;";
                if (!IsOne(await ScalarAsync(_context, sql, parameters, keyData: null)))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Whether every row of the written run, by the <paramref name="returned"/> keys in row order,
        /// is stored in scope with the scoped values it proposed. The rows are found as a single insert's
        /// is (<see cref="MutationCommandExecutor.InsertedKey"/>): a composite key by the values written,
        /// so one the caller left out or a trigger replaced makes the answer false, as does a row that is gone.
        /// </summary>
        public async ValueTask<bool> StoredInScopeAsync(IReadOnlyList<object?> returned)
        {
            var dialect = _context.Dialect!;
            var keys = _rows.Select((row, i) => MutationCommandExecutor.InsertedKey(dialect, _table, row, returned[i])).ToList();
            if (keys.Contains(null))
                return false;
            var keyColumns = _table.KeyColumns.ToList();
            var rowsPerStatement = Math.Max(1, (_parameterLimit - _scopeParameters) / (keyColumns.Count + _columns.Count));
            var found = 0L;
            foreach (var page in _proposals
                         .SelectMany(p => p.Select(r => (Group: p, r.Row)))
                         .Chunk(rowsPerStatement))
            {
                var parameters = new SqlParameterCollection();
                string Equal(ColumnDto column, object? value)
                {
                    var name = dialect.EscapeIdentifier(column.DbName);
                    if (value is null)
                        return $"{name} IS NULL";
                    var bound = parameters.AddParameter(value);
                    return $"{name} = {DbParameterBinder.ComparisonPlaceholder(dialect, bound.Name, column.ParameterDataType, value)}";
                }
                string KeyOf(Dictionary<string, object?> key)
                    => "(" + string.Join(" AND ", keyColumns.Select(c => Equal(c, key[c.ColumnName]))) + ")";

                var rows = page.GroupBy(r => r.Group).Select(g =>
                    "(" + string.Join(" AND ", _columns.Select((c, i) => Equal(c, g.Key.First().Scoped[i])))
                    + " AND (" + string.Join(" OR ", g.Select(r => KeyOf(keys[r.Row]!))) + "))").ToList();
                var scope = WriteScope.Render(_terms, _values, WriteScope.StoredRow, dialect, parameters);
                var sql = $"SELECT COUNT(*) FROM {dialect.TableReference(_table.TableSchema, _table.DbName)} " +
                          $"WHERE ({string.Join(" OR ", rows)}) AND ({scope});";
                found += Convert.ToInt64(
                    await ScalarAsync(_context, sql, parameters, keyData: null), System.Globalization.CultureInfo.InvariantCulture);
            }
            return found == _rows.Count;
        }

        private Dictionary<string, object?> DataOf(object?[] scoped)
            => _columns.Select((c, i) => (c.DbName, Value: scoped[i])).ToDictionary(p => p.DbName, p => p.Value, StringComparer.OrdinalIgnoreCase);

        private static object? ValueOf(IReadOnlyDictionary<string, object?> row, ColumnDto column)
            => row.FirstOrDefault(kv => string.Equals(kv.Key, column.DbName, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>
    /// The write scope of updates and deletes written together. The planner's chain collects the terms
    /// here (<see cref="Accept"/>) and puts the scope on the shared statement; the per-row question,
    /// whether a row is out of scope or not there at all, becomes one for the run
    /// (<see cref="BeginAsync"/>, <see cref="RunCheck.StillHoldsAsync"/>).
    /// </summary>
    internal sealed class WriteRunScope
    {
        private IDbTable? _table;
        private IReadOnlyList<ResolvedWriteScopeTerm> _terms = Array.Empty<ResolvedWriteScopeTerm>();
        private IReadOnlyList<IReadOnlyList<object>> _values = Array.Empty<IReadOnlyList<object>>();
        private MutationTransformContext? _context;

        /// <summary>
        /// Whether <paramref name="dialect"/> can check a run: it reads rows by many keys at once, and
        /// its staged statements name the staging table <c>s</c>.
        /// </summary>
        internal static bool TakesWriteRuns(ISqlDialect dialect) => dialect.OrderedInsertReturningParameterLimit is not null;

        /// <summary>Whether the scope binds the caller: false when no row of the batch was put under it.</summary>
        public bool Binds => _context is not null;

        /// <summary>The scope every earlier transformer put on the row accepted last.</summary>
        public TableFilter? PriorScope { get; private set; }

        /// <summary>
        /// The condition the shared statement carries for one row. It reads a new scoped value from the
        /// staged row, so rows that set the same columns share one condition.
        /// </summary>
        /// <param name="priorScope">
        /// The scope every earlier transformer put on the write. The rows of a run share it: the planner
        /// starts a new run where the filter changes, and hands each run its own (<see cref="BeginAsync"/>).
        /// </param>
        internal TableFilter Accept(
            IDbTable table, IReadOnlyList<ResolvedWriteScopeTerm> terms, IReadOnlyList<IReadOnlyList<object>> values,
            MutationType mutationType, IReadOnlyDictionary<string, object?> data, TableFilter? priorScope,
            MutationTransformContext context)
        {
            (_table, _terms, _values, PriorScope, _context) = (table, terms, values, priorScope, context);
            var keys = table.KeyColumns.Select(k => k.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var set = mutationType == MutationType.Update
                ? data.Keys.Where(c => !keys.Contains(c)).ToList()
                : new List<string>();
            var moves = terms.Any(t => set.Contains(t.Column.DbName, StringComparer.OrdinalIgnoreCase));
            return TableFilter.MutationPredicate((dialect, parameters) =>
            {
                var before = parameters.Parameters.Count;
                var sql = WriteScope.Render(terms, values, WriteScope.StoredRow, dialect, parameters);
                if (moves)
                    sql = $"({sql}) AND ({WriteScope.Render(terms, values, WriteScope.StagedRow(set), dialect, parameters)})";
                return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
            });
        }

        /// <summary>
        /// Reads and locks the rows a run is about to write and asks whether each is in scope as stored
        /// and, for an update, as the run leaves it. Null when a row is not there, is out of scope, or
        /// may only be judged at its own turn: the rows are then written one by one, which tells a
        /// refusal from a key that matches nothing.
        /// </summary>
        /// <param name="setColumns">The columns the run sets; empty for a delete.</param>
        /// <param name="rows">Each row's full primary key, and the values it sets.</param>
        /// <param name="priorScope">The scope every earlier transformer put on the run's rows.</param>
        public async ValueTask<RunCheck?> BeginAsync(
            bool isDelete, IReadOnlyList<string> setColumns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            TableFilter? priorScope)
        {
            var (table, context) = (_table!, _context!);
            if (rows.Count > 1 && MayWriteItsOwnMemberships(table, setColumns))
                return null;

            var dialect = context.Dialect!;
            var limit = dialect.OrderedInsertReturningParameterLimit!.Value;
            var keyColumns = table.KeyColumns.ToList();
            var scoped = _terms.Select(t => t.Column.DbName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var stored = await MutationCommandExecutor.LoadRowsByKeys(
                context.Connection!, context.Transaction, dialect, table, keyColumns,
                keyColumns.Select(k => k.ColumnName).Union(scoped, StringComparer.OrdinalIgnoreCase).ToList(),
                rows, limit, context.CancellationToken, (dialect.UpdateLockTableHint, dialect.UpdateLockClause), priorScope);
            // A row an earlier transformer hides from the caller is not read, nor waited for.
            if (stored.Count != rows.Count)
                return null;
            // A key found in another spelling, by the column's collation or by a cast (2.4 finds the
            // integer 2): the row's own statement compares the key as the caller wrote it.
            var storedByKey = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            if (!stored.All(row => storedByKey.TryAdd(KeyOf(row), row)) || !rows.All(row => storedByKey.ContainsKey(KeyOf(row))))
                return null;
            var before = Check(stored);
            if (!await before.ProposedInScopeAsync())
                return null;
            if (isDelete)
                return new RunCheck(before, null, rows.Count);

            var moved = scoped.Where(c => setColumns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            if (moved.Count == 0)
                return new RunCheck(null, before, rows.Count);

            var updated = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
            foreach (var row in rows)
            {
                var asUpdated = new Dictionary<string, object?>(storedByKey[KeyOf(row)], StringComparer.OrdinalIgnoreCase);
                foreach (var column in moved)
                    asUpdated[column] = row[column];
                updated.Add(asUpdated);
            }
            var after = Check(updated);
            return await after.ProposedInScopeAsync() ? new RunCheck(before, after, rows.Count) : null;

            string KeyOf(IReadOnlyDictionary<string, object?> row) => string.Join("\u0000", keyColumns.Select(k =>
                BatchDuplicateNormalizer.KeyIdentity(dialect, table, k.ColumnName, row[k.ColumnName])));

            InsertRunCheck Check(IReadOnlyList<IReadOnlyDictionary<string, object?>> images)
                => new(table, _terms, _values, context, images, limit);
        }

        /// <summary>
        /// Whether the run may write what its own scope reads. One row could take the caller's
        /// membership away and a later one give it back, which no question before or after the run
        /// shows. That is a table that is its own membership table, or its partition or relative, when the
        /// run sets a column the scope reads or the database computes one from the others, and any
        /// membership view, which may read the table. Deletes only take a table's memberships away, so the question after them shows it.
        /// </summary>
        private bool MayWriteItsOwnMemberships(IDbTable table, IReadOnlyList<string> setColumns)
            => _terms.Any(t => t.MemberTable is { } members
                && (members is not DbTable { TableType: "BASE TABLE" }
                    || (DbTable.MayHoldTheSameRows(members, table)
                        && setColumns.Count > 0
                        && new[] { t.MemberColumn, t.FilterColumn, t.FlagColumn }.Any(c =>
                            c is not null && (c.IsComputed || setColumns.Contains(c.DbName, StringComparer.OrdinalIgnoreCase))))));

        /// <summary>One run whose rows were in scope before it was written.</summary>
        /// <param name="Before">The scoped values the rows held, where the written rows do not show them.</param>
        /// <param name="After">The rows as an update leaves them; null for a delete.</param>
        internal sealed record RunCheck(InsertRunCheck? Before, InsertRunCheck? After, int Rows)
        {
            /// <summary>
            /// Whether, now that the run is written, the scope still admits what the rows held and every
            /// updated row is stored in scope with the scoped values it was given: an earlier row, or its
            /// trigger, took nothing away that a later row needed. The insert run's limit applies: what
            /// was taken away and given back within the run is not seen.
            /// </summary>
            public async ValueTask<bool> StillHoldsAsync()
                => (Before is null || await Before.ProposedInScopeAsync())
                   && (After is null || await After.StoredInScopeAsync(new object?[Rows]));
        }
    }

    private static async Task<object?> ScalarAsync(
        MutationTransformContext context, string sql, SqlParameterCollection parameters, Dictionary<string, object?>? keyData)
    {
        await using var cmd = context.Connection!.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = context.Transaction;
        if (keyData is not null)
            DbParameterBinder.AddParameters(cmd, keyData);
        DbParameterBinder.AddExtraParameters(cmd, parameters.Parameters);
        return await cmd.ExecuteScalarAsync(context.CancellationToken);
    }
}
