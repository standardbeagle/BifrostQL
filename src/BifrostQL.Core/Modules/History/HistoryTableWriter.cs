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

        internal static string EntityIdOf(IReadOnlyDictionary<string, object?> key) => JsonSerializer.Serialize(key);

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
            var historyTable = ResolveHistoryTable(context.Model!, records[0].Table);
            var tombstones = records.Select(TombstoneOf).ToList();

            // 1. Purge the entities' existing trail: these entities' entries and no others.
            foreach (var ofScope in records.Zip(tombstones).GroupBy(row => row.First.TenantScopeValue))
                foreach (var chunk in ofScope.Chunk(RowsPerStatement))
                    await TrailOf(context, historyTable, chunk[0].First, chunk.Select(row => (string)row.Second[MetadataKeys.History.Column.EntityId]!).ToList())
                        .PurgeAsync(oneSpelling: chunk.All(row => row.First.Key.Values.All(HistoryTrail.HasOneSpelling)));

            // 2. Record the payload-free tombstones.
            await MutationCommandExecutor.InsertOwnRows(
                context.Connection!, context.Transaction, context.Dialect!, historyTable, tombstones, TombstoneParameters, context.CancellationToken);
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

            var tableRef = dialect.TableReference(historyTable.TableSchema, historyTable.DbName);
            var cleared = Retention.FieldClear.ValuesOf(record.Table, record.ChangedColumns).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var entries = await TrailOf(context, historyTable, record, new[] { (string)entry[MetadataKeys.History.Column.EntityId]! }).EntriesAsync(
                Images, images => HoldsAny(images, cleared), "A clear of 1 row(s)",
                "fill in the tenant of those that belong to this row, and the next pass clears them too");
            foreach (var (entryId, _, stored) in entries)
            {
                var rewritten = new Dictionary<string, object?>();
                for (var i = 0; i < Images.Length; i++)
                    if (stored[i] is { } image && WithoutColumns(image, cleared, record.Entity) is { } rest)
                        rewritten[Images[i]] = rest;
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

        private static readonly string[] Images = { MetadataKeys.History.Column.Before, MetadataKeys.History.Column.After };

        private static bool HoldsAny(IEnumerable<string?> images, IReadOnlySet<string> columns)
            => images.Any(image => image is not null && RowImage.HoldsAny(image, columns));

        private static HistoryTrail TrailOf(
            MutationObserverContext context, IDbTable historyTable, HistoryRecord scoped, IReadOnlyList<string> entityIds)
            => new(context.Connection!, context.Transaction, context.Dialect!, context.Model!, scoped.Table, historyTable, entityIds,
                scoped.TenantScopeColumn, scoped.TenantScopeValue, context.CancellationToken);

        /// <summary>
        /// For each of <paramref name="rows"/>, given by its key and its stored tenant, whether an image in its trail
        /// holds a value of one of <paramref name="columns"/>, that is, whether <see cref="ClearAsync"/> has something
        /// to remove.
        /// </summary>
        internal static async Task<bool[]> HoldsValuesAsync(
            DbConnection connection, ISqlDialect dialect, IDbModel model, IDbTable table,
            IReadOnlyList<(Dictionary<string, object?> Key, object? Tenant)> rows, IReadOnlySet<string> columns, CancellationToken cancellationToken)
        {
            var held = new bool[rows.Count];
            var historyTable = ResolveHistoryTable(model, table);
            foreach (var ofScope in Enumerable.Range(0, rows.Count).GroupBy(row => rows[row].Tenant))
                foreach (var chunk in ofScope.Chunk(RowsPerStatement))
                {
                    var trail = new HistoryTrail(
                        connection, null, dialect, model, table, historyTable,
                        chunk.Select(row => EntityIdOf(HistoryMutationHook.RecordedKey(model.TypeMapper, table, rows[row].Key))).ToList(),
                        HistoryConfig.ResolveTenantScopeColumn(table), ofScope.Key, cancellationToken);
                    foreach (var entry in await trail.PeekAsync(Images, images => HoldsAny(images, columns)))
                        held[chunk[entry.Row]] = true;
                }
            return held;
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
