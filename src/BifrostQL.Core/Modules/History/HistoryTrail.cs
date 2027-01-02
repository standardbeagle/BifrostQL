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
/// The history entries of some rows of one table that share a tenant value: of those the history table finds under the
/// rows' keys, the ones whose key is the row's to the tracked table too, and whose tenant column holds the row's tenant.
/// A purge deletes them, and a clear takes the cleared columns out of them.
/// <para>The history table's <c>entity_id</c> has a collation of its own, so its comparison alone answers another
/// question: it may take <c>M1</c> for <c>m1</c> where the tracked table holds both. The entries it finds are
/// therefore read, in one indexed statement per batch, and judged here. A key made of numbers, booleans and uuids has
/// one spelling only, and without a tenant column one DELETE purges its entries unread.</para>
/// <para>An entry under the row's key that names no tenant, or another one, is left as it is and reported in the log:
/// nothing says that it is this row's, and a key can be used again.</para>
/// <para>An entry under a spelling of the key that the history table does not match is not found. A write records the
/// key as its caller spelled it, so a case-insensitive key can have one under a case-sensitive <c>entity_id</c>.
/// The one exception is a fixed-length part of the key, such as <c>CHAR(10)</c>: the database gives it back padded with
/// spaces, so the entries are looked up under the padded and the unpadded text.</para>
/// </summary>
internal sealed class HistoryTrail
{
    // A DELETE names at most this many entries, well under every engine's parameter limit.
    private const int EntriesPerStatement = 500;
    // The log names at most this many of the entries kept.
    private const int ReportedIds = 20;
    private const string ScopeParameter = "row_scope";

    private enum Scope { Own = 0, None = 1, Other = 2 }

    private sealed record Found(object Id, string EntityId, Scope Scope, IReadOnlyList<string?> Images);

    /// <summary>An entry of the row whose key is <see cref="Row"/> in the order the keys were given.</summary>
    internal sealed record Entry(object Id, int Row, IReadOnlyList<string?> Images);

    private readonly DbConnection _connection;
    private readonly DbTransaction? _transaction;
    private readonly ISqlDialect _dialect;
    private readonly IDbModel _model;
    private readonly IDbTable _table;
    private readonly IDbTable _historyTable;
    private readonly string _entity;
    private readonly IReadOnlyList<string> _entityIds;
    private readonly string? _scopeColumn;
    private readonly object? _scopeValue;
    private readonly CancellationToken _cancellationToken;

    /// <param name="table">The tracked table.</param>
    /// <param name="historyTable">The table that holds its entries.</param>
    /// <param name="entityIds">The rows' serialized keys, as an entry's <c>entity_id</c> holds them.</param>
    /// <param name="scopeColumn">The tenant column, null for a table without one.</param>
    /// <param name="scopeValue">The tenant that all these rows hold.</param>
    public HistoryTrail(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbModel model, IDbTable table, IDbTable historyTable,
        IReadOnlyList<string> entityIds, string? scopeColumn, object? scopeValue, CancellationToken cancellationToken)
    {
        (_connection, _transaction, _dialect, _model, _table, _historyTable) = (connection, transaction, dialect, model, table, historyTable);
        (_entity, _entityIds, _scopeColumn, _scopeValue) = ($"{table.TableSchema}.{table.DbName}", entityIds, scopeColumn, scopeValue);
        _cancellationToken = cancellationToken;
    }

    private string HistoryTableRef => _dialect.TableReference(_historyTable.TableSchema, _historyTable.DbName);

