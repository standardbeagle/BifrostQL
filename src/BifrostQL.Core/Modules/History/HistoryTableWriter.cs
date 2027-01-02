using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Modules.Deferred.DeferredErasedRows;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>
    /// The built-in history writer (<c>history-writer: table</c>, the default): one row per
    /// change in the table's <c>history-table</c>, carrying the
    /// <see cref="MetadataKeys.History.HistoryColumns"/> contract that ModelConfigValidator
    /// checks at model load and the generated <c>&lt;table&gt;History</c> field reads back.
    /// </summary>
    public sealed class HistoryTableWriter : IHistoryWriter
    {
        public string Name => MetadataKeys.History.DefaultWriter;

        public async ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context)
        {
            var historyRow = RowOf(record);
            var historyTable = ResolveHistoryTable(context.Model!, record.Table);
            var tableRef = context.Dialect!.TableReference(historyTable.TableSchema, historyTable.DbName);
            var sql = MutationCommandExecutor.BuildInsertInto(
                context.Dialect, historyTable, tableRef, historyRow.Keys) + ";";

            await MutationCommandExecutor.ExecuteNonQuery(
                context.Connection!, context.Transaction, sql, historyRow, cancellationToken: context.CancellationToken);
        }

        /// <summary>Stores the records of one table's insert run, in order, as <see cref="WriteAsync"/> stores each.</summary>
        internal static ValueTask WriteRunAsync(IReadOnlyList<HistoryRecord> records, MutationSetContext context, int parameterLimit)
            => MutationCommandExecutor.InsertOwnRows(
                context.Connection, context.Transaction, context.Dialect!, ResolveHistoryTable(context.Model!, context.Table),
                records.Select(RowOf).ToList(), parameterLimit, context.CancellationToken);

        private static Dictionary<string, object?> RowOf(HistoryRecord record)
        {
            var historyRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [MetadataKeys.History.Column.Entity] = record.Entity,
                [MetadataKeys.History.Column.EntityId] = EntityIdOf(record.Key),
                [MetadataKeys.History.Column.Op] = record.Operation.ToString().ToLowerInvariant(),
                [MetadataKeys.History.Column.Actor] = record.Actor?.ToString(),
                [MetadataKeys.History.Column.ChangedAt] = record.ChangedAt,
                [MetadataKeys.History.Column.Before] = record.Before is null ? null : JsonSerializer.Serialize(record.Before),
                [MetadataKeys.History.Column.After] = record.After is null ? null : JsonSerializer.Serialize(record.After),
                [MetadataKeys.History.Column.ChangedColumns] = JsonSerializer.Serialize(record.ChangedColumns),
                // id is an identity column, so it is omitted from the INSERT column list.
            };

            // A tenant-filtered table materializes its tenant scope value into the trail
            // row's own column (validated to exist at model load), because history reads
            // are authorized by plain column predicates against the trail itself.
            if (record.TenantScopeColumn is not null)
                historyRow[record.TenantScopeColumn] = record.TenantScopeValue;
            // The auto-filter columns the history table carries, for the same reason.
            foreach (var (column, value) in record.AutoFilterValues)
                historyRow[column] = value;
            return historyRow;
        }

        /// <summary>
        /// The right-to-erasure trail policy: TOMBSTONE, not append.
        /// <list type="number">
        ///   <item>it PURGES the entity's existing trail rows (the before/after images from
        ///     prior inserts/updates — themselves the erased PII) via a direct dialect DELETE
        ///     on the purge's own transaction, so no PII survives the erasure;</item>
        ///   <item>it records ONE payload-free tombstone (<c>op='erase'</c>, before/after
        ///     both null) so the FACT of erasure — who, when, which entity — stays auditable
        ///     without the data.</item>
        /// </list>
        /// Both statements are direct SQL that never re-enter the mutation pipeline, so
        /// neither triggers history-of-history, and the erasure terminates by construction.
        /// </summary>
        public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context)
            => EraseRowsAsync(new[] { record }, context);

        // One statement purges at most this many trails, well under every engine's parameter limit.
        private const int RowsPerStatement = 500;
        // SQL Server and SQLite take far longer over few large inserts than over many small ones: 10,000 tombstones
        // took SQL Server 1.4 s at 250 values a statement and 7.9 s at 2,000.
        private const int TombstoneParameters = 250;

        /// <summary>Erases the rows of one table that <paramref name="records"/> name, as <see cref="EraseAsync"/> erases each.</summary>
        internal static async ValueTask EraseRowsAsync(IReadOnlyList<HistoryRecord> records, MutationObserverContext context)
        {
            if (records.Count == 0)
                return;
            var entity = records[0].Entity;
            var historyTable = ResolveHistoryTable(context.Model!, records[0].Table);
            var tableRef = context.Dialect!.TableReference(historyTable.TableSchema, historyTable.DbName);
            var tombstones = records.Select(TombstoneOf).ToList();

            // 1. Purge the entities' existing trail. entity_id is the row's serialized primary
            //    key (row-unique), so this reaches only these entities' trail — it cannot cross
            //    to another row, or, on a tenant-filtered table, to another tenant.
            foreach (var chunk in tombstones.Chunk(RowsPerStatement))
            {
                var entityIds = chunk.Select(t => (string)t[MetadataKeys.History.Column.EntityId]!).ToList();
                var purgeScope = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    [MetadataKeys.History.Column.Entity] = entity,
                };
                for (var i = 0; i < entityIds.Count; i++)
                    purgeScope[HistoryErasure.EntityIdParameter(i)] = entityIds[i];
                await MutationCommandExecutor.ExecuteNonQuery(
                    context.Connection!, context.Transaction,
                    HistoryErasure.BuildTrailPurgeSql(context.Dialect, historyTable, tableRef, entity, entityIds),
                    purgeScope, cancellationToken: context.CancellationToken);
            }

            // 2. Record the payload-free tombstones.
            await MutationCommandExecutor.InsertOwnRows(
                context.Connection!, context.Transaction, context.Dialect, historyTable, tombstones, TombstoneParameters, context.CancellationToken);
        }

        /// <summary>
        /// Takes the cleared columns out of every image in the row's trail and adds one entry
        /// (<c>op='clear'</c>, no images) that names them. The rest of each entry stays as it was.
        /// Direct SQL on the clear's own transaction, like <see cref="EraseAsync"/>.
        /// </summary>
        public async ValueTask ClearAsync(HistoryRecord record, MutationObserverContext context)
        {
            var (connection, transaction, dialect) = (context.Connection!, context.Transaction, context.Dialect!);
            var historyTable = ResolveHistoryTable(context.Model!, record.Table);
            var entry = RowOf(record);
            entry[MetadataKeys.History.Column.Op] = HistoryErasure.ClearOp;

            string[] images = { MetadataKeys.History.Column.Before, MetadataKeys.History.Column.After };
            var tableRef = dialect.TableReference(historyTable.TableSchema, historyTable.DbName);
            var id = dialect.EscapeIdentifier(MetadataKeys.History.Column.Id);
            var entityId = dialect.EscapeIdentifier(MetadataKeys.History.Column.EntityId);
            var found = new List<(object Id, string EntityId, string?[] Images)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                // Locking, so that it reads what is committed now and not the transaction's snapshot:
                // whoever wrote an entry of this row held the row until its own commit.
                select.CommandText =
                    $"SELECT {id}, {entityId}, {string.Join(", ", images.Select(dialect.EscapeIdentifier))} FROM {tableRef}{dialect.UpdateLockTableHint} " +
                    $"WHERE {HistoryErasure.TrailTest(dialect, historyTable, record.Entity, new[] { (string)entry[MetadataKeys.History.Column.EntityId]! })}" +
                    $"{dialect.UpdateLockClause};";
                DbParameterBinder.AddParameters(select, new Dictionary<string, object?>
                {
                    [MetadataKeys.History.Column.Entity] = record.Entity,
                    [MetadataKeys.History.Column.EntityId] = entry[MetadataKeys.History.Column.EntityId],
                });
                await using var reader = await select.ExecuteReaderAsync(context.CancellationToken);
                while (await reader.ReadAsync(context.CancellationToken))
                    found.Add((reader.GetValue(0), Convert.ToString(reader.GetValue(1))!, new[] { 2, 3 }.Select(i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i))).ToArray()));
            }

            var cleared = Retention.FieldClear.ValuesOf(record.Table, record.ChangedColumns).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var own = new HashSet<string>(StringComparer.Ordinal)
            {
                RowKey.Of(context.Model!, record.Table, record.Entity, (string)entry[MetadataKeys.History.Column.EntityId]!).Exact,
            };
            var ofRow = await EntriesOfAsync(
                connection, transaction, dialect, context.Model!, record.Table, record.Entity,
                found.Select(f => f.EntityId), own, tableHint: "", context.CancellationToken);
            foreach (var (entryId, name, stored) in found)
            {
                if (!ofRow.ContainsKey(name))
                    continue;
                var rewritten = new Dictionary<string, object?>();
                for (var i = 0; i < images.Length; i++)
                    if (stored[i] is { } image && WithoutColumns(image, cleared, record.Entity) is { } rest)
                        rewritten[images[i]] = rest;
                if (rewritten.Count == 0)
                    continue;
                var sql = $"UPDATE {tableRef} SET {string.Join(", ", rewritten.Keys.Select(c => DbParameterBinder.SetAssignment(dialect, historyTable, c)))} " +
                          $"WHERE {DbParameterBinder.KeyComparison(dialect, historyTable, MetadataKeys.History.Column.Id, entryId)};";
                rewritten[MetadataKeys.History.Column.Id] = entryId;
                if (await MutationCommandExecutor.ExecuteCountedWrite(
                        connection, transaction, dialect, sql, rewritten, cancellationToken: context.CancellationToken) != 1)
                    throw new BifrostExecutionError("The change history moved while a row's columns were cleared from it.")
                    {
                        ErrorCode = BifrostExecutionError.ConflictCode,
                    };
            }

            await MutationCommandExecutor.ExecuteNonQuery(
                connection, transaction,
                MutationCommandExecutor.BuildInsertInto(dialect, historyTable, tableRef, entry.Keys) + ";",
                entry, cancellationToken: context.CancellationToken);
        }

        /// <summary>
        /// For each of <paramref name="keys"/>, whether an image in the row's trail holds a value of one of
        /// <paramref name="columns"/>, that is, whether <see cref="ClearAsync"/> has something to remove.
        /// </summary>
        internal static async Task<bool[]> HoldsValuesAsync(
            DbConnection connection, ISqlDialect dialect, IDbModel model, IDbTable table,
            IReadOnlyList<Dictionary<string, object?>> keys, IReadOnlySet<string> columns, CancellationToken cancellationToken)
        {
            var held = new bool[keys.Count];
            var entity = $"{table.TableSchema}.{table.DbName}";
            var historyTable = ResolveHistoryTable(model, table);
            foreach (var chunk in Enumerable.Range(0, keys.Count).Chunk(RowsPerStatement))
            {
                var entityIds = chunk.Select(row => EntityIdOf(HistoryMutationHook.RecordedKey(model.TypeMapper, table, keys[row]))).ToList();
                await using var select = connection.CreateCommand();
                select.CommandText =
                    $"SELECT {string.Join(", ", new[] { MetadataKeys.History.Column.EntityId, MetadataKeys.History.Column.Before, MetadataKeys.History.Column.After }.Select(dialect.EscapeIdentifier))} " +
                    $"FROM {dialect.TableReference(historyTable.TableSchema, historyTable.DbName)}{dialect.CommittedRowsTableHint} " +
                    $"WHERE {HistoryErasure.TrailTest(dialect, historyTable, entity, entityIds)};";
                var parameters = new Dictionary<string, object?> { [MetadataKeys.History.Column.Entity] = entity };
                for (var i = 0; i < entityIds.Count; i++)
                    parameters[HistoryErasure.EntityIdParameter(i)] = entityIds[i];
                DbParameterBinder.AddParameters(select, parameters);

                var holding = new HashSet<string>(StringComparer.Ordinal);
                await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
                    while (await reader.ReadAsync(cancellationToken))
                        if (Holds(reader, 1) || Holds(reader, 2))
                            holding.Add(Convert.ToString(reader.GetValue(0))!);
                if (holding.Count == 0)
                    continue;

                var rows = chunk.Select((row, i) => (Row: row, Name: RowKey.Of(model, table, entity, entityIds[i]).Exact))
                    .ToDictionary(row => row.Name, row => row.Row, StringComparer.Ordinal);
                var named = await EntriesOfAsync(
                    connection, null, dialect, model, table, entity, holding, rows.Keys.ToHashSet(StringComparer.Ordinal),
                    dialect.CommittedRowsTableHint, cancellationToken);
                foreach (var name in named.Values)
                    held[rows[name]] = true;
            }
            return held;

            bool Holds(DbDataReader reader, int image)
                => !reader.IsDBNull(image) && RowImage.HoldsAny(Convert.ToString(reader.GetValue(image))!, columns);
        }

        /// <summary>
        /// Those of <paramref name="entityIds"/> that name one of <paramref name="rows"/> (<see cref="RowKey.Exact"/>),
        /// each with the row it names. The database found the entries under the collation of <c>entity_id</c>,
        /// which may take the keys of two rows for one: <c>M1</c> and <c>m1</c>. A key spelled otherwise than the
        /// row's own belongs to the row that the table itself finds by it, so the key column's collation decides.
        /// </summary>
        private static async Task<Dictionary<string, string>> EntriesOfAsync(
            DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbModel model, IDbTable table, string entity,
            IEnumerable<string> entityIds, IReadOnlySet<string> rows, string tableHint, CancellationToken cancellationToken)
        {
            var named = new Dictionary<string, string>(StringComparer.Ordinal);
            var keyColumns = table.KeyColumns.Select(column => column.ColumnName).ToList();
            foreach (var entityId in entityIds.Distinct(StringComparer.Ordinal))
            {
                var name = RowKey.Of(model, table, entity, entityId).Exact;
                if (!rows.Contains(name) && RowKey.StoredValuesOf(model, table, entityId) is { } key
                    && await MutationCommandExecutor.LoadRowByKeyLocked(
                        connection, transaction, dialect, table, keyColumns, key, (tableHint, ""), cancellationToken) is { } row)
                    name = RowKey.Of(model, table, row).Exact;
                if (rows.Contains(name))
                    named[entityId] = name;
            }
            return named;
        }

        /// <summary>An entry that is no JSON object could hold a value unseen, so it refuses the clear.</summary>
        private static string? WithoutColumns(string image, IReadOnlySet<string> columns, string entity)
        {
            try
            {
                return RowImage.Without(image, columns);
            }
            catch (JsonException)
            {
                throw BifrostErrorSink.ServerFault(
                    "The row's change history could not be read, so the clear was refused.",
                    $"An entry in the change history of '{entity}' holds a 'before' or 'after' that is not a JSON object.",
                    nameof(HistoryTableWriter));
            }
        }

        private static string EntityIdOf(IReadOnlyDictionary<string, object?> key) => JsonSerializer.Serialize(key);

        // An erasure's record holds no values, so its row is a tombstone once it says so.
        private static Dictionary<string, object?> TombstoneOf(HistoryRecord record)
        {
            var tombstone = RowOf(record);
            tombstone[MetadataKeys.History.Column.Op] = HistoryErasure.EraseOp;
            return tombstone;
        }

        /// <summary>
        /// The history table for this table: its own <c>history-table</c> override, else the
        /// model-level shared default. Both are validated at model load; a failure here means
        /// the model changed underneath the writer, so it fails the mutation rather than
        /// silently dropping the trail.
        /// </summary>
        private static IDbTable ResolveHistoryTable(IDbModel model, IDbTable table)
        {
            var name = HistoryConfig.FromTable(table).ResolveTargetName(model);
            if (name is null)
                throw new BifrostExecutionError(
                    $"Table '{table.TableSchema}.{table.DbName}' records change history but no " +
                    $"'{MetadataKeys.History.Table}' is configured on the table or on the model.");

            return ModelTableReference.Find(model, name)
                ?? throw new BifrostExecutionError(
                    $"The configured history table '{name}' was not found in the model.");
        }
    }
}
