using System.Data;
using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Model.MetadataKeys.History;
using RowKey = BifrostQL.Core.Modules.Deferred.DeferredErasedRows.RowKey;

namespace BifrostQL.Core.Modules.History;

/// <summary>
/// Deletes the history entries of erased rows: of those the history table finds under the rows' keys, the ones whose
/// key is the row's to the tracked table too, and whose tenant column holds the row's tenant.
/// <para>The history table's <c>entity_id</c> has a collation of its own, so its comparison alone answers another
/// question: it may take <c>M1</c> for <c>m1</c> where the tracked table holds both. The entries it finds are
/// therefore read, in one indexed statement per batch, judged here, and deleted by their ids. A key made of numbers,
/// booleans and uuids has one spelling only, and without a tenant column one DELETE does it.</para>
/// <para>An entry under the row's key that names no tenant, or another one, is kept and reported in the log: nothing
/// says that it is this row's, and a key can be used again.</para>
/// <para>An entry under a spelling of the key that the history table does not match is not found. A write records the
/// key as its caller spelled it, so a case-insensitive key can have one under a case-sensitive <c>entity_id</c>.
/// The one exception is a fixed-length part of the key, such as <c>CHAR(10)</c>: the database gives it back padded with
/// spaces, so the entries are looked up under the padded and the unpadded text.</para>
/// </summary>
internal static class HistoryTrailPurge
{
    // A DELETE names at most this many entries, well under every engine's parameter limit.
    private const int EntriesPerStatement = 500;
    // The log names at most this many of the entries kept.
    private const int ReportedIds = 20;
    private const string ScopeParameter = "erased_scope";

    private enum Scope { Own = 0, None = 1, Other = 2 }

    private sealed record Entry(object Id, string EntityId, Scope Scope);

    /// <summary>
    /// Deletes the entries of <paramref name="records"/>, rows of one table with one tenant value.
    /// <paramref name="entityIds"/> holds their serialized keys.
    /// </summary>
    public static async Task RunAsync(
        MutationObserverContext context, IDbTable table, IDbTable historyTable, string historyTableRef,
        IReadOnlyList<HistoryRecord> records, IReadOnlyList<string> entityIds)
    {
        var (connection, dialect) = (context.Connection!, context.Dialect!);
        var entity = records[0].Entity;

        if (records[0].TenantScopeColumn is null && records.All(record => record.Key.Values.All(HasOneSpelling)))
        {
            await MutationCommandExecutor.ExecuteNonQuery(
                connection, context.Transaction, HistoryErasure.BuildTrailPurgeSql(dialect, historyTable, historyTableRef, entity, entityIds),
                KeyParameters(entity, entityIds), context.CancellationToken);
            return;
        }

        var entries = new List<Entry>();
        foreach (var spelled in SpellingsOf(dialect, table, records, entityIds).Chunk(EntriesPerStatement))
            entries.AddRange(await LoadAsync(context, historyTable, historyTableRef, records[0], spelled));
        var keys = new KeyMatcher(context, table, entity, entityIds);
        var erased = new List<object>();
        var kept = new List<Entry>();
        foreach (var entry in entries.DistinctBy(entry => entry.Id))
            if (await keys.IsErasedAsync(entry.EntityId))
            {
                if (entry.Scope == Scope.Own)
                    erased.Add(entry.Id);
                else
                    kept.Add(entry);
            }

        foreach (var ids in erased.Chunk(EntriesPerStatement))
        {
            static string Parameter(int i) => $"{Column.Id}_{i}";
            await MutationCommandExecutor.ExecuteNonQuery(
                connection, context.Transaction,
                $"DELETE FROM {historyTableRef} WHERE {DbParameterBinder.KeyIsAnyOf(dialect, historyTable, Column.Id, ids, Parameter)};",
                ids.Select((id, i) => (Name: Parameter(i), Id: (object?)id)).ToDictionary(p => p.Name, p => p.Id), context.CancellationToken);
        }

        if (kept.Count > 0)
            BifrostErrorSink.Handled(nameof(HistoryTrailPurge),
                $"An erasure of {records.Count} row(s) of '{entity}' kept {kept.Count} entries of '{historyTable.TableSchema}.{historyTable.DbName}' " +
                $"under the same key: {kept.Count(entry => entry.Scope == Scope.None)} with no value in '{records[0].TenantScopeColumn}' and " +
                $"{kept.Count(entry => entry.Scope == Scope.Other)} with another value than the row's. They may belong to an earlier row; delete " +
                $"those that belong to an erased one. Entry ids: {string.Join(", ", kept.Take(ReportedIds).Select(entry => entry.Id))}" +
                (kept.Count > ReportedIds ? ", ..." : "") + ".");
    }