    /// <summary>Deletes the rows' entries. <paramref name="oneSpelling"/> says that equal text is an equal key, in any collation.</summary>
    public async Task PurgeAsync(bool oneSpelling)
    {
        if (_scopeColumn is null && oneSpelling)
        {
            await MutationCommandExecutor.ExecuteNonQuery(
                _connection, _transaction, HistoryErasure.BuildTrailPurgeSql(_dialect, _historyTable, HistoryTableRef, _entity, _entityIds),
                KeyParameters(_entityIds), _cancellationToken);
            return;
        }

        var entries = await EntriesAsync(
            Array.Empty<string>(), _ => true, $"An erasure of {_entityIds.Count} row(s)", "delete those that belong to an erased one");
        foreach (var chunk in entries.Chunk(EntriesPerStatement))
        {
            static string Parameter(int i) => $"{Column.Id}_{i}";
            var ids = chunk.Select(entry => entry.Id).ToList();
            await MutationCommandExecutor.ExecuteNonQuery(
                _connection, _transaction,
                $"DELETE FROM {HistoryTableRef} WHERE {DbParameterBinder.KeyIsAnyOf(_dialect, _historyTable, Column.Id, ids, Parameter)};",
                ids.Select((id, i) => (Name: Parameter(i), Id: (object?)id)).ToDictionary(p => p.Name, p => p.Id), _cancellationToken);
        }
    }

    /// <summary>
    /// The rows' entries with their <paramref name="images"/> columns, read on the write's own transaction. Those under
    /// the same key that are left out go to the log, when <paramref name="matters"/> holds for their images.
    /// </summary>
    public async Task<IReadOnlyList<Entry>> EntriesAsync(
        IReadOnlyList<string> images, Func<IReadOnlyList<string?>, bool> matters, string action, string advice)
    {
        // Whoever wrote an entry of these rows held the row until its own commit, so the entries are all committed.
        // A plain read under read committed sees them; any other level may read an older snapshot, and a locking
        // read does not. PostgreSQL wants the UPDATE right for one, and purges under read committed.
        var (hint, clause) = _transaction?.IsolationLevel is IsolationLevel.ReadCommitted
            ? ("", "")
            : (_dialect.UpdateLockTableHint, _dialect.UpdateLockClause);
        var (own, kept) = await JudgeAsync(await LoadAsync(images, _ => true, hint, clause));
        kept.RemoveAll(entry => !matters(entry.Images));
        if (kept.Count > 0)
            BifrostErrorSink.Handled(nameof(HistoryTrail),
                $"{action} of '{_entity}' kept {kept.Count} entries of '{_historyTable.TableSchema}.{_historyTable.DbName}' " +
                $"under the same key: {kept.Count(entry => entry.Scope == Scope.None)} with no value in '{_scopeColumn}' and " +
                $"{kept.Count(entry => entry.Scope == Scope.Other)} with another value than the row's. They may belong to an earlier row; {advice}. " +
                $"Entry ids: {string.Join(", ", kept.Take(ReportedIds).Select(entry => entry.Id))}" +
                (kept.Count > ReportedIds ? ", ..." : "") + ".");
        return own;
    }

    /// <summary>
    /// The entries that <paramref name="matters"/> holds for, among those already committed. It waits for no writer,
    /// and logs nothing: no entry is about to change.
    /// </summary>
    public async Task<IReadOnlyList<Entry>> PeekAsync(IReadOnlyList<string> images, Func<IReadOnlyList<string?>, bool> matters)
        => (await JudgeAsync(await LoadAsync(images, matters, _dialect.CommittedRowsTableHint, ""))).Own;

    private async Task<(List<Entry> Own, List<Found> Kept)> JudgeAsync(List<Found> found)
    {
        var keys = new KeyMatcher(this);
        var own = new List<Entry>();
        var kept = new List<Found>();
        foreach (var entry in found)
            if (await keys.RowOfAsync(entry.EntityId) is { } row)
            {
                if (entry.Scope == Scope.Own)
                    own.Add(new Entry(entry.Id, row, entry.Images));
                else
                    kept.Add(entry);
            }
        return (own, kept);
    }

