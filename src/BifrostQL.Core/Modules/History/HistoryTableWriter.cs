using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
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
                [MetadataKeys.History.Column.EntityId] = JsonSerializer.Serialize(record.Key),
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
