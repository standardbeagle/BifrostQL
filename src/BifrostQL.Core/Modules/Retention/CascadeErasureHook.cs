using System.Runtime.CompilerServices;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Retention;

/// <summary>
/// Erases the rows that the database removes with a purged row through <c>ON DELETE CASCADE</c>, at any depth, as the
/// purged row itself is erased: the undo store keeps none of their values and their change history says <c>erase</c>.
/// <para>The database deletes them, so their keys are read, and locked, before the delete. After it, on the same
/// transaction, each table's rows that are gone are erased together. Rows are read only on the way to a table that has
/// change history or undo records.</para>
/// </summary>
public sealed class CascadeErasureHook(HistoryMutationHook history) : IBeforeCommitMutationHook, IInTransactionMutationHook
{
    private const string CascadedRowsKey = "bifrost.retention.cascaded-rows";

    // One read binds at most this many values. SQL Server compiles a statement with more much more slowly.
    private const int ParameterLimit = 250;

    private sealed record CascadedRows(IDbTable Table, List<IReadOnlyDictionary<string, object?>> Rows);

    /// <summary>Only a purged table whose deletes cascade to a table with change history or undo records.</summary>
    public bool AppliesTo(IDbTable table) => RetentionCascades.From(table).Any;

    /// <summary>Reads the rows that the delete will take with it.</summary>
    public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
    {
        if (!HistoryErasure.Erases(context))
            return Array.Empty<string>();
        if (context.Connection is null || context.Dialect is null)
            throw new BifrostExecutionError("The rows a purge removes by cascade were asked for without an open transaction.");

        var cascades = RetentionCascades.From(context.Table);
        var found = new Dictionary<IDbTable, CascadedRows>();
        var seen = new Dictionary<IDbTable, HashSet<object?[]>>();
        var purged = await LoadAsync(
            context, context.Table, context.Table.KeyColumns.ToList(), ColumnsOf(cascades, context.Table),
            [context.Table.KeyColumns.ToDictionary(key => key.ColumnName, key => context.Data[key.ColumnName])], lockRows: true);
        // A delete that then removes a row this read did not find is refused after it.
        if (purged.Count == 0)
            return Array.Empty<string>();
        var pending = new Queue<CascadedRows>();
        Enqueue(context.Table, purged);

        while (pending.TryDequeue(out var parents))
            foreach (var link in cascades.Of(parents.Table))
            {
                var references = parents.Rows
                    .Where(row => link.ParentIds.All(column => row[column.ColumnName] is not null))
                    .Select(row => Enumerable.Range(0, link.ChildIds.Count)
                        .ToDictionary(i => link.ChildIds[i].ColumnName, i => row[link.ParentIds[i].ColumnName]))
                    .ToList();
                var children = Enqueue(link.ChildTable, await LoadAsync(
                    context, link.ChildTable, link.ChildIds, ColumnsOf(cascades, link.ChildTable), references, lockRows: true));
                if (!RetentionCascades.IsTracked(link.ChildTable))
                    continue;
                if (found.TryGetValue(link.ChildTable, out var earlier))
                    earlier.Rows.AddRange(children);
                else
                    found[link.ChildTable] = new CascadedRows(link.ChildTable, children);
            }

        context.MutationState[CascadedRowsKey] = found.Values.ToList();
        return Array.Empty<string>();

        // The rows not met before, which ends a cycle of rows that reference each other.
        List<IReadOnlyDictionary<string, object?>> Enqueue(IDbTable table, IEnumerable<IReadOnlyDictionary<string, object?>> rows)
        {
            if (!seen.TryGetValue(table, out var known))
                seen[table] = known = new HashSet<object?[]>(RowValues.Comparer);
            var identity = IdentityOf(table, cascades);
            var fresh = rows.Where(row => known.Add(ValuesOf(row, identity))).ToList();
            if (fresh.Count > 0)
                pending.Enqueue(new CascadedRows(table, fresh));
            // A copy: the caller adds to its list.
            return fresh.ToList();
        }
    }

    /// <summary>Erases those of them that are gone.</summary>
    public async ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
    {
        if (context.AffectedRows == 0 || !HistoryErasure.Erases(context))
            return;
        if (!context.MutationState.TryGetValue(CascadedRowsKey, out var stored) || stored is not List<CascadedRows> cascaded)
            throw new BifrostExecutionError("The rows a purge removes by cascade were not read before its delete.");

        foreach (var (table, rows) in cascaded)
        {
            // The database may have left a row: its foreign keys can be switched off, or a trigger can keep it.
            var keyColumns = table.KeyColumns.ToList();
            var keys = keyColumns.Select(column => column.ColumnName).ToList();
            var left = (await LoadAsync(context, table, keyColumns, keys, rows, lockRows: false))
                .Select(row => ValuesOf(row, keys)).ToHashSet(RowValues.Comparer);
            var gone = rows.Where(row => !left.Contains(ValuesOf(row, keys))).ToList();
            if (gone.Count == 0)
                continue;
            if (DeferredConfig.FromTable(table).IsDeferrable)
                await DeferredErasedRows.ClearRowsAsync(
                    context, table, gone.Select(row => keys.ToDictionary(key => key, key => row[key])));
            if (HistoryConfig.FromTable(table).RecordsHistory)
                await history.EraseRowsAsync(context, table, gone);
        }
    }

