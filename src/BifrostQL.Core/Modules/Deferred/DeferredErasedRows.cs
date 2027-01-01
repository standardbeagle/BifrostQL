using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Model.MetadataKeys.Deferred;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// What the undo store keeps of a row an erasure removed (<see cref="HistoryErasure"/>): that the row was
/// written, never its values. Each of its deltas stays as a tombstone, with its table, key and operation,
/// <see cref="Erased"/> in place of the inverse and no images, and <see cref="DeferredUndoEngine"/> passes it over.
/// </summary>
public static class DeferredErasedRows
{
    /// <summary>The <c>inverse_op</c> of a delta whose row was erased: it has no inverse.</summary>
    internal const string Erased = "erased";

    /// <summary>Under this key an undo's inverse write names its delta (<see cref="ReplayedDelta"/>).</summary>
    private const string ReplayedDeltaKey = "bifrost.deferred.replayed-delta";

    // An UPDATE names at most this many ids, well under every engine's parameter limit.
    private const int IdsPerUpdate = 500;

    /// <summary>How long after its history entry an erasure may have written a delta of its own.</summary>
    private static readonly TimeSpan OwnDeltaDelay = TimeSpan.FromMinutes(1);

    // Private, so no identity claim or outside caller can produce one.
    private sealed record ReplayedDelta(long Id);