    /// <summary>
    /// The texts to look the keys up under: the rows' serialized keys, and for a key with fixed-length parts each part
    /// as it is, unpadded and padded to the column's length.
    /// </summary>
    private IReadOnlyList<string> Spellings()
    {
        var padded = _table.KeyColumns.Where(column => DeclaredTypeFacts.PadsText(_dialect, column)).ToList();
        if (padded.Count == 0)
            return _entityIds;
        var spellings = new List<string>(_entityIds);
        foreach (var id in _entityIds)
        {
            if (RowKey.ValuesOf(_model, _table, id) is not { } key)
                continue;
            IEnumerable<Dictionary<string, object?>> keys = new[] { key };
            foreach (var column in padded)
                if (key[column.ColumnName] is string part)
                {
                    var unpadded = part.TrimEnd(' ');
                    var parts = new[] { part, unpadded, unpadded.PadRight(column.CharacterMaxLength ?? 0) }.Distinct(StringComparer.Ordinal).ToList();
                    keys = keys.SelectMany(spelled => parts.Select(
                        text => new Dictionary<string, object?>(spelled, StringComparer.OrdinalIgnoreCase) { [column.ColumnName] = text })).ToList();
                }
            spellings.AddRange(keys.Select(HistoryTableWriter.EntityIdOf));
        }
        return spellings.Distinct(StringComparer.Ordinal).ToList();
    }

