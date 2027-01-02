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

    private const string KeptAdvice = "delete those that belong to an erased or cleared one";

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
    /// under a custom history writer that left no <c>erase</c> entry is not found. In a table with a tenant column a
    /// delta is the erased row's only when its image stored the tenant that the entry names.</para>
    /// </summary>
    public static async Task<int> ClearRecordedErasuresAsync(
        IDbModel model, IDbConnFactory connections, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(connections);
        var dialect = connections.Dialect;
        var deltaTable = RequireDeltaTable(model);
        await using var connection = await WriteConnection.OpenAsync(connections, cancellationToken);

        var names = new TenantNames(model, dialect);
        var erasures = await LoadEntriesAsync(model, connection, dialect, HistoryErasure.EraseOp, names, cancellationToken);
        var clears = await LoadEntriesAsync(model, connection, dialect, HistoryErasure.ClearOp, names, cancellationToken);
        if (erasures.Count == 0 && clears.Count == 0)
            return 0;

        var tables = TablesByName(model);
        var cascades = tables.Values.OfType<DbTable>().SelectMany(parent => parent.DeleteCascades)
            .Where(ReferencesThePrimaryKey)
            .ToLookup(link => $"{link.ChildTable.TableSchema}.{link.ChildTable.DbName}", StringComparer.OrdinalIgnoreCase);
        var deltas = await LoadDeltasAsync(
            connection, null, dialect, deltaTable, tableName: null, delta => RowOf(model, tables, delta), cancellationToken,
            delta => ReferencesOf(model, names, tables, cascades[delta.Table], delta));
        for (var i = 0; i < deltas.Count; i++)
        {
            var stored = deltas[i].References;
            var parents = new List<Parent>();
            foreach (var (key, tenant) in stored.Parents)
                parents.Add(new Parent(key, tenant is { } held ? await names.OfAsync(connection, null, held, cancellationToken) : AnyTenant));
            deltas[i] = deltas[i] with { Tenant = await names.OfAsync(connection, null, stored.Tenant, cancellationToken), Parents = parents };
        }
        await AddCascadedAsync(model, connection, dialect, tables, deltas, erasures, cancellationToken);
        var ids = new List<long>();
        // Rows whose first delta after the erasure has been read.
        var passed = new HashSet<RowName>();
        var emptiedKeys = erasures.Concat(clears).GroupBy(entry => entry.Key.Key, StringComparer.Ordinal)
            .ToDictionary(key => key.Key, key => key.Max(entry => entry.Value), StringComparer.Ordinal);
        var kept = new List<DeltaOfRow>();
        foreach (var delta in deltas)
        {
            // A cleared row stays, and a clear leaves no delta of its own: what is newer is a later write's.
            if (clears.TryGetValue(delta.Name, out var clearedAt) && delta.CreatedAt <= clearedAt)
            {
                ids.Add(delta.Id);
                continue;
            }
            if (!erasures.TryGetValue(delta.Name, out var erasedAt))
            {
                if (!clears.ContainsKey(delta.Name) && emptiedKeys.TryGetValue(delta.Row, out var latest) && delta.CreatedAt <= latest)
                    kept.Add(delta);
                continue;
            }
            // The delete that comes right after the entry is the erasure's own; any other delta there is a new row's.
            if (delta.CreatedAt <= erasedAt
                || (passed.Add(delta.Name) && delta.Op == "delete" && delta.CreatedAt - erasedAt <= OwnDeltaDelay))
                ids.Add(delta.Id);
        }
        await ClearAsync(connection, null, dialect, deltaTable, ids, cancellationToken);
        foreach (var ofTable in kept.GroupBy(delta => delta.Table, StringComparer.Ordinal))
            HistoryTrail.ReportKept(
                nameof(DeferredErasedRows), "A scrub for the erased and cleared rows", ofTable.Key, deltaTable,
                HistoryConfig.ResolveTenantScopeColumn(tables[ofTable.Key]),
                ofTable.Select(delta => ((object)delta.Id, delta.Tenant is null)).ToList(), KeptAdvice);
        return ids.Count;
    }

    /// <summary>
    /// Clears every delta of <paramref name="rows"/> of <paramref name="table"/>, in one read of the store, on the
    /// transaction that erases them or clears their <c>clear-columns</c>. A row is given by its key and, in a table
    /// with a tenant column, that column's value. The rows' deltas are all committed by then: whoever wrote one held
    /// its row until its own commit.
    /// <para>A delta is the row's when its key and its tenant are. Its tenant is the one its image stored, not the one
    /// of its change set: that is the writer's, and nothing when the writer named none. A delta under the row's key
    /// with another tenant, or an image that names none, is kept and reported in the log.</para>
    /// </summary>
    internal static async Task ClearRowsAsync(
        MutationObserverContext context, IDbTable table, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var (connection, transaction, dialect, model) = (context.Connection!, context.Transaction, context.Dialect!, context.Model!);
        var deltaTable = RequireDeltaTable(model);
        var tableName = $"{table.TableSchema}.{table.DbName}";
        var tenantColumn = HistoryConfig.ResolveTenantScopeColumn(table);
        var names = new TenantNames(model, dialect);
        RowKey KeyOf(string json) => RowKey.Of(model, table, tableName, json);
        ValueTask<string?> TenantOf(string? json) => names.OfAsync(connection, transaction, names.In(table, json), context.CancellationToken);

        var erased = new HashSet<RowName>();
        foreach (var row in rows.Select(row => JsonSerializer.Serialize(row)))
            erased.Add(new RowName(KeyOf(row).Exact, await TenantOf(row)));
        var exact = erased.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var folded = exact.Select(RowKey.Fold).ToHashSet(StringComparer.Ordinal);

        var ids = new List<long>();
        // Those that only their image can decide.
        var unsure = new Dictionary<long, string>();
        foreach (var delta in await LoadDeltasAsync(
                     connection, transaction, dialect, deltaTable, tableName, stored => stored.Pk, context.CancellationToken))
        {
            var named = KeyOf(delta.Row);
            if (tenantColumn is null && exact.Contains(named.Exact))
                ids.Add(delta.Id);
            else if (folded.Contains(named.Folded))
                unsure.Add(delta.Id, named.Exact);
        }

        var kept = new List<(object Id, bool Unknown)>();
        foreach (var chunk in unsure.Keys.Chunk(IdsPerUpdate))
        {
            var images = await LoadImagesAsync(chunk);
            if (images.Count != chunk.Length)
                throw StoreChanged();
            foreach (var (id, image) in images)
            {
                var key = exact.Contains(unsure[id]) ? unsure[id] : image is null ? null : KeyOf(image).Exact;
                if (key is null || !exact.Contains(key))
                    continue;
                var tenant = await TenantOf(image);
                if (tenant is not null && erased.Contains(new RowName(key, tenant)))
                    ids.Add(id);
                else
                    kept.Add((id, tenant is null));
            }
        }
        await ClearAsync(connection, transaction, dialect, deltaTable, ids, context.CancellationToken);
        HistoryTrail.ReportKept(
            nameof(DeferredErasedRows), $"{(Retention.FieldClear.Of(context.MutationState) is null ? "An erasure" : "A clear")} of {rows.Count} row(s)",
            tableName, deltaTable, tenantColumn, kept, KeptAdvice);

        async Task<List<(long Id, string? Image)>> LoadImagesAsync(IEnumerable<long> deltas)
            => (await MutationCommandExecutor.LoadRowsByKeys(
                    connection, transaction, dialect, deltaTable, new[] { deltaTable.ColumnLookup[ChangeSetDelta.Column.Id] },
                    new[] { ChangeSetDelta.Column.Id, ChangeSetDelta.Column.BeforeImage, ChangeSetDelta.Column.AfterImage },
                    deltas.Select(id => new Dictionary<string, object?> { [ChangeSetDelta.Column.Id] = id }).ToList(),
                    IdsPerUpdate, context.CancellationToken))
                .Select(row => (Convert.ToInt64(row[ChangeSetDelta.Column.Id], CultureInfo.InvariantCulture),
                    (row[ChangeSetDelta.Column.BeforeImage] ?? row[ChangeSetDelta.Column.AfterImage]) as string))
                .ToList();
    }

    /// <summary>
    /// The rows of <paramref name="table"/> with a stored image that passes <paramref name="holds"/>, in one read of
    /// the store. <see cref="ClearRowsAsync"/> clears what this finds: a delta belongs to the row its key names, or to
    /// the one its image stored when both fold alike, and to the tenant its image stored. One whose image names no
    /// tenant is nobody's.
    /// </summary>
    internal static async Task<HashSet<RowName>> RowsHoldingAsync(
        DbConnection connection, ISqlDialect dialect, IDbModel model, IDbTable table, TenantNames names, Func<string, bool> holds,
        CancellationToken cancellationToken)
    {
        var deltaTable = RequireDeltaTable(model);
        var tableName = $"{table.TableSchema}.{table.DbName}";
        var found = new HashSet<(string Key, TenantNames.Stored Tenant)>();
        await foreach (var (_, _, _, delta) in ReadDeltasAsync(connection, null, dialect, deltaTable, tableName, withImages: true, cancellationToken))
        {
            var images = new[] { delta.BeforeImage, delta.AfterImage }.OfType<string>().ToArray();
            if (!images.Any(holds))
                continue;
            var tenant = names.In(table, images[0]);
            var named = RowKey.Of(model, table, tableName, delta.Pk);
            found.Add((named.Exact, tenant));
            var stored = RowKey.Of(model, table, tableName, images[0]);
            if (stored.Folded == named.Folded)
                found.Add((stored.Exact, tenant));
        }

        var rows = new HashSet<RowName>();
        foreach (var (key, tenant) in found)
            if (await names.OfAsync(connection, null, tenant, cancellationToken) is { } name)
                rows.Add(new RowName(key, name));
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
        IReadOnlyList<DeltaOfRow> deltas, Dictionary<RowName, DateTimeOffset> erasures, CancellationToken cancellationToken)
    {
        var rows = deltas.GroupBy(delta => delta.Row, StringComparer.Ordinal)
            .Where(row => row.Any(delta => delta.Parents.Count > 0))
            .Select(row => row.ToList()).ToList();
        // By folded name: a collation may let a child spell its parent's key differently. Whether the child is gone decides.
        var erasedParents = new Dictionary<RowName, DateTimeOffset>();
        var erasedExactly = new Dictionary<RowName, DateTimeOffset>();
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
                    var last = row.LastOrDefault(delta => delta.CreatedAt <= erasedAt);
                    if (last is null || last.Tenant is null || last.Op == "delete" || !last.Parents.Contains(parent))
                        continue;
                    if (erasures.TryGetValue(last.Name, out var known) && known >= erasedAt)
                        continue;
                    var next = row.FirstOrDefault(delta => delta.CreatedAt > erasedAt);
                    if (next is null)
                        unseen.Add((last, erasedAt));
                    else if (next.Op == "insert")
                        Add(last.Name, erasedAt);
                }

            foreach (var ofTable in unseen.GroupBy(row => row.Last.Table, StringComparer.Ordinal))
            {
                var gone = await GoneAsync(model, connection, dialect, tables[ofTable.Key], ofTable.Key, ofTable.Select(row => row.Last), cancellationToken);
                foreach (var (last, erasedAt) in ofTable.Where(row => gone.Contains(row.Last.Row)))
                    if (!erasures.TryGetValue(last.Name, out var known) || known < erasedAt)
                        Add(last.Name, erasedAt);
                // Asked once: a row that is still there was not removed.
                var kept = ofTable.Select(row => row.Last.Row).Where(row => !gone.Contains(row)).ToHashSet(StringComparer.Ordinal);
                rows.RemoveAll(row => kept.Contains(row[0].Row));
            }

            void Add(RowName row, DateTimeOffset at)
            {
                erasures[row] = at;
                Widen(row, at);
                found = true;
            }
        }

        // The parent's own erasure, then the latest of a row whose name differs only in case, accents or spaces.
        IEnumerable<(Parent Parent, DateTimeOffset At)> ErasuresOf(Parent parent)
        {
            var own = erasedExactly.TryGetValue(new RowName(parent.Key.Exact, parent.Tenant), out var at);
            if (own)
                yield return (parent, at);
            if (erasedParents.TryGetValue(new RowName(parent.Key.Folded, parent.Tenant), out var latest) && !(own && latest == at))
                yield return (parent, latest);
        }

        void Widen(RowName row, DateTimeOffset at)
        {
            foreach (var tenant in new[] { row.Tenant, AnyTenant })
            {
                Latest(erasedExactly, new RowName(row.Key, tenant), at);
                Latest(erasedParents, new RowName(RowKey.Fold(row.Key), tenant), at);
            }
        }
    }

    private static void Latest(Dictionary<RowName, DateTimeOffset> times, RowName row, DateTimeOffset at)
    {
        if (!times.TryGetValue(row, out var known) || known < at)
            times[row] = at;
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
    private static References ReferencesOf(
        IDbModel model, TenantNames names, Dictionary<string, IDbTable> tables, IEnumerable<TableLinkDto> links, StoredDelta delta)
    {
        var tenant = names.In(tables.GetValueOrDefault(delta.Table), delta.BeforeImage ?? delta.AfterImage);
        if (delta.AfterImage is null || !links.Any())
            return References.None with { Tenant = tenant };
        var image = new Dictionary<string, JsonElement>(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(delta.AfterImage)!, StringComparer.OrdinalIgnoreCase);
        var parents = new List<(RowKey, TenantNames.Stored?)>();
        foreach (var link in links)
        {
            var key = new Dictionary<string, JsonElement>();
            for (var i = 0; i < link.ChildIds.Count; i++)
                if (image.TryGetValue(link.ChildIds[i].ColumnName, out var value) && value.ValueKind != JsonValueKind.Null)
                    key[link.ParentIds[i].ColumnName] = value;
            if (key.Count == link.ChildIds.Count)
                parents.Add((RowKey.Of(
                    model, link.ParentTable, $"{link.ParentTable.TableSchema}.{link.ParentTable.DbName}", JsonSerializer.Serialize(key)),
                    ParentTenantOf(link)));
        }
        return new References(parents, RowKey.StoredValuesOf(model, links.First().ChildTable, delta.AfterImage), tenant);

        // The row's own tenant, read as the parent's table reads it. Null when only the parent's table has a tenant
        // column: the image does not say which tenant's parent it references.
        TenantNames.Stored? ParentTenantOf(TableLinkDto link)
        {
            if (HistoryConfig.ResolveTenantScopeColumn(link.ParentTable) is not { } column)
                return names.In(link.ParentTable, null);
            return HistoryConfig.ResolveTenantScopeColumn(link.ChildTable) is not { } own ? null
                : names.In(link.ParentTable, image.TryGetValue(own, out var held)
                    ? JsonSerializer.Serialize(new Dictionary<string, JsonElement> { [column] = held })
                    : null);
        }
    }

    /// <summary>A delta as read: its images are null unless the read asked for them.</summary>
    private sealed record StoredDelta(string Table, string Pk, string? BeforeImage, string? AfterImage);

    private sealed record References(
        IReadOnlyList<(RowKey Key, TenantNames.Stored? Tenant)> Parents, IReadOnlyDictionary<string, object?>? Key, TenantNames.Stored Tenant)
    {
        public static readonly References None = new(Array.Empty<(RowKey, TenantNames.Stored?)>(), null, default);
    }

    /// <summary>A row by its <see cref="RowKey"/>'s text and its tenant (<see cref="TenantNames"/>), null when that is not known.</summary>
    internal readonly record struct RowName(string Key, string? Tenant);

    /// <summary>Stands for the parent's tenant where the child's image does not say. No <see cref="TenantNames"/> name is spelled so.</summary>
    private const string AnyTenant = "*";

    /// <summary>Stands for the tenant of an entry that names none, so that no delta matches it.</summary>
    private const string UnknownTenant = "?";

    private readonly record struct Parent(RowKey Key, string? Tenant);

    private sealed record DeltaOfRow(long Id, string Table, string Row, string Op, DateTimeOffset CreatedAt, References References)
    {
        public string? Tenant { get; init; }
        public IReadOnlyList<Parent> Parents { get; init; } = Array.Empty<Parent>();
        public IReadOnlyDictionary<string, object?>? Key => References.Key;
        public RowName Name => new(Row, Tenant);
    }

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
        internal static Dictionary<string, object?>? ValuesOf(IDbModel model, IDbTable table, string json)
            => CanonicalValuesOf(model, table.KeyColumns, json);

        /// <summary>The values of <paramref name="columns"/> in a row's JSON, each in its column's canonical form; null when one is missing or not readable.</summary>
        internal static Dictionary<string, object?>? CanonicalValuesOf(IDbModel model, IEnumerable<ColumnDto> columns, string json)
            => Read(columns, json, (column, value) => KeyValueCanonicalizer.Canonicalize(model.TypeMapper, column, ValueOf(value)));

        /// <summary>The key's values as the database stores them, to find the row by; null for a key the model does not read.</summary>
        public static Dictionary<string, object?>? StoredValuesOf(IDbModel model, IDbTable table, string json)
            => ValuesOf(model, table, json) is null ? null : Read(table.KeyColumns, json, (column, value) =>
                value.ValueKind != JsonValueKind.String ? KeyValueCanonicalizer.Canonicalize(model.TypeMapper, column, ValueOf(value))
                : ValidationRules.IsBinaryType(column.DataType) ? value.GetBytesFromBase64()
                : value.GetString());

        private static Dictionary<string, object?>? Read(IEnumerable<ColumnDto> columns, string json, Func<ColumnDto, JsonElement, object?> read)
        {
            try
            {
                if (JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) is not { } stored)
                    return null;
                var values = new Dictionary<string, JsonElement>(stored, StringComparer.OrdinalIgnoreCase);
                return columns.ToDictionary(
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
    private static async Task<Dictionary<RowName, DateTimeOffset>> LoadEntriesAsync(
        IDbModel model, DbConnection connection, ISqlDialect dialect, string op, TenantNames names, CancellationToken cancellationToken)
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
        var read = new List<(string Row, TenantNames.Stored Tenant, DateTimeOffset At)>();
        foreach (var table in historyTables)
        {
            // The tenant columns of the tables that share this history table: an entry names its row's tenant in its own table's.
            var tenantColumns = tables.Values.Select(HistoryConfig.ResolveTenantScopeColumn).OfType<string>()
                .Where(table.ColumnLookup.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT {dialect.EscapeIdentifier(MetadataKeys.History.Column.Entity)}, {dialect.EscapeIdentifier(MetadataKeys.History.Column.EntityId)}, " +
                $"{dialect.EscapeIdentifier(MetadataKeys.History.Column.ChangedAt)}{string.Concat(tenantColumns.Select(column => $", {dialect.EscapeIdentifier(column)}"))} FROM {dialect.TableReference(table.TableSchema, table.DbName)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.History.Column.Op)}=@op";
            Add(command, "@op", op);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = RowOf(model, tables, new StoredDelta(reader.GetString(0), reader.GetString(1), BeforeImage: null, AfterImage: null));
                var held = tenantColumns.Select((column, i) => (column, Value: DbCell.ReadOrNull(reader, 3 + i)))
                    .ToDictionary(cell => cell.column, cell => cell.Value, StringComparer.OrdinalIgnoreCase);
                read.Add((row, names.In(tables.GetValueOrDefault(reader.GetString(0)), JsonSerializer.Serialize(held)),
                    DeferredTimestamp.ReadUtc(reader.GetValue(2))));
            }
        }

        var entries = new Dictionary<RowName, DateTimeOffset>();
        foreach (var (row, tenant, at) in read)
            Latest(entries, new RowName(row, await names.OfAsync(connection, null, tenant, cancellationToken) ?? UnknownTenant), at);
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
            deltas.Add(new DeltaOfRow(id, stored.Table, rowOf(stored), op, at, references));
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
                throw StoreChanged();
        }
    }

    private static BifrostExecutionError StoreChanged()
        => new("The undo store changed while an erased row was cleared from it.") { ErrorCode = BifrostExecutionError.ConflictCode };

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
