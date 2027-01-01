using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>
    /// How a tracked table's <c>auto-filter</c> reaches its trail: the columns its reads are
    /// filtered on, each matched to the same-named column of the history table. The built-in
    /// writer copies the row's values into those columns and the trail read applies the
    /// table's own caller predicate to them, so an entry is scoped by the row's values at that
    /// change. One resolution for the writer, the read and model load.
    /// </summary>
    internal sealed class HistoryAutoFilterScope
    {
        private static readonly HistoryAutoFilterScope None = new(null, Array.Empty<(string, ColumnDto)>(), Array.Empty<string>());
        private static readonly MetadataMemo<HistoryAutoFilterScope> Memo = new();
        private static readonly MetadataMemo<IReadOnlyList<string>> SourceMemo = new();

        private readonly IDbTable? _historyTable;
        private readonly IReadOnlyList<(string Source, ColumnDto Target)> _columns;

        private HistoryAutoFilterScope(
            IDbTable? historyTable, IReadOnlyList<(string, ColumnDto)> columns, IReadOnlyList<string> missing)
        {
            _historyTable = historyTable;
            _columns = columns;
            MissingColumns = missing;
        }

        /// <summary>
        /// The auto-filter columns the history table cannot carry: it has no column of that name
        /// that takes every value of the tracked one (<see cref="Carries"/>), or the name is one of
        /// the history contract's own. With any missing, nothing is copied
        /// and the trail is not scoped by the filter; model load reports it.
        /// </summary>
        public IReadOnlyList<string> MissingColumns { get; }

        /// <summary>Whether the trail is scoped by the tracked table's filter.</summary>
        public bool IsActive => _historyTable is not null;

        /// <summary>
        /// The scope of <paramref name="table"/>'s trail. Empty for a table with no
        /// <c>auto-filter</c>, for a plugin writer, and for a history table that declares a row
        /// filter of its own (<c>auto-filter</c> or <c>policy-row-scope</c>), which scopes its reads.
        /// </summary>
        public static HistoryAutoFilterScope For(IDbModel model, IDbTable table)
            => SourceColumns(table).Count == 0 ? None : Memo.GetOrCompute(table, model, null, () => Resolve(model, table));

        /// <summary>
        /// The columns <paramref name="table"/>'s <c>auto-filter</c> scopes reads on, in the
        /// database's casing. An <c>insert-only</c> alternative scopes no read, so it adds none.
        /// </summary>
        public static IReadOnlyList<string> SourceColumns(IDbTable table) => SourceMemo.GetOrCompute(table, null, null, () =>
        {
            var raw = table.GetMetadataValue(MetadataKeys.Security.AutoFilter);
            if (string.IsNullOrWhiteSpace(raw))
                return (IReadOnlyList<string>)Array.Empty<string>();
            return AutoFilterTransformer.ParseAlternatives(raw, $"{table.TableSchema}.{table.DbName}")
                .Where(alternative => !alternative.InsertOnly)
                .SelectMany(alternative => alternative)
                .Select(mapping => table.ColumnLookup.TryGetValue(mapping.Column, out var column) ? column.ColumnName : mapping.Column)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        });

        private static HistoryAutoFilterScope Resolve(IDbModel model, IDbTable table)
        {
            if (Schema.HistorySurface.ResolveReadTarget(model, table) is not { } historyTable
                || !string.IsNullOrWhiteSpace(historyTable.GetMetadataValue(MetadataKeys.Security.AutoFilter))
                || !string.IsNullOrWhiteSpace(historyTable.GetMetadataValue(MetadataKeys.Policy.RowScope)))
                return None;

            var columns = new List<(string, ColumnDto)>();
            var missing = new List<string>();
            foreach (var source in SourceColumns(table))
            {
                if (!MetadataKeys.History.HistoryColumns.Contains(source, StringComparer.OrdinalIgnoreCase)
                    && historyTable.ColumnLookup.TryGetValue(source, out var target)
                    && (!table.ColumnLookup.TryGetValue(source, out var tracked) || Carries(target, tracked)))
                    columns.Add((source, target));
                else
                    missing.Add(source);
            }
            return missing.Count == 0
                ? new HistoryAutoFilterScope(historyTable, columns, missing)
                : new HistoryAutoFilterScope(null, Array.Empty<(string, ColumnDto)>(), missing);
        }

        // An entry must never fail the write it records, nor an erasure's entry, which holds no
        // value: the column is nullable and takes whatever the tracked one does. The database fills
        // a computed column itself.
        private static bool Carries(ColumnDto target, ColumnDto tracked)
        {
            static string TypeName(ColumnDto column) => column.DataType.Split('(')[0].Trim();
            static bool Holds(int? limit, int? needed) => limit is null || (needed is not null && limit >= needed);
            return target.IsComputed
                || (target.IsNullable
                    && string.Equals(TypeName(target), TypeName(tracked), StringComparison.OrdinalIgnoreCase)
                    && Holds(target.CharacterMaxLength, tracked.CharacterMaxLength)
                    && Holds(target.NumericPrecision, tracked.NumericPrecision)
                    && target.NumericScale == tracked.NumericScale);
        }

        /// <summary>
        /// The values an entry carries for <paramref name="row"/>, by history-table column. A
        /// column the database computes is left to it.
        /// </summary>
        public IReadOnlyDictionary<string, object?> ValuesOf(IReadOnlyDictionary<string, object?> row)
            => _columns.Where(c => !c.Target.IsComputed)
                .ToDictionary(c => c.Target.ColumnName, c => row.TryGetValue(c.Source, out var value) ? value : null,
                    StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// <paramref name="table"/>'s auto-filter for this caller, on the history table's columns;
        /// null when the trail carries none or the caller holds the bypass role. A missing claim
        /// is refused, as on the table.
        /// </summary>
        public TableFilter? CallerFilter(IDbModel model, IDbTable table, IDictionary<string, object?> userContext)
            => _historyTable is null || AutoFilterTransformer.HasBypassRole(model, userContext)
                ? null
                : AutoFilterTransformer.CallerFilter(model, table, userContext, _historyTable);
    }
}
