using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using static BifrostQL.Core.Model.MetadataKeys.Deferred;

namespace BifrostQL.Core.Modules.Deferred;

/// <summary>
/// What the undo store keeps of a row an erasure removed (<see cref="HistoryErasure"/>): that the row was
/// written, never its values. Each of its deltas stays as a tombstone, with its table, key and operation,
/// <see cref="Erased"/> in place of the inverse and no images, and <see cref="DeferredUndoEngine"/> passes it over.
/// <para>The same happens to what it keeps from before a row's <c>clear-columns</c> were cleared
/// (<see cref="Retention.FieldClear"/>). An image short of those columns could not restore a deleted row, and
/// the other columns alone would be a state the row never had.</para>
/// </summary>
public static class DeferredErasedRows
{
    /// <summary>The <c>inverse_op</c> of a delta whose row was erased: it has no inverse.</summary>
    internal const string Erased = "erased";

    // An UPDATE names at most this many ids, well under every engine's parameter limit.
    private const int IdsPerUpdate = 500;

    /// <summary>How long after its history entry an erasure may have written a delta of its own.</summary>
    private static readonly TimeSpan OwnDeltaDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Clears the images that the undo store holds of rows already erased, for every <c>erase</c> entry in the
    /// model's history tables, and those older than a row's last <c>clear</c> entry, and returns the number of deltas cleared. An erasure clears its row's deltas
    /// itself; this brings a whole store in line with the history, after an upgrade or a restored backup. It can be
    /// run again at any time.
    /// <para>A row that went with an erased one through <c>ON DELETE CASCADE</c> is cleared too
    /// (<see cref="AddCascadedAsync"/>). A key used again after the erasure keeps the deltas of its new row. A row erased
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

        var erasures = await LoadEntriesAsync(model, connection, dialect, HistoryErasure.EraseOp, cancellationToken);
        var clears = await LoadEntriesAsync(model, connection, dialect, HistoryErasure.ClearOp, cancellationToken);
        if (erasures.Count == 0 && clears.Count == 0)
            return 0;