    // The canonical forms (KeyValueCanonicalizer) that are equal as text, in any collation, only when they are the same value.
    private static bool HasOneSpelling(object? value) => value is long or decimal or double or bool or Guid;

    /// <summary>
    /// The texts to look the keys up under: <paramref name="entityIds"/>, and for a key with fixed-length parts each
    /// part as it is, unpadded and padded to the column's length.
    /// </summary>
    private static IReadOnlyList<string> SpellingsOf(
        ISqlDialect dialect, IDbTable table, IReadOnlyList<HistoryRecord> records, IReadOnlyList<string> entityIds)
    {
        var padded = table.KeyColumns.Where(column => DeclaredTypeFacts.PadsText(dialect, column)).ToList();
        if (padded.Count == 0)
            return entityIds;
        var spellings = new List<string>(entityIds);
        foreach (var record in records)
        {
            IEnumerable<Dictionary<string, object?>> keys = new[] { new Dictionary<string, object?>(record.Key, StringComparer.OrdinalIgnoreCase) };
            foreach (var column in padded)
                if (record.Key[column.ColumnName] is string part)
                {
                    var unpadded = part.TrimEnd(' ');
                    var parts = new[] { part, unpadded, unpadded.PadRight(column.CharacterMaxLength ?? 0) }.Distinct(StringComparer.Ordinal).ToList();
                    keys = keys.SelectMany(key => parts.Select(
                        text => new Dictionary<string, object?>(key, StringComparer.OrdinalIgnoreCase) { [column.ColumnName] = text })).ToList();
                }
            spellings.AddRange(keys.Select(HistoryTableWriter.EntityIdOf));
        }
        return spellings.Distinct(StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, object?> KeyParameters(string entity, IReadOnlyList<string> entityIds)
    {
        var named = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [Column.Entity] = entity };
        for (var i = 0; i < entityIds.Count; i++)
            named[HistoryErasure.EntityIdParameter(i)] = entityIds[i];
        return named;
    }

    /// <summary>The entries that the history table finds under these keys, its own collation deciding.</summary>
    private static async Task<List<Entry>> LoadAsync(
        MutationObserverContext context, IDbTable historyTable, string historyTableRef, HistoryRecord scoped,
        IReadOnlyList<string> entityIds)
    {
        var dialect = context.Dialect!;
        // Whoever wrote an entry of these rows held the row until its own commit, so the entries are all committed.
        // A plain read under read committed sees them; any other level may read an older snapshot, and a locking
        // read does not. PostgreSQL wants the UPDATE right for one, and purges under read committed.
        var (hint, clause) = context.Transaction?.IsolationLevel is IsolationLevel.ReadCommitted
            ? ("", "")
            : (dialect.UpdateLockTableHint, dialect.UpdateLockClause);
        await using var command = context.Connection!.CreateCommand();
        command.Transaction = context.Transaction;
        command.CommandText =
            $"SELECT {dialect.EscapeIdentifier(Column.Id)}, {dialect.EscapeIdentifier(Column.EntityId)}, {ScopeOf()} " +
            $"FROM {historyTableRef}{hint} WHERE {HistoryErasure.TrailTest(dialect, historyTable, scoped.Entity, entityIds)}{clause};";
        DbParameterBinder.AddParameters(command, KeyParameters(scoped.Entity, entityIds));

        var entries = new List<Entry>();
        await using var reader = await command.ExecuteReaderAsync(context.CancellationToken);
        while (await reader.ReadAsync(context.CancellationToken))
            entries.Add(new Entry(reader.GetValue(0), reader.GetString(1), (Scope)Convert.ToInt32(reader.GetValue(2))));
        return entries;

        string ScopeOf()
        {
            if (scoped.TenantScopeColumn is not { } column)
                return $"{(int)Scope.Own}";
            var scope = dialect.EscapeIdentifier(column);
            if (scoped.TenantScopeValue is not { } value)
                return $"CASE WHEN {scope} IS NULL THEN {(int)Scope.Own} ELSE {(int)Scope.Other} END";
            // As text, which every engine compares in the column's own type: the two tables may declare it differently.
            var compared = ContextScalar.TryRead(value, out var text) ? text : value;
            DbParameterBinder.AddParameters(command, new Dictionary<string, object?> { [ScopeParameter] = compared });
            return $"CASE WHEN {scope} IS NULL THEN {(int)Scope.None} " +
                   $"WHEN {DbParameterBinder.KeyComparison(dialect, historyTable, column, compared, ScopeParameter)} THEN {(int)Scope.Own} " +
                   $"ELSE {(int)Scope.Other} END";
        }
    }

    /// <summary>Whether a stored key names one of the erased rows, as the tracked table compares its keys.</summary>
    private sealed class KeyMatcher
    {
        private readonly MutationObserverContext _context;
        private readonly IDbTable _table;
        private readonly string _entity;
        private readonly HashSet<string> _exact;
        private readonly ILookup<string, string> _byFolded;
        private readonly Dictionary<string, bool> _known = new(StringComparer.Ordinal);

        public KeyMatcher(MutationObserverContext context, IDbTable table, string entity, IReadOnlyList<string> entityIds)
        {
            (_context, _table, _entity) = (context, table, entity);
            var erased = entityIds.Select(id => (Id: id, Key: KeyOf(id))).ToList();
            _exact = erased.Select(row => row.Key.Exact).ToHashSet(StringComparer.Ordinal);
            _byFolded = erased.ToLookup(row => row.Key.Folded, row => row.Id, StringComparer.Ordinal);
        }

        public async ValueTask<bool> IsErasedAsync(string entityId)
        {
            if (_known.TryGetValue(entityId, out var known))
                return known;
            var key = KeyOf(entityId);
            var erased = _exact.Contains(key.Exact);
            if (!erased)
                foreach (var alike in _byFolded[key.Folded])
                    if (erased = await IsOneKeyAsync(alike, entityId))
                        break;
            return _known[entityId] = erased;
        }

        private RowKey KeyOf(string entityId) => RowKey.Of(_context.Model!, _table, _entity, entityId);

        private async Task<bool> IsOneKeyAsync(string erasedId, string storedId)
        {
            if (RowKey.ValuesOf(_context.Model!, _table, erasedId) is not { } erased
                || RowKey.ValuesOf(_context.Model!, _table, storedId) is not { } stored)
                return false;
            foreach (var column in _table.KeyColumns)
            {
                var (left, right) = (erased[column.ColumnName], stored[column.ColumnName]);
                if (Equals(left, right))
                    continue;
                if (left is string l && right is string r && DeclaredTypeFacts.PadsText(_context.Dialect!, column) && l.TrimEnd(' ') == r.TrimEnd(' '))
                    continue;
                if (left is not string a || right is not string b || ValidationRules.IsBinaryType(column.DataType) || !await AreOneAsync(column, a, b))
                    return false;
            }
            return true;
        }

        // The column lends its type and collation to the first value through a UNION ALL that reads none of its rows:
        // the erased row is gone, and only SQL Server's schema read names a column's collation.
        private async Task<bool> AreOneAsync(ColumnDto column, string erased, string stored)
        {
            var dialect = _context.Dialect!;
            await using var command = _context.Connection!.CreateCommand();
            command.Transaction = _context.Transaction;
            command.CommandText =
                $"SELECT COUNT(*) FROM (SELECT {dialect.EscapeIdentifier(column.ColumnName)} FROM {dialect.TableReference(_table.TableSchema, _table.DbName)} WHERE 1=0 " +
                $"UNION ALL SELECT {dialect.CastParameterReference("@erased_key", column.ParameterDataType)}) {dialect.EscapeIdentifier("erased")} " +
                $"WHERE {DbParameterBinder.KeyComparison(dialect, _table, column.ColumnName, stored, "stored_key")};";
            DbParameterBinder.AddParameters(command, new Dictionary<string, object?> { ["erased_key"] = erased, ["stored_key"] = stored });
            return Convert.ToInt64(await command.ExecuteScalarAsync(_context.CancellationToken)) > 0;
        }
    }
}
