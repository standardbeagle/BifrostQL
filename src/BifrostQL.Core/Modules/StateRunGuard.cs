using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The stored rows of a state-machine table that a batch's updates are judged against, read and
/// locked together before any is written. <see cref="StateMachineMutationTransformer"/> judges each
/// update as it does alone, against its own row from here. Its answer rests on the row's state, on
/// the columns that name earlier actors and on the actor records it extends. The locks keep other
/// transactions from changing those, not a trigger of the batch, so each run is asked about twice:
/// before it is written (<see cref="StillAsJudgedAsync"/>) and after (<see cref="StoredAsWrittenAsync"/>).
/// A false answer is not a refusal: the caller undoes the batch and writes its rows one by one.
/// </summary>
internal sealed class StateRunGuard
{
    private readonly IDbTable _table;
    private readonly StateMachineDefinition _definition;
    private readonly DbConnection _connection;
    private readonly DbTransaction? _transaction;
    private readonly ISqlDialect _dialect;
    private readonly CancellationToken _ct;
    private readonly IReadOnlyList<string> _judged;
    private Dictionary<string, IReadOnlyDictionary<string, object?>> _rows = new(StringComparer.Ordinal);

    private StateRunGuard(IDbTable table, StateMachineDefinition definition, MutationTransformContext context)
    {
        _table = table;
        _definition = definition;
        _connection = context.Connection!;
        _transaction = context.Transaction;
        _dialect = context.Dialect!;
        _ct = context.CancellationToken;
        _judged = definition.Transitions.SelectMany(t => t.DistinctActorColumns)
            .Concat(definition.ActorRecords.Select(r => r.Column))
            .Prepend(definition.StateColumn)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Reads and locks the rows <paramref name="keys"/> name, as far as <paramref name="scope"/> lets the
    /// caller reach them. Null when one is not there, is out of reach, or is stored under another spelling
    /// of its key: only the row's own statement can answer for it.
    /// </summary>
    public static async Task<StateRunGuard?> TryLoadAsync(
        IDbTable table, StateMachineDefinition definition, MutationTransformContext context,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> keys, TableFilter? scope)
    {
        var guard = new StateRunGuard(table, definition, context);
        var dialect = guard._dialect;
        var rows = await guard.ReadAsync(keys, (dialect.UpdateLockTableHint, dialect.UpdateLockClause), scope);
        if (rows is null)
            return null;
        guard._rows = rows;
        return guard;
    }

    /// <summary>The stored state, as the per-row path hands it to the transformer chain.</summary>
    public IReadOnlyDictionary<string, object?> StateOf(IReadOnlyDictionary<string, object?> key)
        => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [_definition.StateColumn] = _rows[KeyOf(key)][_definition.StateColumn],
        };

    /// <summary>Every column of the locked row that a transition may be judged by.</summary>
    public IReadOnlyDictionary<string, object?> RowOf(IReadOnlyDictionary<string, object?> key) => _rows[KeyOf(key)];

    /// <summary>Whether <paramref name="row"/> names a row that was read here to be judged.</summary>
    public bool Judged(IReadOnlyDictionary<string, object?> row) => _rows.ContainsKey(KeyOf(row));

    /// <summary>
    /// Whether the rows a run is about to write are still as they were judged. A trigger of an earlier
    /// run may have changed them.
    /// </summary>
    public async Task<bool> StillAsJudgedAsync(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        if (await ReadAsync(rows) is not { } stored)
            return false;
        return rows.All(row =>
        {
            var key = KeyOf(row);
            return _judged.All(c => RowValues.Same(stored[key][c], _rows[key][c]));
        });
    }

    /// <summary>
    /// Whether the written rows hold what the run set, and what they were judged by where it set
    /// nothing. Triggers run after a shared statement has written every row, so one that changes a later
    /// row of the run, which would then have been judged by the change, shows here.
    /// </summary>
    public async Task<bool> StoredAsWrittenAsync(
        IReadOnlyList<string> setColumns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        if (await ReadAsync(rows) is not { } stored)
            return false;
        return rows.All(row =>
        {
            var key = KeyOf(row);
            return _judged.All(c => setColumns.Contains(c, StringComparer.OrdinalIgnoreCase)
                ? Holds(c, stored[key][c], row[c])
                : RowValues.Same(stored[key][c], _rows[key][c]));
        });
    }

    private bool Holds(string column, object? stored, object? written)
    {
        if (string.Equals(column, _definition.StateColumn, StringComparison.OrdinalIgnoreCase))
            return string.Equals(stored?.ToString()?.Trim(), written?.ToString()?.Trim(), StringComparison.OrdinalIgnoreCase);
        // A database may store the record's JSON in its own spelling.
        if (_definition.RecordIn(column) is not null)
            return TransitionActors.ParseRecord(stored) is { } actors
                ? TransitionActors.ParseRecord(written) is { } sent && actors.SequenceEqual(sent, StringComparer.Ordinal)
                : stored is null && written is null;
        // An author column: the rule compares actors as text, so a uuid stored for the text written is the same one.
        return RowValues.Same(stored, written)
            || (Convert.ToString(stored, CultureInfo.InvariantCulture) is { Length: > 0 } author
                && Convert.ToString(written, CultureInfo.InvariantCulture) is { Length: > 0 } actor
                && StateMachineMutationTransformer.SameActor(author, actor));
    }

    private async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>?> ReadAsync(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> keys,
        (string TableHint, string Clause) locking = default, TableFilter? scope = null)
    {
        var keyColumns = _table.KeyColumns.ToList();
        var stored = await MutationCommandExecutor.LoadRowsByKeys(
            _connection, _transaction, _dialect, _table, keyColumns,
            keyColumns.Select(k => k.ColumnName).Union(_judged, StringComparer.OrdinalIgnoreCase).ToList(),
            keys, _dialect.OrderedInsertReturningParameterLimit!.Value, _ct, locking, scope);
        var byKey = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        return stored.Count == keys.Count && stored.All(row => byKey.TryAdd(KeyOf(row), row)) && keys.All(k => byKey.ContainsKey(KeyOf(k)))
            ? byKey
            : null;
    }

    private string KeyOf(IReadOnlyDictionary<string, object?> row) => string.Join("\u0000", _table.KeyColumns.Select(k =>
        BatchDuplicateNormalizer.KeyIdentity(_dialect, _table, k.ColumnName, row[k.ColumnName])));
}