    private Dictionary<string, object?> KeyParameters(IReadOnlyList<string> entityIds)
    {
        var named = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [Column.Entity] = _entity };
        for (var i = 0; i < entityIds.Count; i++)
            named[HistoryErasure.EntityIdParameter(i)] = entityIds[i];
        return named;
    }

    // The canonical forms (KeyValueCanonicalizer) that are equal as text, in any collation, only when they are the same value.
    internal static bool HasOneSpelling(object? value) => value is long or decimal or double or bool or Guid;

    /// <summary>The entries that the history table finds under these keys, its own collation deciding.</summary>
    private async Task<List<Found>> LoadAsync(
        IReadOnlyList<string> images, Func<IReadOnlyList<string?>, bool> matters, string hint, string clause)
    {
        var entries = new List<Found>();
        foreach (var entityIds in Spellings().Chunk(EntriesPerStatement))
            entries.AddRange(await LoadAsync(images, matters, hint, clause, entityIds));
        return entries.DistinctBy(entry => entry.Id).ToList();
    }

    private async Task<List<Found>> LoadAsync(
        IReadOnlyList<string> images, Func<IReadOnlyList<string?>, bool> matters, string hint, string clause, IReadOnlyList<string> entityIds)
    {
        await using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText =
            $"SELECT {_dialect.EscapeIdentifier(Column.Id)}, {_dialect.EscapeIdentifier(Column.EntityId)}, {ScopeOf()}" +
            $"{string.Concat(images.Select(image => $", {_dialect.EscapeIdentifier(image)}"))} " +
            $"FROM {HistoryTableRef}{hint} WHERE {HistoryErasure.TrailTest(_dialect, _historyTable, _entity, entityIds)}{clause};";
        DbParameterBinder.AddParameters(command, KeyParameters(entityIds));

        var entries = new List<Found>();
        await using var reader = await command.ExecuteReaderAsync(_cancellationToken);
        while (await reader.ReadAsync(_cancellationToken))
        {
            var stored = images.Select((_, i) => reader.IsDBNull(3 + i) ? null : Convert.ToString(reader.GetValue(3 + i))).ToArray();
            if (matters(stored))
                entries.Add(new Found(reader.GetValue(0), reader.GetString(1), (Scope)Convert.ToInt32(reader.GetValue(2)), stored));
        }
        return entries;

        string ScopeOf()
        {
            if (_scopeColumn is not { } column)
                return $"{(int)Scope.Own}";
            var scope = _dialect.EscapeIdentifier(column);
            if (_scopeValue is not { } value)
                return $"CASE WHEN {scope} IS NULL THEN {(int)Scope.Own} ELSE {(int)Scope.Other} END";
            // As text, which every engine compares in the column's own type: the two tables may declare it differently.
            var compared = ContextScalar.TryRead(value, out var text) ? text : value;
            DbParameterBinder.AddParameters(command, new Dictionary<string, object?> { [ScopeParameter] = compared });
            return $"CASE WHEN {scope} IS NULL THEN {(int)Scope.None} " +
                   $"WHEN {DbParameterBinder.KeyComparison(_dialect, _historyTable, column, compared, ScopeParameter)} THEN {(int)Scope.Own} " +
                   $"ELSE {(int)Scope.Other} END";
        }
    }

    /// <summary>Which of the rows a stored key names, as the tracked table compares its keys.</summary>
    private sealed class KeyMatcher
    {
        private readonly HistoryTrail _trail;
        private readonly Dictionary<string, int> _exact = new(StringComparer.Ordinal);
        private readonly ILookup<string, int> _byFolded;
        private readonly Dictionary<string, int?> _known = new(StringComparer.Ordinal);

        public KeyMatcher(HistoryTrail trail)
        {
            _trail = trail;
            var rows = trail._entityIds.Select((id, row) => (Row: row, Key: KeyOf(id))).ToList();
            foreach (var (row, key) in rows)
                _exact.TryAdd(key.Exact, row);
            _byFolded = rows.ToLookup(row => row.Key.Folded, row => row.Row, StringComparer.Ordinal);
        }

        public async ValueTask<int?> RowOfAsync(string entityId)
        {
            if (_known.TryGetValue(entityId, out var known))
                return known;
            var key = KeyOf(entityId);
            int? named = _exact.TryGetValue(key.Exact, out var exact) ? exact : null;
            if (named is null)
                foreach (var alike in _byFolded[key.Folded])
                    if (await IsOneKeyAsync(_trail._entityIds[alike], entityId))
                    {
                        named = alike;
                        break;
                    }
            return _known[entityId] = named;
        }

        private RowKey KeyOf(string entityId) => RowKey.Of(_trail._model, _trail._table, _trail._entity, entityId);

        private async Task<bool> IsOneKeyAsync(string rowId, string storedId)
        {
            if (RowKey.ValuesOf(_trail._model, _trail._table, rowId) is not { } row
                || RowKey.ValuesOf(_trail._model, _trail._table, storedId) is not { } stored)
                return false;
            foreach (var column in _trail._table.KeyColumns)
            {
                var (left, right) = (row[column.ColumnName], stored[column.ColumnName]);
                if (Equals(left, right))
                    continue;
                if (left is string l && right is string r && DeclaredTypeFacts.PadsText(_trail._dialect, column) && l.TrimEnd(' ') == r.TrimEnd(' '))
                    continue;
                if (left is not string a || right is not string b || ValidationRules.IsBinaryType(column.DataType) || !await AreOneAsync(column, a, b))
                    return false;
            }
            return true;
        }

        // The column lends its type and collation to the first value through a UNION ALL that reads none of its rows:
        // a purged row is gone, and only SQL Server's schema read names a column's collation.
        private async Task<bool> AreOneAsync(ColumnDto column, string row, string stored)
        {
            var (dialect, table) = (_trail._dialect, _trail._table);
            await using var command = _trail._connection.CreateCommand();
            command.Transaction = _trail._transaction;
            command.CommandText =
                $"SELECT COUNT(*) FROM (SELECT {dialect.EscapeIdentifier(column.ColumnName)} FROM {dialect.TableReference(table.TableSchema, table.DbName)} WHERE 1=0 " +
                $"UNION ALL SELECT {dialect.CastParameterReference("@row_key", column.ParameterDataType)}) {dialect.EscapeIdentifier("row_key")} " +
                $"WHERE {DbParameterBinder.KeyComparison(dialect, table, column.ColumnName, stored, "stored_key")};";
            DbParameterBinder.AddParameters(command, new Dictionary<string, object?> { ["row_key"] = row, ["stored_key"] = stored });
            return Convert.ToInt64(await command.ExecuteScalarAsync(_trail._cancellationToken)) > 0;
        }
    }
}