        var tables = TablesByName(model);
        var cascades = tables.Values.OfType<DbTable>().SelectMany(parent => parent.DeleteCascades)
            .Where(ReferencesThePrimaryKey)
            .ToLookup(link => $"{link.ChildTable.TableSchema}.{link.ChildTable.DbName}", StringComparer.OrdinalIgnoreCase);
        var deltas = await LoadDeltasAsync(
            connection, null, dialect, deltaTable, tableName: null, delta => RowOf(model, tables, delta), cancellationToken,
            delta => ReferencesOf(model, cascades[delta.Table], delta));
        await AddCascadedAsync(model, connection, dialect, tables, deltas, erasures, cancellationToken);
        var ids = new List<long>();
        // Rows whose first delta after the erasure has been read.
        var passed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var delta in deltas)
        {
            // A cleared row stays, and a clear leaves no delta of its own: what is newer is a later write's.
            if (clears.TryGetValue(delta.Row, out var clearedAt) && delta.CreatedAt <= clearedAt)
            {
                ids.Add(delta.Id);
                continue;
            }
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
    /// the store, on the transaction that erases them or clears their <c>clear-columns</c>. The rows' deltas are all committed by then: whoever wrote one
    /// held its row until its own commit.
    /// </summary>
    internal static async Task ClearRowsAsync(
        MutationObserverContext context, IDbTable table, IEnumerable<IReadOnlyDictionary<string, object?>> keys)
    {
        var deltaTable = RequireDeltaTable(context.Model!);
        var tableName = $"{table.TableSchema}.{table.DbName}";
        RowKey KeyOf(string json) => RowKey.Of(context.Model!, table, tableName, json);
        var erased = keys.Select(key => RowKey.Of(context.Model!, table, key)).ToList();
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

    /// <summary>
    /// The rows of <paramref name="table"/> (<see cref="RowKey.Exact"/>) with a stored image that passes
    /// <paramref name="holds"/>, in one read of the store. <see cref="ClearRowsAsync"/> clears what this finds:
    /// a delta belongs to the row its key names, or to the one its image stored when both fold alike.
    /// </summary>
    internal static async Task<HashSet<string>> RowsHoldingAsync(
        DbConnection connection, ISqlDialect dialect, IDbModel model, IDbTable table, Func<string, bool> holds, CancellationToken cancellationToken)
    {
        var deltaTable = RequireDeltaTable(model);
        var tableName = $"{table.TableSchema}.{table.DbName}";
        var rows = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var (_, _, _, delta) in ReadDeltasAsync(connection, null, dialect, deltaTable, tableName, withImages: true, cancellationToken))
        {
            if (!(delta.BeforeImage is { } before && holds(before)) && !(delta.AfterImage is { } after && holds(after)))
                continue;
            var named = RowKey.Of(model, table, tableName, delta.Pk);
            rows.Add(named.Exact);
            var stored = RowKey.Of(model, table, tableName, (delta.BeforeImage ?? delta.AfterImage)!);
            if (stored.Folded == named.Folded)
                rows.Add(stored.Exact);
        }
        return rows;
    }

    /// <summary>
    /// Adds to <paramref name="erasures"/> the rows that an erased row took with it through <c>ON DELETE CASCADE</c>, at
    /// every depth the store shows. Such a row was there when its parent was erased, its last image then
    /// references that parent, and it is gone since: the table does not have it, or the next delta inserts it anew. A
    /// row deleted by itself before that, or moved to another parent, is not one.
    /// </summary>
    private static async Task AddCascadedAsync(
        IDbModel model, DbConnection connection, ISqlDialect dialect, Dictionary<string, IDbTable> tables,
        IReadOnlyList<DeltaOfRow> deltas, Dictionary<string, DateTimeOffset> erasures, CancellationToken cancellationToken)
    {
        var rows = deltas.GroupBy(delta => delta.Row, StringComparer.Ordinal)
            .Where(row => row.Any(delta => delta.Parents.Count > 0))
            .Select(row => row.ToList()).ToList();
        // By folded name: a collation may let a child spell its parent's key differently. Whether the child is gone decides.
        var erasedParents = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var (row, at) in erasures)
            Widen(row, at);
        // Each round finds the rows one level below those of the last.
        for (var found = true; found;)
        {
            found = false;
            var unseen = new List<(DeltaOfRow Last, DateTimeOffset ErasedAt)>();
            foreach (var row in rows)
                foreach (var (parent, erasedAt) in row.SelectMany(delta => delta.Parents).Distinct().SelectMany(ErasuresOf).ToList())
                {
                    if (erasures.TryGetValue(row[0].Row, out var known) && known >= erasedAt)
                        continue;
                    var last = row.LastOrDefault(delta => delta.CreatedAt <= erasedAt);
                    if (last is null || last.Op == "delete" || !last.Parents.Contains(parent))
                        continue;
                    var next = row.FirstOrDefault(delta => delta.CreatedAt > erasedAt);
                    if (next is null)
                        unseen.Add((last, erasedAt));
                    else if (next.Op == "insert")
                        Add(last.Row, erasedAt);
                }

            foreach (var ofTable in unseen.GroupBy(row => row.Last.Table, StringComparer.Ordinal))
            {
                var gone = await GoneAsync(model, connection, dialect, tables[ofTable.Key], ofTable.Key, ofTable.Select(row => row.Last), cancellationToken);
                foreach (var (last, erasedAt) in ofTable.Where(row => gone.Contains(row.Last.Row)))
                    if (!erasures.TryGetValue(last.Row, out var known) || known < erasedAt)
                        Add(last.Row, erasedAt);
                // Asked once: a row that is still there was not removed.
                var kept = ofTable.Select(row => row.Last.Row).Where(row => !gone.Contains(row)).ToHashSet(StringComparer.Ordinal);
                rows.RemoveAll(row => kept.Contains(row[0].Row));
            }

            void Add(string row, DateTimeOffset at)
            {
                erasures[row] = at;
                Widen(row, at);
                found = true;
            }
        }

        // The parent's own erasure, then the latest of a row whose name differs only in case, accents or spaces.
        IEnumerable<(RowKey Parent, DateTimeOffset At)> ErasuresOf(RowKey parent)
        {
            var own = erasures.TryGetValue(parent.Exact, out var at);
            if (own)
                yield return (parent, at);
            if (erasedParents.TryGetValue(parent.Folded, out var latest) && !(own && latest == at))
                yield return (parent, latest);
        }

        void Widen(string row, DateTimeOffset at)
        {
            var folded = RowKey.Fold(row);
            if (!erasedParents.TryGetValue(folded, out var known) || known < at)
                erasedParents[folded] = at;
        }
    }

    /// <summary>
    /// The exact names of the rows of one table, each given by its last delta, that the table no longer has. One whose
    /// key cannot be looked up, because the table's key changed since, counts as still there.
    /// </summary>
    private static async Task<HashSet<string>> GoneAsync(
        IDbModel model, DbConnection connection, ISqlDialect dialect, IDbTable table, string tableName, IEnumerable<DeltaOfRow> rows,
        CancellationToken cancellationToken)
    {
        var keyColumns = table.KeyColumns.ToList();
        var gone = new HashSet<string>(StringComparer.Ordinal);
        // The database may return a row under another spelling than the one asked for, so names that fold alike are
        // asked for in separate reads.
        var reads = rows.Where(row => row.Key is not null).DistinctBy(row => row.Row, StringComparer.Ordinal)
            .GroupBy(row => RowKey.Fold(row.Row), StringComparer.Ordinal)
            .SelectMany(alike => alike.Select((row, read) => (Row: row, Folded: alike.Key, Read: read)))
            .GroupBy(row => row.Read, row => (row.Row, row.Folded));
        foreach (var asked in reads)
        {
            var left = (await MutationCommandExecutor.LoadRowsByKeys(
                    connection, null, dialect, table, keyColumns, keyColumns.Select(column => column.ColumnName).ToList(),
                    asked.Select(row => row.Row.Key!).ToList(), IdsPerUpdate, cancellationToken))
                .Select(row => RowKey.Of(model, table, tableName, JsonSerializer.Serialize(row)).Folded)
                .ToHashSet(StringComparer.Ordinal);
            gone.UnionWith(asked.Where(row => !left.Contains(row.Folded)).Select(row => row.Row.Row));
        }
        return gone;
    }

    private static bool ReferencesThePrimaryKey(TableLinkDto link)
        => link.ParentIds.Select(column => column.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(link.ParentTable.KeyColumns.Select(column => column.ColumnName));

    /// <summary>
    /// The rows that the row of <paramref name="delta"/>, as the write left it, references through
    /// <paramref name="links"/>, and the row's own key as stored.
    /// </summary>
    private static References ReferencesOf(IDbModel model, IEnumerable<TableLinkDto> links, StoredDelta delta)
    {
        if (delta.AfterImage is null || !links.Any())
            return References.None;
        var image = new Dictionary<string, JsonElement>(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(delta.AfterImage)!, StringComparer.OrdinalIgnoreCase);
        var parents = new List<RowKey>();
        foreach (var link in links)
        {
            var key = new Dictionary<string, JsonElement>();
            for (var i = 0; i < link.ChildIds.Count; i++)
                if (image.TryGetValue(link.ChildIds[i].ColumnName, out var value) && value.ValueKind != JsonValueKind.Null)
                    key[link.ParentIds[i].ColumnName] = value;
            if (key.Count == link.ChildIds.Count)
                parents.Add(RowKey.Of(
                    model, link.ParentTable, $"{link.ParentTable.TableSchema}.{link.ParentTable.DbName}", JsonSerializer.Serialize(key)));
        }
        return new References(parents, RowKey.StoredValuesOf(model, links.First().ChildTable, delta.AfterImage));
    }

    /// <summary>A delta as read: its images are null unless the read asked for them.</summary>
    private sealed record StoredDelta(string Table, string Pk, string? BeforeImage, string? AfterImage);

    private sealed record References(IReadOnlyList<RowKey> Parents, IReadOnlyDictionary<string, object?>? Key)
    {
        public static readonly References None = new(Array.Empty<RowKey>(), null);
    }

    private sealed record DeltaOfRow(
        long Id, string Table, string Row, string Op, DateTimeOffset CreatedAt, IReadOnlyList<RowKey> Parents,
        IReadOnlyDictionary<string, object?>? Key);

    /// <summary>
    /// A row's name, compared as text. <see cref="Exact"/> spells the key canonically. Rows that differ only in
    /// letter case, accents or spaces share <see cref="Folded"/>: a column's collation may take the two for one
    /// key, so a delta that matches only there is judged by the key its image stored.
    /// </summary>
    internal readonly record struct RowKey(string Exact, string Folded)
    {
        // Letters as they are, so that folding reaches them.
        private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static RowKey Of(IDbModel model, IDbTable table, IReadOnlyDictionary<string, object?> key)
            => Of(model, table, $"{table.TableSchema}.{table.DbName}", JsonSerializer.Serialize(key));

        public static RowKey Of(IDbModel model, IDbTable? table, string tableName, string json)
        {
            var exact = Spell(model, table, tableName, json);
            return new RowKey(exact, Fold(exact));
        }

        public static string Fold(string text)
            => string.Concat(text.Normalize(NormalizationForm.FormD)
                    .Where(c => !char.IsWhiteSpace(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
                .ToUpperInvariant();

        private static string Spell(IDbModel model, IDbTable? table, string tableName, string json)
        {
            // A key the model no longer reads (a table changed since) names its row as it was written.
            return $"{tableName} {(table is not null && ValuesOf(model, table, json) is { } values ? JsonSerializer.Serialize(values, Readable) : json)}";
        }

        /// <summary>The key's values by column, each in its column's canonical form; null for a key the model does not read.</summary>
        private static Dictionary<string, object?>? ValuesOf(IDbModel model, IDbTable table, string json)
            => Read(table, json, (column, value) => KeyValueCanonicalizer.Canonicalize(model.TypeMapper, column, ValueOf(value)));

        /// <summary>The key's values as the database stores them, to find the row by; null for a key the model does not read.</summary>
        public static Dictionary<string, object?>? StoredValuesOf(IDbModel model, IDbTable table, string json)
            => ValuesOf(model, table, json) is null ? null : Read(table, json, (column, value) =>
                value.ValueKind != JsonValueKind.String ? KeyValueCanonicalizer.Canonicalize(model.TypeMapper, column, ValueOf(value))
                : ValidationRules.IsBinaryType(column.DataType) ? value.GetBytesFromBase64()
                : value.GetString());

        private static Dictionary<string, object?>? Read(IDbTable table, string json, Func<ColumnDto, JsonElement, object?> read)
        {
            try
            {
                if (JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) is not { } stored)
                    return null;
                var values = new Dictionary<string, JsonElement>(stored, StringComparer.OrdinalIgnoreCase);
                return table.KeyColumns.ToDictionary(
                    column => column.ColumnName,
                    column => read(column, values[column.ColumnName]));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or BifrostExecutionError)
            {
                return null;
            }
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
        => RowKey.Of(model, tables.GetValueOrDefault(delta.Table), delta.Table,
            delta.BeforeImage ?? delta.AfterImage ?? delta.Pk).Exact;

    /// <summary>When the history last recorded <paramref name="op"/> for each row.</summary>
    private static async Task<Dictionary<string, DateTimeOffset>> LoadEntriesAsync(
        IDbModel model, DbConnection connection, ISqlDialect dialect, string op, CancellationToken cancellationToken)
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
        var entries = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var table in historyTables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT {dialect.EscapeIdentifier(MetadataKeys.History.Column.Entity)}, {dialect.EscapeIdentifier(MetadataKeys.History.Column.EntityId)}, " +
                $"{dialect.EscapeIdentifier(MetadataKeys.History.Column.ChangedAt)} FROM {dialect.TableReference(table.TableSchema, table.DbName)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.History.Column.Op)}=@op";
            Add(command, "@op", op);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = RowOf(model, tables, new StoredDelta(reader.GetString(0), reader.GetString(1), BeforeImage: null, AfterImage: null));
                var at = DeferredTimestamp.ReadUtc(reader.GetValue(2));
                if (!entries.TryGetValue(row, out var last) || last < at)
                    entries[row] = at;
            }
        }
        return entries;
    }

    /// <summary>
    /// The deltas that are not cleared yet, oldest first: of one table, without their images, or of all tables with
    /// them. <paramref name="rowOf"/> names each delta's row, and <paramref name="referencesOf"/> the rows that one
    /// references, as it is read, so no image outlives its own row of the result. A delta another transaction has yet to
    /// commit is not waited for where the dialect can pass it over (<see cref="ISqlDialect.CommittedRowsTableHint"/>).
    /// </summary>
    private static async Task<List<DeltaOfRow>> LoadDeltasAsync(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbTable deltaTable, string? tableName,
        Func<StoredDelta, string> rowOf, CancellationToken cancellationToken, Func<StoredDelta, References>? referencesOf = null)
    {
        var deltas = new List<DeltaOfRow>();
        await foreach (var (id, op, at, stored) in ReadDeltasAsync(connection, transaction, dialect, deltaTable, tableName, withImages: tableName is null, cancellationToken))
        {
            var references = referencesOf?.Invoke(stored) ?? References.None;
            deltas.Add(new DeltaOfRow(id, stored.Table, rowOf(stored), op, at, references.Parents, references.Key));
        }
        return deltas;
    }

    private static async IAsyncEnumerable<(long Id, string Op, DateTimeOffset CreatedAt, StoredDelta Delta)> ReadDeltasAsync(
        DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, IDbTable deltaTable, string? tableName, bool withImages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var columns = new List<string>
        {
            ChangeSetDelta.Column.Id, ChangeSetDelta.Column.Table, ChangeSetDelta.Column.Pk, ChangeSetDelta.Column.Op, ChangeSetDelta.Column.CreatedAt,
        };
        if (withImages)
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
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var stored = new StoredDelta(
                reader.GetString(1), reader.GetString(2),
                !withImages || reader.IsDBNull(5) ? null : reader.GetString(5),
                !withImages || reader.IsDBNull(6) ? null : reader.GetString(6));
            yield return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), reader.GetString(3), DeferredTimestamp.ReadUtc(reader.GetValue(4)), stored);
        }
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

    internal static IDbTable RequireDeltaTable(IDbModel model)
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
