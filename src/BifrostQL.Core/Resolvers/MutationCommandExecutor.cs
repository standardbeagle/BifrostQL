using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using BifrostQL.Model;
using static BifrostQL.Core.Resolvers.DbParameterBinder;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Database command + transaction primitives split out of
    /// <see cref="DbTableMutateResolver"/>. Runs a single-row mutation's reads
    /// (state-machine load, identity SELECT) and its one write inside a single
    /// connection + transaction so the whole path — before-commit hooks included —
    /// commits atomically or rolls back as a unit. Observer notifications fire from
    /// the caller AFTER the transaction returns so they never describe rolled-back
    /// work (see <see cref="MutationNotifier"/>).
    /// </summary>
    internal static class MutationCommandExecutor
    {
        public static async Task RunInTransactionAsync(
            IDbConnFactory connFactory,
            Func<DbConnection, DbTransaction, Task> work,
            CancellationToken cancellationToken = default)
        {
            // Honour a client abort before we take a connection or open a
            // transaction; once the write is in flight the individual ADO calls
            // observe the token themselves (rollback deliberately does not — it must
            // run to completion even when the request is being torn down).
            cancellationToken.ThrowIfCancellationRequested();
            DbConnection? conn = null;
            DbTransaction? transaction = null;
            try
            {
                (conn, transaction) = await WriteConnection.BeginAsync(connFactory, cancellationToken);
                // Runs at most once: see WriteConnection.
                await work(conn, transaction);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (BifrostExecutionError)
            {
                await RollbackAsync(transaction);
                throw;
            }
            catch (OperationCanceledException)
            {
                // Propagate request aborts as-is (after rolling back) so the pipeline
                // can short-circuit; wrapping them would mask the cancellation.
                await RollbackAsync(transaction);
                throw;
            }
            catch (Exception ex)
            {
                await RollbackAsync(transaction);
                throw BifrostExecutionError.FromDatabaseException(ex);
            }
            finally
            {
                try
                {
                    if (transaction != null)
                        await transaction.DisposeAsync();
                }
                finally
                {
                    if (conn != null)
                        await conn.DisposeAsync();
                }
            }
        }

        /// <summary>
        /// Rolls the write's transaction back without masking the failure that ended it, whatever
        /// the rollback throws. A database that already rolled the transaction back itself (SQL
        /// Server's deadlock victim, 1205) leaves the driver's transaction completed, and its
        /// rollback throws; so does one on a connection that broke during the commit, as an
        /// <see cref="IOException"/> or a timeout. The original error is the answer, and a caller
        /// that reads it to learn whether the commit may have happened must see it.
        /// </summary>
        private static async Task RollbackAsync(DbTransaction? transaction)
        {
            if (transaction == null)
                return;
            try
            {
                await transaction.RollbackAsync();
            }
            catch (Exception ex)
            {
                BifrostErrorSink.Handled(nameof(MutationCommandExecutor),
                    "Rolling back a failed write's transaction failed; the database had already ended it, or the connection is gone", ex);
            }
        }

        /// <summary>
        /// Renders the AND-joined <c>"col"=@col</c> equality predicate shared by every
        /// UPDATE/DELETE WHERE clause (and the state-machine load). Each column name is
        /// escaped as an identifier, and takes the values it will be bound to because the
        /// value decides the placeholder: see <see cref="DbParameterBinder.ComparisonPlaceholder"/>.
        /// The placeholder names match the ones <see cref="AddParameters"/> binds.
        /// </summary>
        public static string BuildKeyPredicate(ISqlDialect dialect, IDbTable table, IReadOnlyDictionary<string, object?> keyValues)
            => string.Join(" AND ", keyValues.Select(kv => DbParameterBinder.KeyComparison(dialect, table, kv.Key, kv.Value)));

        /// <summary>
        /// The one zero-row policy for every keyed write. Two inputs decide it:
        /// <paramref name="inferredTarget"/> means the SEAM derived the row itself (a
        /// tree-sync reconcile delete of an orphan it just read), so the row is known to
        /// exist and any zero-row result means the statement silently did nothing — that
        /// throws and aborts the transaction, per protocol-adapter-security.md invariant
        /// 8(c). Otherwise the caller supplied the predicate, so zero rows is a legitimate
        /// no-op (an out-of-scope tenant/policy write) and only raises CONFLICT when
        /// <paramref name="conflictOnNoRows"/> says a concurrency token guarded the write.
        /// A tree asks first whether a nested row is there at all, and refuses it when it is not
        /// (<see cref="TreeSyncExecutor.RowNotFoundMessage"/>).
        /// <paramref name="tableName"/> is model-derived (<c>schema.table</c>) and is
        /// retained only in the server-side diagnostic; it never reaches the wire.
        /// </summary>
        public static void EnsureAffectedRows(int affected, bool conflictOnNoRows, bool inferredTarget, string tableName)
        {
            if (affected != 0)
                return;
            if (inferredTarget)
                throw new BifrostExecutionError(
                    "A tree-sync delete affected no rows; the operation did not apply.");
            if (conflictOnNoRows)
            {
                throw BifrostErrorSink.Sanitized(
                    ConcurrencyConflictMessage,
                    $"Lost update on '{tableName}'; concurrency token no longer matches.",
                    nameof(EnsureAffectedRows), BifrostExecutionError.ConflictCode);
            }
        }

        /// <summary>
        /// The zero-row policy of an approved change's replay, asked right after its write and
        /// before <see cref="EnsureAffectedRows"/>. Zero rows is a legitimate no-op for a caller's
        /// own write, but this transaction also records the change as approved, so committing it
        /// would claim a change that never happened: the throw rolls the stamp back and the change
        /// stays pending. Every other write passes.
        /// </summary>
        internal static void EnsureReplayWroteRow(MutationObserverContext hookContext, int affected)
        {
            if (affected <= 0 && ApprovalInterceptMutationHook.IsStampedReplay(hookContext))
                throw ApprovalInterceptMutationHook.ReplayWroteNoRow(
                    $"{hookContext.Table.TableSchema}.{hookContext.Table.DbName}");
        }

        /// <summary>
        /// Whether the row a keyed update addressed is there under the update's own predicate: what
        /// a zero count means on a dialect that may count only changed rows
        /// (<see cref="ISqlDialect.UpdateCountMayOmitUnchangedRows"/>). A locking read, so it sees
        /// the row the update saw and not the transaction's snapshot.
        /// </summary>
        internal static async Task<bool> UpdateTargetExistsAsync(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable table,
            Dictionary<string, object?> keyData, string whereSuffix, IReadOnlyList<SqlParameterInfo> extraParameters,
            CancellationToken cancellationToken)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT 1 FROM {dialect.TableReference(table.TableSchema, table.DbName)}{dialect.UpdateLockTableHint} " +
                $"WHERE {BuildKeyPredicate(dialect, table, keyData)}{whereSuffix}{dialect.UpdateLockClause};";
            cmd.Transaction = transaction;
            AddParameters(cmd, keyData);
            AddExtraParameters(cmd, extraParameters);
            return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
        }

        internal const string ConcurrencyConflictMessage =
            "The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.";

        /// <summary>
        /// Builds the <c>INSERT INTO tableRef(cols) VALUES(placeholders)</c> prefix
        /// shared by the single-row and batch inserts (callers append their own
        /// terminator: a RETURNING/identity clause, or a bare <c>;</c>). Columns and
        /// value placeholders are drawn from one snapshot of the column set so they
        /// stay positionally paired. No columns renders the dialect's
        /// <see cref="ISqlDialect.EmptyInsertValues"/>, so the database fills every column.
        /// A restore passes its <paramref name="identityInsert"/> here and to <see cref="ExecuteInsert"/>.
        /// </summary>
        public static string BuildInsertInto(
            ISqlDialect dialect, IDbTable table, string tableRef, IEnumerable<string> columns, IdentityInsertSyntax? identityInsert = null)
        {
            var cols = columns.ToList();
            if (cols.Count == 0)
                return $"INSERT INTO {tableRef}{dialect.EmptyInsertValues}";
            var columnList = string.Join(",", cols.Select(dialect.EscapeIdentifier));
            var valueList = string.Join(",", cols.Select(c => ValuePlaceholder(dialect, table, c)));
            return $"INSERT INTO {tableRef}({columnList}){identityInsert?.BeforeValues} VALUES({valueList})";
        }

        /// <summary>
        /// Builds the full <c>UPDATE tableRef SET … WHERE …suffix;</c> statement shared
        /// by the single-row update, batch update, and the soft-delete DELETE→UPDATE
        /// rewrite. <paramref name="whereSuffix"/> carries a transformer's ANDed
        /// AdditionalFilter (empty when none).
        /// </summary>
        public static string BuildUpdateSql(ISqlDialect dialect, IDbTable table, string tableRef,
            IEnumerable<string> setColumns, IReadOnlyDictionary<string, object?> keyValues, string whereSuffix)
        {
            var setClause = string.Join(",", setColumns.Select(c => SetAssignment(dialect, table, c)));
            var whereClause = BuildKeyPredicate(dialect, table, keyValues);
            return $"UPDATE {tableRef} SET {setClause} WHERE {whereClause}{whereSuffix};";
        }

        /// <summary>
        /// Builds the filtered set-update statement: <c>UPDATE tableRef SET … WHERE whereSql;</c>.
        /// Unlike <see cref="BuildUpdateSql"/> there is NO key predicate — the caller-supplied
        /// filter ANDed with the transformers' row scope IS the entire WHERE, already rendered
        /// (and parameterized) by the filtered-update pipeline, which is the only legal caller.
        /// </summary>
        public static string BuildFilteredUpdateSql(ISqlDialect dialect, IDbTable table, string tableRef,
            IEnumerable<string> setColumns, string whereSql)
        {
            var setClause = string.Join(",", setColumns.Select(c => SetAssignment(dialect, table, c)));
            return $"UPDATE {tableRef} SET {setClause} WHERE {whereSql};";
        }

        /// <summary>
        /// Builds the full <c>DELETE FROM tableRef WHERE …suffix;</c> statement shared by
        /// the single-row and batch hard-delete paths. <paramref name="whereSuffix"/>
        /// carries a transformer's ANDed AdditionalFilter (empty when none).
        /// </summary>
        public static string BuildDeleteSql(ISqlDialect dialect, IDbTable table, string tableRef,
            IReadOnlyDictionary<string, object?> keyValues, string whereSuffix)
            => $"DELETE FROM {tableRef} WHERE {BuildKeyPredicate(dialect, table, keyValues)}{whereSuffix};";

        public static string BuildExistsSql(ISqlDialect dialect, IDbTable table, string tableRef, IReadOnlyDictionary<string, object?> keyValues)
            => $"SELECT 1 FROM {tableRef} WHERE {BuildKeyPredicate(dialect, table, keyValues)};";

        public static string BuildFilteredCountSql(string tableRef, string whereSql)
            => $"SELECT COUNT(*) FROM {tableRef} WHERE {whereSql};";

        /// <summary>
        /// The one way a single row is inserted. Runs the INSERT with its identity read (a RETURNING clause or a trailing
        /// <c>SELECT LastInsertedIdentity</c>) and reports both the identity and the REAL number of
        /// rows the INSERT changed. A trigger can drop the row (SQLite <c>RAISE(IGNORE)</c>, a
        /// Postgres BEFORE trigger returning NULL), so "returned without throwing" is not "wrote one
        /// row" (invariant 8b).
        ///
        /// <para>The count is read in the same SELECT as the identity where the dialect reads its own
        /// (<see cref="ISqlDialect.StatementRowCountExpression"/>), else it is the reader's
        /// <see cref="DbDataReader.RecordsAffected"/>, read after every result set is drained. It is
        /// clamped to 1 because the statement inserts one VALUES row. The identity keeps
        /// ExecuteScalar's shape: null when no row came back, <see cref="DBNull"/> for a SQL NULL.</para>
        /// </summary>
        /// <param name="transaction">Null on a connection whose transaction is SQL-level (a tree save's own).</param>
        /// <param name="insertInto">The INSERT (<see cref="BuildInsertInto"/>), without a terminator.</param>
        /// <param name="returning">The dialect's RETURNING clause for the key, or null when it has none.</param>
        /// <param name="identityInsert">The <see cref="IdentityInsertFor"/> of a restored row, null for every other insert.</param>
        public static async ValueTask<(object? Identity, int AffectedRows)> ExecuteInsert(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, string insertInto, string? returning,
            Dictionary<string, object?> data, CancellationToken cancellationToken = default, IdentityInsertSyntax? identityInsert = null)
        {
            using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            AddParameters(cmd, data);

            if (returning is null && dialect.StatementRowCountExpression is { } rowCount)
            {
                cmd.CommandText = $"{identityInsert?.Before}{insertInto};SELECT {dialect.LastInsertedIdentity} ID, {rowCount} {CountedWrite.CountColumn};{identityInsert?.After}";
                var last = await CountedWrite.ReadLastRowAsync(cmd, cancellationToken, "ID", CountedWrite.CountColumn);
                var inserted = Math.Clamp(CountedWrite.ToCount(last[1]), 0, 1);
                return (inserted == 0 ? null : last[0], inserted);
            }

            var readIdentity = returning ?? $";SELECT {dialect.LastInsertedIdentity} ID";
            cmd.CommandText = $"{identityInsert?.Before}{insertInto}{readIdentity};{identityInsert?.After}";

            object? identity = null;
            var identityRead = false;
            int recordsAffected;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                do
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (identityRead || reader.FieldCount == 0)
                            continue;
                        identity = reader.GetValue(0);
                        identityRead = true;
                    }
                } while (await reader.NextResultAsync(cancellationToken));
                await reader.CloseAsync();
                recordsAffected = reader.RecordsAffected;
            }

            // No row written means no identity: SQLite's last_insert_rowid() would otherwise hand
            // back the PREVIOUS insert's key for a row the trigger dropped.
            var affected = Math.Clamp(recordsAffected, 0, 1);
            return (affected == 0 ? null : identity, affected);
        }

        /// <summary>
        /// What the insert that restores a deleted row needs to store the numbers the row had
        /// (<see cref="ISqlDialect.IdentityInsert"/>), or null when it names no identity column.
        /// </summary>
        internal static IdentityInsertSyntax? IdentityInsertFor(
            ISqlDialect dialect, IDbTable table, string tableRef, IEnumerable<string> columns)
            => columns.Any(name => table.ColumnLookup.TryGetValue(name, out var column) && column.IsIdentity)
                ? dialect.IdentityInsert(tableRef)
                : null;

        /// <summary>
        /// The key of the row one single-row insert wrote, as a column → value map, or null when
        /// it cannot be known. A single-column key reads the identity read-back when that value IS
        /// the key: the column is an identity column (SCOPE_IDENTITY, LAST_INSERT_ID,
        /// last_insert_rowid, a sequence) or the dialect returned the key column itself
        /// (<see cref="ISqlDialect.InsertReturnsKeyColumn"/>, PostgreSQL's <c>RETURNING key</c>).
        /// Otherwise, and for every column of a composite key, the written value is the key. The
        /// one resolution the insert field's answer (<see cref="DbTableMutateResolver"/>) and the
        /// write scope's after-insert check share.
        /// </summary>
        internal static Dictionary<string, object?>? InsertedKey(
            ISqlDialect dialect, IDbTable table, IReadOnlyDictionary<string, object?> data, object? identity)
        {
            var keyColumns = table.KeyColumns.ToList();
            if (keyColumns.Count == 0)
                return null;
            var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (keyColumns.Count == 1
                && identity is not null and not DBNull
                && (keyColumns[0].IsIdentity || dialect.InsertReturnsKeyColumn(new[] { keyColumns[0].ColumnName })))
            {
                key[keyColumns[0].ColumnName] = HandleDecimals(identity);
                return key;
            }
            foreach (var column in keyColumns)
            {
                var supplied = data.FirstOrDefault(kv => string.Equals(kv.Key, column.ColumnName, StringComparison.OrdinalIgnoreCase));
                if (supplied.Key is null || supplied.Value is null)
                    return null;
                key[column.ColumnName] = supplied.Value;
            }
            return key;
        }

        /// <summary>The columns of <paramref name="dbColumns"/> (DB names) outside the table's primary key.</summary>
        internal static string[] NonKeyColumns(IDbTable table, IEnumerable<string> dbColumns)
            => dbColumns.Where(name => !(table.ColumnLookup.TryGetValue(name, out var column) && column.IsPrimaryKey)).ToArray();

        /// <summary>The written column set of one row, the grouping key of a multi-row insert.</summary>
        internal static string ColumnSetKey(IReadOnlyDictionary<string, object?> row)
            => string.Join("\u0000", row.Keys.Order(StringComparer.OrdinalIgnoreCase));

        /// <summary>The key of an updated or deleted row, from its data: a value, or a column → value map.</summary>
        internal static object? KeyOf(IDbTable table, IDictionary<string, object?> data)
        {
            var keyColumns = table.KeyColumns.Select(k => k.ColumnName).ToList();
            return keyColumns.Count == 1
                ? data.TryGetValue(keyColumns[0], out var value) ? value : null
                : keyColumns.ToDictionary(c => c, c => data.TryGetValue(c, out var v) ? v : null, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether <paramref name="table"/>'s inserts can share one statement on <paramref name="dialect"/>.
        /// Never on a <c>policy-write-scope</c> table: each row's scope check must see the rows
        /// written before it in the same batch or save level, so each row is checked and written
        /// in turn (a <c>_batch</c> run asks <see cref="CanInsertCheckedRun"/>). Never on a
        /// <c>policy-self-deny</c> table either: each inserted row is re-read to refuse the
        /// caller's own row (SelfDenyGuard.InsertCheck).
        /// </summary>
        internal static bool CanInsertMany(ISqlDialect dialect, IDbTable table)
            => dialect.OrderedInsertReturningParameterLimit is not null && table.KeyColumns.Any()
               && !ChecksEachInsertedRow(table);

        /// <summary>
        /// Whether every inserted row of <paramref name="table"/> is re-read after its statement
        /// (<c>policy-write-scope</c>, <c>policy-self-deny</c>), so its inserts take one statement each.
        /// </summary>
        internal static bool ChecksEachInsertedRow(IDbTable table)
            => WriteScope.AppliesTo(table) || PolicyConfigCollector.FromTable(table).SelfDenyColumns.Count > 0;

        /// <summary>
        /// <see cref="CanInsertMany"/> for a caller that checks the write scope of the whole run
        /// itself, before and after the statement (<see cref="WriteScopeGuard.InsertRunCheck"/>),
        /// and can undo it.
        /// </summary>
        internal static bool CanInsertCheckedRun(ISqlDialect dialect, IDbTable table)
            => dialect.OrderedInsertReturningParameterLimit is not null && table.KeyColumns.Any()
               && PolicyConfigCollector.FromTable(table).SelfDenyColumns.Count == 0;

        /// <summary>
        /// Inserts <paramref name="rows"/>, which all write the same <paramref name="columns"/>, with
        /// as few multi-row <c>INSERT … VALUES (…),(…) RETURNING &lt;keys&gt;</c> statements as the
        /// dialect's parameter limit allows (one for any set under it), and returns each row's key
        /// in row order: the key value for a single-column key, a column → value map for a
        /// composite key. Values bind by position (<c>@p0…</c>), the namespace no column name can
        /// take. A statement that returns fewer keys than it had rows (a trigger dropped one)
        /// throws, rolling the write back: its keys could no longer be matched to its rows.
        /// </summary>
        public static async ValueTask<object?[]> ExecuteInsertMany(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable table,
            IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            CancellationToken cancellationToken = default)
            => (await ExecuteInsertManyReturning(
                conn, transaction, dialect, table, columns, rows, Array.Empty<string>(), cancellationToken)).Keys;

        /// <summary>
        /// <see cref="ExecuteInsertMany"/>, which also returns each row's <paramref name="imageColumns"/>
        /// as its INSERT left them: after defaults and BEFORE triggers, before any AFTER trigger.
        /// <see cref="StoredRowVersion"/> may be one of them.
        /// </summary>
        internal static async ValueTask<(object?[] Keys, IReadOnlyDictionary<string, object?>[] Images)> ExecuteInsertManyReturning(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable table,
            IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyCollection<string> imageColumns, CancellationToken cancellationToken = default, bool scopeIsChecked = false)
        {
            // Never write the rows of a write-scoped table unchecked: CanInsertMany keeps it off
            // this path, but for a caller that checks the run itself (CanInsertCheckedRun).
            if (scopeIsChecked ? !CanInsertCheckedRun(dialect, table) : ChecksEachInsertedRow(table))
                throw new InvalidOperationException("A policy-write-scope or policy-self-deny table inserts one row per statement.");
            var parameterLimit = dialect.OrderedInsertReturningParameterLimit
                ?? throw new BifrostExecutionError(
                    $"Inserting many rows in one statement needs a database that returns their keys in row order; {dialect.GetType().Name} does not.");
            var keyColumns = table.KeyColumns.Select(k => k.ColumnName).ToList();
            if (keyColumns.Count == 0)
                throw new BifrostExecutionError($"Inserting many rows in one statement needs a primary key to return; '{table.DbName}' has none.");
            if (columns.Count == 0)
                throw new BifrostExecutionError("Inserting many rows in one statement needs at least one column per row.");

            var returning = string.Join(",", keyColumns.Concat(imageColumns).Select(c => ImageColumn(dialect, c)));
            var rowsPerStatement = Math.Max(1, parameterLimit / columns.Count);

            using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
            var keys = new object?[rows.Count];
            var images = new IReadOnlyDictionary<string, object?>[imageColumns.Count == 0 ? 0 : rows.Count];
            for (var start = 0; start < rows.Count; start += rowsPerStatement)
            {
                var count = Math.Min(rowsPerStatement, rows.Count - start);
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = $"{BindInsertValues(cmd, dialect, table, columns, rows, start, count)} RETURNING {returning};";

                var returned = 0;
                await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (returned == count)
                            throw new BifrostExecutionError("A multi-row insert returned more keys than it had rows.");
                        keys[start + returned] = keyColumns.Count == 1
                            ? HandleDecimals(reader.GetValue(0))
                            : keyColumns.Select((k, i) => (k, HandleDecimals(reader.GetValue(i))))
                                .ToDictionary(p => p.k, p => p.Item2, StringComparer.OrdinalIgnoreCase);
                        if (imageColumns.Count > 0)
                            images[start + returned] = ReadImage(reader, imageColumns, keyColumns.Count);
                        returned++;
                    }
                }
                if (returned != count)
                    throw new BifrostExecutionError(
                        $"A multi-row insert into '{table.DbName}' wrote {returned} of {count} rows (a trigger dropped one), so its keys cannot be matched to its rows.");
            }
            return (keys, images);
        }

        /// <summary>
        /// Inserts <paramref name="rows"/>, which all write the same columns, in row order with as few
        /// multi-row statements as <paramref name="parameterLimit"/> allows, returning nothing: the
        /// engine's own rows (a change-history trail), never a caller's.
        /// </summary>
        internal static async ValueTask InsertOwnRows(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable table,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int parameterLimit, CancellationToken cancellationToken)
        {
            if (rows.Count == 0)
                return;
            using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
            var columns = rows[0].Keys.ToList();
            var rowsPerStatement = Math.Max(1, parameterLimit / columns.Count);
            for (var start = 0; start < rows.Count; start += rowsPerStatement)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = BindInsertValues(
                    cmd, dialect, table, columns, rows, start, Math.Min(rowsPerStatement, rows.Count - start)) + ";";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // INSERT INTO t(columns) VALUES (…),(…) for rows[start..start+count], its values bound by position on cmd.
        private static string BindInsertValues(
            DbCommand cmd, ISqlDialect dialect, IDbTable table, IReadOnlyList<string> columns,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int start, int count)
        {
            var columnTypes = columns.Select(c => table.ColumnLookup.TryGetValue(c, out var col) ? col.ParameterDataType : null).ToList();
            var values = new System.Text.StringBuilder();
            var index = 0;
            for (var r = 0; r < count; r++)
            {
                values.Append(r == 0 ? "(" : ",(");
                for (var c = 0; c < columns.Count; c++)
                {
                    if (c > 0) values.Append(',');
                    values.Append(dialect.CastParameterReference(
                        $"{dialect.ParameterPrefix}{SqlParameterNames.Generated(index)}", columnTypes[c]));
                    AddPositionalParameter(cmd, index, rows[start + r][columns[c]]);
                    index++;
                }
                values.Append(')');
            }
            return $"INSERT INTO {dialect.TableReference(table.TableSchema, table.DbName)}({string.Join(",", columns.Select(dialect.EscapeIdentifier))}) VALUES {values}";
        }

        /// <summary>
        /// The <paramref name="columns"/> of every row whose <paramref name="keyColumns"/> hold one of
        /// <paramref name="keys"/> (each column → value), read in as few statements as
        /// <paramref name="parameterLimit"/> allows, in no particular order, under
        /// <paramref name="locking"/> or without a lock. A row outside <paramref name="scope"/> is
        /// neither returned nor locked.
        /// </summary>
        internal static async Task<List<IReadOnlyDictionary<string, object?>>> LoadRowsByKeys(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable table,
            IReadOnlyList<ColumnDto> keyColumns, IReadOnlyCollection<string> columns,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> keys, int parameterLimit, CancellationToken cancellationToken,
            (string TableHint, string Clause) locking = default, TableFilter? scope = null)
        {
            var scopeParameters = new SqlParameterCollection();
            var scopeSql = scope is null ? "" : $" AND ({scope.RenderForMutation(dialect, scopeParameters).Sql})";
            var scopeValues = scopeParameters.Parameters;
            var select = $"SELECT {string.Join(",", columns.Select(c => ImageColumn(dialect, c)))} " +
                         $"FROM {dialect.TableReference(table.TableSchema, table.DbName)}{locking.TableHint} WHERE ";
            // Rows are locked in key order, so two batches that share rows do not deadlock on them here.
            var order = locking == default
                ? ""
                : $" ORDER BY {string.Join(",", keyColumns.Select(c => dialect.EscapeIdentifier(c.ColumnName)))}";
            var keysPerStatement = Math.Max(1, (parameterLimit - scopeValues.Count) / keyColumns.Count);
            // A composite key is one OR term, and SQLite refuses an expression deeper than 1000.
            if (keyColumns.Count > 1)
                keysPerStatement = Math.Min(keysPerStatement, 500);
            var loaded = new List<IReadOnlyDictionary<string, object?>>(keys.Count);
            for (var start = 0; start < keys.Count; start += keysPerStatement)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                // The scope's parameters hold the first generated names.
                var index = scopeValues.Count;
                string Bind(IReadOnlyDictionary<string, object?> key, ColumnDto column)
                {
                    AddPositionalParameter(cmd, index, key[column.ColumnName]);
                    return dialect.CastParameterReference(
                        $"{dialect.ParameterPrefix}{SqlParameterNames.Generated(index++)}", column.ParameterDataType);
                }
                var page = keys.Skip(start).Take(keysPerStatement);
                cmd.CommandText = select + "(" + (keyColumns.Count == 1
                    ? $"{dialect.EscapeIdentifier(keyColumns[0].ColumnName)} IN ({string.Join(",", page.Select(k => Bind(k, keyColumns[0])))})"
                    : string.Join(" OR ", page.Select(k =>
                        $"({string.Join(" AND ", keyColumns.Select(c => $"{dialect.EscapeIdentifier(c.ColumnName)} = {Bind(k, c)}"))})")))
                    + $"){scopeSql}{order}{locking.Clause};";
                AddExtraParameters(cmd, scopeValues);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    loaded.Add(ReadImage(reader, columns, 0));
            }
            return loaded;
        }

        /// <summary>
        /// Asks <see cref="ExecuteInsertManyReturning"/> and <see cref="LoadRowsByKeys"/> for the
        /// row's stored version (<see cref="ISqlDialect.StoredRowVersionExpression"/>) under this name,
        /// which no column can have.
        /// </summary>
        internal const string StoredRowVersion = "\0version";

        private static string ImageColumn(ISqlDialect dialect, string column)
            => column != StoredRowVersion
                ? dialect.EscapeIdentifier(column)
                : dialect.StoredRowVersionExpression
                  ?? throw new InvalidOperationException($"{dialect.GetType().Name} has no stored row version.");

        private static Dictionary<string, object?> ReadImage(DbDataReader reader, IReadOnlyCollection<string> columns, int offset)
        {
            var image = new Dictionary<string, object?>(columns.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
                image[column] = DbCell.ReadOrNull(reader, offset++);
            return image;
        }

        // transaction may be null when the caller manages the transaction at the SQL
        // level (dialect BEGIN/COMMIT keywords) rather than through the ADO.NET
        // DbTransaction API — the TreeSync path. A null cmd.Transaction then runs the
        // command on the connection's ambient (SQL-level) transaction.
        //
        // Returns no count: a write whose count matters goes through ExecuteCountedWrite.
        public static async Task ExecuteNonQuery(DbConnection conn, DbTransaction? transaction, string sql,
            Dictionary<string, object?> data, CancellationToken cancellationToken = default)
        {
            using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            AddParameters(cmd, data);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Runs one INSERT, UPDATE or DELETE and returns the rows it changed, by the statement's own
        /// count (<see cref="CountedWrite"/>). <paramref name="transaction"/> may be null as for
        /// <see cref="ExecuteNonQuery"/>.
        /// </summary>
        public static async Task<int> ExecuteCountedWrite(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, string sql,
            Dictionary<string, object?> data, IReadOnlyList<SqlParameterInfo>? extraParameters = null, CancellationToken cancellationToken = default)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            AddParameters(cmd, data);
            AddExtraParameters(cmd, extraParameters);
            return await cmd.ExecuteCountedWriteAsync(dialect, cancellationToken);
        }

        /// <summary>
        /// Reads the current state-machine column for the keyed row inside the update
        /// transaction, so a state-transition transformer can gate on it. Returns null
        /// when the table has no state machine or no key values were supplied.
        ///
        /// <para>The read is narrowed by the SAME row scope the update itself carries —
        /// the transformer chain's AdditionalFilter (tenant, policy row-scope,
        /// soft-delete). Keying it on the primary key ALONE let the state-machine
        /// transformer gate on a row the caller cannot write: a transition the victim's
        /// stored state permits returned success (a zero-row no-op), while one it
        /// forbids returned a denial, so the caller could walk another tenant's state
        /// space one guess at a time. Scoped, an unreachable row reads as no row at all,
        /// the transformer denies, and the answer is byte-identical to a row that does
        /// not exist (.claude/rules/protocol-adapter-security.md invariant 2). This is
        /// the read counterpart of invariant 8(c): the write already scoped itself, so
        /// the read that gates it must scope itself the same way.</para>
        ///
        /// <para>The read takes the dialect's update lock (see
        /// <see cref="BuildStateMachineLoadSql"/>), so a concurrent transition of the same
        /// row waits for this transaction instead of validating against the same stale
        /// state. The lock alone is not the whole guard — SQLite has no row lock and a
        /// lock does not survive a dialect that ignores it — so the state-machine
        /// transformer also ANDs <c>state = loaded state</c> into the UPDATE and flags a
        /// zero-row result as CONFLICT.</para>
        /// </summary>
        public static async Task<IReadOnlyDictionary<string, object?>?> LoadCurrentStateMachineRow(
            DbConnection conn,
            DbTransaction? transaction,
            ISqlDialect dialect,
            IDbTable table,
            Dictionary<string, object?> keyData,
            IMutationTransformers transformers,
            MutationTransformContext scopeContext,
            CancellationToken cancellationToken = default)
        {
            var definition = StateMachineConfigCollector.FromTable(table);
            if (definition is null || keyData.Count == 0)
                return null;

            var scope = RenderAdditionalFilter(
                (await RowScopeAsync(table, MutationType.Update, keyData, transformers, scopeContext)).AdditionalFilter, dialect);

            var sql = BuildStateMachineLoadSql(dialect, table, definition.StateColumn, keyData, scope.WhereSuffix);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            AddParameters(cmd, keyData);
            AddExtraParameters(cmd, scope.Parameters);
            var currentState = await cmd.ExecuteScalarAsync(cancellationToken);
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [definition.StateColumn] = currentState == DBNull.Value ? null : currentState,
            };
        }

        /// <summary>
        /// Builds the locked current-state read run by <see cref="LoadCurrentStateMachineRow"/>:
        /// the same update-lock forms as <see cref="BuildSelectRowByKeySql"/> (SQL Server's
        /// <c>WITH (UPDLOCK)</c> after the table reference, Postgres/MySQL <c>FOR UPDATE</c>
        /// after the WHERE, nothing on SQLite), with the caller's row scope ANDed onto the
        /// key predicate ahead of the locking clause.
        /// </summary>
        public static string BuildStateMachineLoadSql(
            ISqlDialect dialect, IDbTable table, string stateColumn, IReadOnlyDictionary<string, object?> keyValues, string scopeWhereSuffix)
        {
            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            return $"SELECT {dialect.EscapeIdentifier(stateColumn)} FROM {tableRef}{dialect.UpdateLockTableHint} " +
                   $"WHERE {BuildKeyPredicate(dialect, table, keyValues)}{scopeWhereSuffix}{dialect.UpdateLockClause};";
        }

        /// <summary>
        /// Asks the mutation transformer chain — the SAME chain the write runs, never a
        /// second hand-rolled construction of tenant/policy scope (invariant 4) — which
        /// rows this caller may write on this table: the answer's <c>AdditionalFilter</c>.
        ///
        /// <para>The probe payload is the PRIMARY KEY ONLY, deliberately: row scope is a
        /// property of the caller and the table, so the key is all a scope-contributing
        /// transformer needs. Passing the full payload would drag in the optimistic
        /// concurrency token's predicate, and a stale token would then make the state
        /// load read as "no such row" — reporting a lost update as an illegal transition
        /// instead of the CONFLICT the write itself raises. Omitting the state column
        /// also keeps the state-machine transformer itself a no-op here, so the probe
        /// cannot deny on the very question it exists to answer.</para>
        ///
        /// <para>The state load keeps only the filter. Rewritten data, errors and flags are
        /// discarded: the real chain run that follows produces them against the loaded state, and
        /// that probe must never be the thing that aborts a mutation.</para>
        /// </summary>
        internal static ValueTask<MutationTransformResult> RowScopeAsync(
            IDbTable table,
            MutationType mutationType,
            Dictionary<string, object?> keyData,
            IMutationTransformers transformers,
            MutationTransformContext scopeContext,
            bool skipApplicationBand = false)
            => transformers.TransformAsync(
                table,
                mutationType,
                new Dictionary<string, object?>(keyData, StringComparer.OrdinalIgnoreCase),
                scopeContext.ForRowScope(skipApplicationBand));

        /// <summary>
        /// Reads the named columns of one keyed row inside the caller's transaction, for a
        /// hook that must observe the row itself rather than the mutation's write inputs —
        /// the change-history before-image (read before the write) and after-image (read
        /// after it, so DB defaults and triggers are reflected, not guessed).
        ///
        /// The predicate is the primary key ONLY: it is deliberately NOT narrowed by the
        /// mutation's tenant/policy/soft-delete filter. Narrowing here would need a second,
        /// parallel construction of that filter, and a subtly different one would silently
        /// drop a before-image for a legitimate write. The caller's own write carries the
        /// narrowed predicate, so an out-of-scope row is one the write affects zero rows of
        /// — and a zero-row write records no history, which discards the read. The row is
        /// therefore never recorded anywhere the narrowed write did not itself reach.
        ///
        /// Returns null when no row matches the key.
        ///
        /// <paramref name="forUpdate"/> makes the read take the dialect's update lock
        /// (<see cref="ISqlDialect.UpdateLockTableHint"/> / <see cref="ISqlDialect.UpdateLockClause"/>)
        /// so the row cannot be changed by a concurrent transaction between this read and
        /// the write it precedes. ONLY the before-image capture passes true: the
        /// after-image read-back runs after the write inside the same transaction, so the
        /// write itself already holds an exclusive lock on the row and a hint there would
        /// be redundant. Ordinary reads are unaffected.
        /// </summary>
        public static async Task<IReadOnlyDictionary<string, object?>?> LoadRowByKey(
            DbConnection conn,
            DbTransaction? transaction,
            ISqlDialect dialect,
            IDbTable table,
            IReadOnlyCollection<string> columns,
            Dictionary<string, object?> keyData,
            bool forUpdate = false,
            CancellationToken cancellationToken = default,
            TableFilter? rowScope = null)
            => await LoadRowByKeyLocked(conn, transaction, dialect, table, columns, keyData,
                forUpdate ? (dialect.UpdateLockTableHint, dialect.UpdateLockClause) : ("", ""),
                cancellationToken, rowScope);

        /// <summary>
        /// <c>LoadRowByKey</c> under an explicit lock: <paramref name="locking"/> is the table hint and the trailing
        /// clause the read takes (both empty for a plain read), such as the dialect's
        /// <see cref="ISqlDialect.ReferenceLockTableHint"/> / <see cref="ISqlDialect.ReferenceLockClause"/>.
        /// </summary>
        public static async Task<IReadOnlyDictionary<string, object?>?> LoadRowByKeyLocked(
            DbConnection conn,
            DbTransaction? transaction,
            ISqlDialect dialect,
            IDbTable table,
            IReadOnlyCollection<string> columns,
            Dictionary<string, object?> keyData,
            (string TableHint, string Clause) locking,
            CancellationToken cancellationToken = default,
            TableFilter? rowScope = null)
        {
            if (columns.Count == 0 || keyData.Count == 0)
                return null;

            var scope = RenderAdditionalFilter(rowScope, dialect);
            var sql = BuildSelectRowByKeyLockedSql(dialect, table, columns, keyData, locking, scope.WhereSuffix);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            AddParameters(cmd, keyData);
            DbParameterBinder.AddExtraParameters(cmd, scope.Parameters);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;

            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var value = await reader.IsDBNullAsync(i, cancellationToken) ? null : DbCell.Read(reader, i);
                row[reader.GetName(i)] = value;
            }
            return row;
        }

        /// <summary>
        /// Builds the keyed single-row SELECT run by <see cref="LoadRowByKey"/>. With
        /// <paramref name="forUpdate"/> the dialect's update-lock forms are applied: the
        /// table hint sits after the FROM table reference (SQL Server's
        /// <c>WITH (UPDLOCK)</c>) and the locking clause after the WHERE clause
        /// (Postgres/MySQL <c>FOR UPDATE</c>); SQLite emits neither (whole-database write
        /// locking already serializes writers). Without it the statement is a plain SELECT.
        /// <paramref name="rowScopeWhereSuffix"/> narrows the row ahead of the locking clause.
        /// </summary>
        public static string BuildSelectRowByKeySql(
            ISqlDialect dialect,
            IDbTable table,
            IReadOnlyCollection<string> columns,
            IReadOnlyDictionary<string, object?> keyValues,
            bool forUpdate,
            string rowScopeWhereSuffix = "")
            => BuildSelectRowByKeyLockedSql(dialect, table, columns, keyValues,
                forUpdate ? (dialect.UpdateLockTableHint, dialect.UpdateLockClause) : ("", ""), rowScopeWhereSuffix);

        /// <summary>The keyed single-row SELECT under an explicit table hint and trailing lock clause.</summary>
        public static string BuildSelectRowByKeyLockedSql(
            ISqlDialect dialect,
            IDbTable table,
            IReadOnlyCollection<string> columns,
            IReadOnlyDictionary<string, object?> keyValues,
            (string TableHint, string Clause) locking,
            string rowScopeWhereSuffix = "")
        {
            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            var columnList = string.Join(",", columns.Select(dialect.EscapeIdentifier));
            return $"SELECT {columnList} FROM {tableRef}{locking.TableHint} WHERE {BuildKeyPredicate(dialect, table, keyValues)}{rowScopeWhereSuffix}{locking.Clause};";
        }

        /// <summary>
        /// Renders a transformer's <see cref="TableFilter"/> into an AND-prefixed WHERE
        /// suffix and its bound parameters (empty when no transformer contributed a
        /// filter). ANDed so it narrows — never replaces — the primary-key predicate.
        /// </summary>
        public static (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters) RenderAdditionalFilter(
            TableFilter? filter, ISqlDialect dialect)
        {
            if (filter == null)
                return ("", Array.Empty<SqlParameterInfo>());

            var parameters = new SqlParameterCollection();
            var rendered = filter.RenderForMutation(dialect, parameters);
            return ($" AND ({rendered.Sql})", parameters.Parameters);
        }
    }
}