    // A locked read also keeps new children out until the transaction ends.
    private static Task<List<IReadOnlyDictionary<string, object?>>> LoadAsync(
        MutationObserverContext context, IDbTable table, IReadOnlyList<ColumnDto> by, IReadOnlyCollection<string> columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> values, bool lockRows)
        => MutationCommandExecutor.LoadRowsByKeys(
            context.Connection!, context.Transaction, context.Dialect!, table, by, columns, values, ParameterLimit, context.CancellationToken,
            lockRows ? (context.Dialect!.ChildSetLockTableHint, context.Dialect.UpdateLockClause) : default);

    // What a row is known by: its key, or in a table without one the values its children reference.
    private static IReadOnlyList<string> IdentityOf(IDbTable table, RetentionCascades cascades)
        => table.KeyColumns.Any()
            ? table.KeyColumns.Select(column => column.ColumnName).ToList()
            : ReferencedColumns(table, cascades).ToList();

    private static IReadOnlyCollection<string> ColumnsOf(RetentionCascades cascades, IDbTable table)
    {
        var columns = IdentityOf(table, cascades).Concat(ReferencedColumns(table, cascades));
        if (HistoryConfig.ResolveTenantScopeColumn(table) is { } scope && RetentionCascades.IsTracked(table))
            columns = columns.Append(scope);
        return columns.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> ReferencedColumns(IDbTable table, RetentionCascades cascades)
        => cascades.Of(table).SelectMany(link => link.ParentIds).Select(column => column.ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static object?[] ValuesOf(IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> columns)
        => columns.Select(column => row[column]).ToArray();
}

/// <summary>
/// The <c>ON DELETE CASCADE</c> keys to follow from a table whose rows a purge erases: those that lead, at any depth, to
/// a table with change history or undo records.
/// </summary>
internal sealed class RetentionCascades
{
    private static readonly RetentionCascades None = new(new Dictionary<IDbTable, List<TableLinkDto>>());

    // Every mutation of the table asks, and the model does not change after load (as HistoryConfig keeps its own).
    private static readonly ConditionalWeakTable<IDbTable, RetentionCascades> ByTable = new();

    private readonly IReadOnlyDictionary<IDbTable, List<TableLinkDto>> _links;

    private RetentionCascades(IReadOnlyDictionary<IDbTable, List<TableLinkDto>> links) => _links = links;

    public bool Any => _links.Count > 0;

    public static RetentionCascades From(IDbTable table) => ByTable.GetValue(table, Find);

    public IReadOnlyList<TableLinkDto> Of(IDbTable parent)
        => _links.TryGetValue(parent, out var links) ? links : Array.Empty<TableLinkDto>();

    /// <summary>
    /// Whether <paramref name="table"/> keeps values of its rows that an erasure must clear. Both stores name a row by
    /// its primary key, so a table without one has nothing there.
    /// </summary>
    public static bool IsTracked(IDbTable table)
    {
        if (!table.KeyColumns.Any())
            return false;
        try
        {
            return HistoryConfig.FromTable(table).RecordsHistory || DeferredConfig.FromTable(table).IsDeferrable;
        }
        // A hidden table's rules are not checked at load. The purge then meets the same fault and is refused.
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Whether a purge physically removes rows of <paramref name="table"/>; a <c>ttl</c> beside a soft delete does not.</summary>
    public static bool IsErasedFrom(IDbTable table)
    {
        try
        {
            var retention = RetentionConfig.FromTable(table);
            return retention.PurgesSoftDeleted
                || (retention.ExpiresLiveRows && string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.SoftDelete.Column)));
        }
        // Reported at load; such a table is not purged.
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary><paramref name="table"/> and every table that a delete in it reaches by cascade.</summary>
    public static IReadOnlyCollection<IDbTable> Reached(IDbTable table)
    {
        var reached = new HashSet<IDbTable> { table };
        var pending = new Queue<IDbTable>([table]);
        while (pending.TryDequeue(out var parent))
            foreach (var link in CascadesOf(parent))
                if (reached.Add(link.ChildTable))
                    pending.Enqueue(link.ChildTable);
        return reached;
    }

    private static RetentionCascades Find(IDbTable table)
    {
        if (!CascadesOf(table).Any() || !IsErasedFrom(table))
            return None;
        var links = Reached(table)
            .Select(parent => (Parent: parent, Links: CascadesOf(parent).Where(link => Reached(link.ChildTable).Any(IsTracked)).ToList()))
            .Where(entry => entry.Links.Count > 0)
            .ToDictionary(entry => entry.Parent, entry => entry.Links);
        return links.Count == 0 ? None : new RetentionCascades(links);
    }

    private static IEnumerable<TableLinkDto> CascadesOf(IDbTable table)
        => table is DbTable { DeleteCascades: var cascades } ? cascades : Array.Empty<TableLinkDto>();
}