    /// <summary>
    /// Clears the images that the undo store holds of rows already erased, for every <c>erase</c> entry in the
    /// model's history tables, and returns the number of deltas cleared. An erasure clears its row's deltas
    /// itself; this brings a whole store in line with the history, after an upgrade or a restored backup. It can be
    /// run again at any time.
    /// <para>A key used again after the erasure keeps the deltas of its new row. A row erased
    /// under a custom history writer that left no <c>erase</c> entry is not found.</para>
    /// </summary>
    public static async Task<int> ClearRecordedErasuresAsync(
        IDbModel model, IDbConnFactory connections, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(connections);
        var dialect = connections.Dialect;
        var deltaTable = RequireDeltaTable(model);
        await using var connection = await WriteConnection.OpenAsync(connections, cancellationToken);

        var erasures = await LoadErasuresAsync(model, connection, dialect, cancellationToken);
        if (erasures.Count == 0)
            return 0;

        var tables = TablesByName(model);
        var ids = new List<long>();
        // Rows whose first delta after the erasure has been read.
        var passed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var delta in await LoadDeltasAsync(
                     connection, null, dialect, deltaTable, tableName: null, delta => RowOf(model, tables, delta), cancellationToken))
        {
            if (!erasures.TryGetValue(delta.Row, out var erasedAt))
                continue;
            // The delete that comes right after the entry is the erasure's own; any other delta there is a new row's.
            if (delta.CreatedAt <= erasedAt
                || (passed.Add(delta.Row) && delta.Op == "delete" && delta.CreatedAt - erasedAt <= OwnDeltaDelay))
                ids.Add(delta.Id);
        }
        await ClearAsync(connection, null, dialect, deltaTable, ids, cancellationToken);
        return ids.Count;
    }

    /// <summary>
    /// Clears every delta of the rows of <paramref name="table"/> that <paramref name="keys"/> name, in one read of
    /// the store, on the transaction that erases them. The rows' deltas are all committed by then: whoever wrote one
    /// held its row until its own commit.
    /// </summary>
    internal static async Task ClearRowsAsync(
        MutationObserverContext context, IDbTable table, IEnumerable<IReadOnlyDictionary<string, object?>> keys)
    {
        var deltaTable = RequireDeltaTable(context.Model!);
        var tableName = $"{table.TableSchema}.{table.DbName}";
        RowKey KeyOf(string json) => RowKey.Of(context.Model!, table, tableName, json);
        var erased = keys.Select(key => KeyOf(JsonSerializer.Serialize(key))).ToList();
        var exact = erased.Select(key => key.Exact).ToHashSet(StringComparer.Ordinal);
        var folded = erased.Select(key => key.Folded).ToHashSet(StringComparer.Ordinal);
        var ids = new List<long>();
        foreach (var delta in await LoadDeltasAsync(
                     context.Connection!, context.Transaction, context.Dialect!, deltaTable, tableName, stored => stored.Pk, context.CancellationToken))
        {
            var named = KeyOf(delta.Row);
            if (exact.Contains(named.Exact)
                || (folded.Contains(named.Folded) && await StoredKeyAsync(delta.Id) is { } stored && exact.Contains(stored)))
                ids.Add(delta.Id);
        }
        await ClearAsync(context.Connection!, context.Transaction, context.Dialect!, deltaTable, ids, context.CancellationToken);

        async Task<string?> StoredKeyAsync(long id)
        {
            var images = await MutationCommandExecutor.LoadRowByKey(
                context.Connection!, context.Transaction, context.Dialect!, deltaTable,
                new[] { ChangeSetDelta.Column.BeforeImage, ChangeSetDelta.Column.AfterImage },
                new() { [ChangeSetDelta.Column.Id] = id }, cancellationToken: context.CancellationToken);
            return (images?[ChangeSetDelta.Column.BeforeImage] ?? images?[ChangeSetDelta.Column.AfterImage]) is string image
                ? KeyOf(image).Exact
                : null;
        }
    }

    /// <summary>The user context for an inverse write, naming the delta it replays for <see cref="EnsureNotErasedAsync"/>.</summary>
    internal static IDictionary<string, object?> Replaying(IDictionary<string, object?> userContext, long deltaId)
    {
        var context = UserContexts.Copy(userContext);
        context[ReplayedDeltaKey] = new ReplayedDelta(deltaId);
        return context;
    }

    /// <summary>
    /// Refuses an undo's inverse write whose delta was cleared after the undo read it. Asked after the write, on
    /// its transaction: the write holds the row's key by then, so an erasure is either finished, and seen here,
    /// or has yet to come, and removes the row again.
    /// </summary>
    internal static async ValueTask EnsureNotErasedAsync(MutationObserverContext context)
    {
        if (!context.UserContext.TryGetValue(ReplayedDeltaKey, out var value) || value is not ReplayedDelta replayed)
            return;
        var delta = await MutationCommandExecutor.LoadRowByKey(
            context.Connection!, context.Transaction, context.Dialect!, RequireDeltaTable(context.Model!),
            new[] { ChangeSetDelta.Column.InverseOp }, new() { [ChangeSetDelta.Column.Id] = replayed.Id },
            forUpdate: true, context.CancellationToken);
        if (delta?[ChangeSetDelta.Column.InverseOp] is Erased)
            throw new BifrostExecutionError("The row was erased and cannot be restored.")
            {
                ErrorCode = BifrostExecutionError.ErasedCode,
            };
    }

    /// <summary>A delta as read: <paramref name="Image"/> is null unless the read asked for it.</summary>
    private sealed record StoredDelta(string Table, string Pk, string? Image);

    private sealed record DeltaOfRow(long Id, string Row, string Op, DateTimeOffset CreatedAt);

    /// <summary>
    /// A row's name, compared as text. <see cref="Exact"/> spells the key canonically. Rows that differ only in
    /// letter case, accents or spaces share <see cref="Folded"/>: a column's collation may take the two for one
    /// key, so a delta that matches only there is judged by the key its image stored.
    /// </summary>
    private readonly record struct RowKey(string Exact, string Folded)
    {
        // Letters as they are, so that folding reaches them.
        private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static RowKey Of(IDbModel model, IDbTable? table, string tableName, string json)
        {
            var exact = Spell(model, table, tableName, json);
            return new RowKey(exact, Fold(exact));
        }

        private static string Fold(string text)
            => string.Concat(text.Normalize(NormalizationForm.FormD)
                    .Where(c => !char.IsWhiteSpace(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
                .ToUpperInvariant();

        private static string Spell(IDbModel model, IDbTable? table, string tableName, string json)
        {
            try
            {
                if (table is not null && JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) is { } stored)
                {
                    var values = new Dictionary<string, JsonElement>(stored, StringComparer.OrdinalIgnoreCase);
                    json = JsonSerializer.Serialize(table.KeyColumns.ToDictionary(
                        column => column.ColumnName,
                        column => KeyValueCanonicalizer.Canonicalize(model.TypeMapper, column, ValueOf(values[column.ColumnName]))), Readable);
                }
            }
            // A key the model no longer reads (a table changed since) names its row as it was written.
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or BifrostExecutionError)
            {
            }
            return $"{tableName} {json}";
        }

        private static object? ValueOf(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            // Text, so that the column's type alone decides how a number is read.
            _ => value.GetRawText(),
        };
    }

    private static Dictionary<string, IDbTable> TablesByName(IDbModel model)
        => model.Tables.Concat(model.HiddenTables)
            .DistinctBy(table => $"{table.TableSchema}.{table.DbName}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(table => $"{table.TableSchema}.{table.DbName}", StringComparer.OrdinalIgnoreCase);

    /// <summary>The row a delta belongs to: by the key its image stored, which the caller's spelling need not match.</summary>
    private static string RowOf(IDbModel model, Dictionary<string, IDbTable> tables, StoredDelta delta)
        => RowKey.Of(model, tables.GetValueOrDefault(delta.Table), delta.Table, delta.Image ?? delta.Pk).Exact;

    /// <summary>When each erased row was last erased.</summary>
    private static async Task<Dictionary<string, DateTimeOffset>> LoadErasuresAsync(
        IDbModel model, DbConnection connection, ISqlDialect dialect, CancellationToken cancellationToken)
    {
        var tables = TablesByName(model);
        var historyTables = tables.Values
            .Select(HistoryConfig.FromTable)
            .Where(history => history.RecordsHistory)
            .Select(history => history.ResolveTargetName(model))
            .OfType<string>()
            .Select(name => ModelTableReference.Find(model, name))
            .OfType<IDbTable>()
            .Distinct();
        var erasures = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var table in historyTables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT {dialect.EscapeIdentifier(MetadataKeys.History.Column.Entity)}, {dialect.EscapeIdentifier(MetadataKeys.History.Column.EntityId)}, " +
                $"{dialect.EscapeIdentifier(MetadataKeys.History.Column.ChangedAt)} FROM {dialect.TableReference(table.TableSchema, table.DbName)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.History.Column.Op)}=@op";
            Add(command, "@op", HistoryErasure.EraseOp);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = RowOf(model, tables, new StoredDelta(reader.GetString(0), reader.GetString(1), Image: null));
                var at = DeferredTimestamp.ReadUtc(reader.GetValue(2));
                if (!erasures.TryGetValue(row, out var last) || last < at)
                    erasures[row] = at;
            }
        }
        return erasures;
    }

    /// <summary>
    /// The deltas that are not cleared yet, oldest first: of one table, without their images, or of all tables with
    /// them. <paramref name="rowOf"/> names each delta's row as it is read, so no image outlives its own row of the
    /// result. A delta another transaction has yet to commit is not waited for where the dialect can pass it over
    /// (<see cref="ISqlDialect.CommittedRowsTableHint"/>).
    /// </summary>
    private static async Task<List<DeltaOfRow>> LoadDeltasAsync(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbTable deltaTable, string? tableName,
        Func<StoredDelta, string> rowOf, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var columns = new List<string>
        {
            ChangeSetDelta.Column.Id, ChangeSetDelta.Column.Table, ChangeSetDelta.Column.Pk, ChangeSetDelta.Column.Op, ChangeSetDelta.Column.CreatedAt,
        };
        if (tableName is null)
            columns.AddRange([ChangeSetDelta.Column.BeforeImage, ChangeSetDelta.Column.AfterImage]);
        command.CommandText =
            $"SELECT {string.Join(", ", columns.Select(dialect.EscapeIdentifier))} " +
            $"FROM {dialect.TableReference(deltaTable.TableSchema, deltaTable.DbName)}{dialect.CommittedRowsTableHint} " +
            $"WHERE {dialect.EscapeIdentifier(ChangeSetDelta.Column.InverseOp)}<>@erased" +
            (tableName is null ? "" : $" AND {dialect.EscapeIdentifier(ChangeSetDelta.Column.Table)}=@table") +
            $" ORDER BY {dialect.EscapeIdentifier(ChangeSetDelta.Column.Id)}";
        Add(command, "@erased", Erased);
        if (tableName is not null)
            Add(command, "@table", tableName);
        var deltas = new List<DeltaOfRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var image = tableName is not null ? null : !reader.IsDBNull(5) ? reader.GetString(5) : !reader.IsDBNull(6) ? reader.GetString(6) : null;
            deltas.Add(new DeltaOfRow(
                Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                rowOf(new StoredDelta(reader.GetString(1), reader.GetString(2), image)),
                reader.GetString(3), DeferredTimestamp.ReadUtc(reader.GetValue(4))));
        }
        return deltas;
    }

    private static async Task ClearAsync(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbTable deltaTable, IReadOnlyList<long> ids,
        CancellationToken cancellationToken)
    {
        // The hint keeps an erasure's scan off other transactions' rows, which it must not wait for while it holds
        // its own. On its own connection the update holds nothing yet, and waits.
        var hint = transaction is null ? "" : dialect.SkipLockedTableHint;
        foreach (var chunk in ids.Chunk(IdsPerUpdate))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"UPDATE {dialect.TableReference(deltaTable.TableSchema, deltaTable.DbName)}{hint} SET " +
                $"{dialect.EscapeIdentifier(ChangeSetDelta.Column.InverseOp)}=@erased, " +
                $"{dialect.EscapeIdentifier(ChangeSetDelta.Column.BeforeImage)}=NULL, {dialect.EscapeIdentifier(ChangeSetDelta.Column.AfterImage)}=NULL " +
                $"WHERE {dialect.EscapeIdentifier(ChangeSetDelta.Column.Id)} IN ({string.Join(",", chunk.Select((_, i) => $"@id{i}"))})";
            Add(command, "@erased", Erased);
            for (var i = 0; i < chunk.Length; i++)
                Add(command, $"@id{i}", chunk[i]);
            // None of these may be passed over.
            if (await command.ExecuteCountedWriteAsync(dialect, cancellationToken) != chunk.Length)
                throw new BifrostExecutionError("The undo store changed while an erased row was cleared from it.")
                {
                    ErrorCode = BifrostExecutionError.ConflictCode,
                };
        }
    }

    private static IDbTable RequireDeltaTable(IDbModel model)
        => ModelTableReference.Find(model, ChangeSetDelta.Table)
           ?? throw new BifrostExecutionError($"Deferred store table '{ChangeSetDelta.Table}' was not found in the model.");

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
