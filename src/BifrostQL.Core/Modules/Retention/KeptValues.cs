using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;

namespace BifrostQL.Core.Modules.Retention
{
    /// <summary>
    /// What one table's change history and undo records still hold of its <c>clear-columns</c>, asked for
    /// rows whose own columns are empty already: someone emptied them by hand, and a clear takes the rest.
    /// It finds exactly what the clear removes, so a row it names once is not named again after its clear.
    /// <para>One instance serves one table for one pass.</para>
    /// </summary>
    internal sealed class KeptValues
    {
        private readonly IDbModel _model;
        private readonly IDbTable _table;
        private readonly IDbConnFactory _connections;
        private readonly IReadOnlySet<string> _columns;
        private readonly bool _inHistory;
        private readonly bool _inUndoStore;
        // The undo store has no index on the row's key, so it is read once per table and not once per page.
        private HashSet<DeferredErasedRows.RowName>? _undoRows;
        private readonly TenantNames _tenants;

        private KeptValues(IDbModel model, IDbTable table, RetentionConfig config, IDbConnFactory connections, bool inHistory, bool inUndoStore)
        {
            (_model, _table, _connections, _inHistory, _inUndoStore) = (model, table, connections, inHistory, inUndoStore);
            _tenants = new TenantNames(model, connections.Dialect);
            _columns = FieldClear.ValuesOf(table, config.ClearColumns).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Null for a table that keeps nothing to ask: no <c>clear-columns</c>, no undo records, and no
        /// history or one that a host's own writer keeps, which has no way to answer.
        /// </summary>
        internal static KeptValues? Of(IDbModel model, IDbTable table, RetentionConfig config, IDbConnFactory connections)
        {
            var inHistory = HistoryConfig.FromTable(table).RecordsHistory && HistoryConfig.UsesTableWriter(model, table);
            var inUndoStore = DeferredConfig.FromTable(table).IsDeferrable;
            return config.ClearsFields && (inHistory || inUndoStore)
                ? new KeptValues(model, table, config, connections, inHistory, inUndoStore)
                : null;
        }

        /// <summary>
        /// For each of <paramref name="expired"/> (primary key values in column order, and the row's tenant), whether
        /// something of the row is still held.
        /// </summary>
        internal async Task<IReadOnlyList<bool>> HeldForAsync(
            IReadOnlyList<(IReadOnlyList<object?> Key, object? Tenant)> expired, CancellationToken cancellationToken)
        {
            if (expired.Count == 0)
                return Array.Empty<bool>();
            var rows = expired.Select(row => (Key: KeyOf(row.Key), row.Tenant)).ToList();
            await using var connection = _connections.GetConnection();
            await connection.OpenAsync(cancellationToken);

            var held = _inHistory
                ? await HistoryTableWriter.HoldsValuesAsync(connection, _connections.Dialect, _model, _table, rows, _columns, cancellationToken)
                : new bool[rows.Count];
            if (_inUndoStore)
            {
                _undoRows ??= await DeferredErasedRows.RowsHoldingAsync(
                    connection, _connections.Dialect, _model, _table, _tenants, image => RowImage.HoldsAny(image, _columns), cancellationToken);
                for (var i = 0; i < rows.Count; i++)
                    held[i] |= _undoRows.Contains(new DeferredErasedRows.RowName(
                        DeferredErasedRows.RowKey.Of(_model, _table, rows[i].Key).Exact,
                        await _tenants.OfAsync(connection, null, _tenants.Of(_table, rows[i].Tenant), cancellationToken)));
            }
            return held;
        }

        /// <summary>The row is about to be cleared, and its undo records with it. What was read of the store before says otherwise.</summary>
        internal void Forget(IReadOnlyList<object?> key)
        {
            var row = DeferredErasedRows.RowKey.Of(_model, _table, KeyOf(key)).Exact;
            _undoRows?.RemoveWhere(kept => kept.Key == row);
        }

        private Dictionary<string, object?> KeyOf(IReadOnlyList<object?> values)
            => _table.KeyColumns.Select((column, i) => (column.ColumnName, Value: values[i]))
                .ToDictionary(part => part.ColumnName, part => part.Value, StringComparer.OrdinalIgnoreCase);
    }
}
