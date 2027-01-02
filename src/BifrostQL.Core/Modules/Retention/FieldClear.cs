using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Retention
{
    /// <summary>
    /// The privilege of the one update that clears a row's <c>clear-columns</c>: it reaches a
    /// soft-deleted row, its columns are the configuration's and not a caller's to be judged, and
    /// what it removes leaves the row's history and undo records instead of being recorded there.
    ///
    /// <para><b>One write, not one identity.</b> Like <see cref="Approval.ApprovedReplay"/> it is held by
    /// the write's own <see cref="MutationIntent"/> and
    /// <see cref="MutationObserverContext.MutationState"/>, never by the user context, where an
    /// identity claim could carry a value under any key. What the write sets off runs without it.</para>
    ///
    /// <para><b>Mint boundary.</b> The type and the intent's property are internal, and only
    /// <see cref="RetentionPurgeEngine"/> makes one.</para>
    /// </summary>
    internal sealed class FieldClear
    {
        private const string StateKey = "bifrost.retention.clear";

        internal FieldClear(IDbTable table, IReadOnlyList<string> columns, TableFilter stillDue)
        {
            Columns = columns;
            StillDue = stillDue;
            Values = ValuesOf(table, columns);
        }

        /// <summary>The configured columns, as the row's history entry names them.</summary>
        internal IReadOnlyList<string> Columns { get; }

        /// <summary>
        /// Every column the update empties with the value it gets: the configured ones, and the
        /// blind index of an encrypted one, which would still answer whether the row held a value.
        /// </summary>
        internal IReadOnlyDictionary<string, object?> Values { get; }

        /// <summary>
        /// Holds while the anchor still has the value the read judged expired, and the columns hold what
        /// made the row due. A row that moved or was cleared since is left alone.
        /// </summary>
        internal TableFilter StillDue { get; }

        /// <summary>
        /// Set once the update found its columns empty and the connection counts changed rows only. An
        /// ordinary update announces nothing then, so neither does this one; the history and the undo
        /// records are cleared all the same.
        /// </summary>
        internal bool LeftRowAsItWas { get; set; }

        /// <summary><see cref="Values"/> for <paramref name="columns"/> of <paramref name="table"/>.</summary>
        internal static IReadOnlyDictionary<string, object?> ValuesOf(IDbTable table, IReadOnlyList<string> columns)
        {
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns.Select(name => table.ColumnLookup[name]))
            {
                values[column.ColumnName] = RetentionConfig.ClearedValueOf(column);
                if (column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex)?.Trim() is { Length: > 0 } indexName
                    && table.ColumnLookup.TryGetValue(indexName, out var index))
                    values[index.ColumnName] = RetentionConfig.ClearedValueOf(index);
            }
            return values;
        }

        /// <summary>Takes the cleared columns out of <paramref name="data"/>, so that no transformer judges or rewrites them.</summary>
        internal void Withhold(Dictionary<string, object?> data)
        {
            foreach (var column in Values.Keys)
                data.Remove(column);
        }

        /// <summary>Puts the cleared values into <paramref name="data"/>, whatever it holds under those columns.</summary>
        internal void Apply(Dictionary<string, object?> data)
        {
            foreach (var (column, value) in Values)
                data[column] = value;
        }

        /// <summary>The entry the clear's own <see cref="MutationObserverContext.MutationState"/> starts from.</summary>
        internal IReadOnlyDictionary<string, object?> ToMutationState()
            => new Dictionary<string, object?> { [StateKey] = this };

        /// <summary>The clear the write owning <paramref name="mutationState"/> is, or null for every other write.</summary>
        internal static FieldClear? Of(IDictionary<string, object?> mutationState)
            => mutationState.TryGetValue(StateKey, out var value) ? value as FieldClear : null;
    }
}
