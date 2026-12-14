using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// <c>parent-lock</c>: before a write touches any row of a child table, lock every parent row the
/// whole write affects, in one order. Two writers of one document's lines then meet on the
/// document, the first holds it and the second waits there, instead of each locking a line the
/// other needs next (a line's trigger that updates the document is the usual second lock).
///
/// <para>Called once at the start of the write's transaction, with every write it is about to make:
/// the single-row pipeline (one write), a <c>_batch</c> (all its actions) and a <c>save</c> or
/// <c>sync</c> tree (all its nodes). A server operation's writes each lock theirs as they run; the
/// operation's code decides their order. The order is by parent table (schema, then name), then by
/// key value: numbers by value, anything else by its invariant text, ignoring case. Every writer
/// through BifrostQL uses the same order, so none waits on a parent while holding a later one.</para>
///
/// <para>A child's parents are its link column's value in the input (an insert, or an update that
/// moves the row), and, for an update or delete, the value stored in the row, read without a lock.
/// A child whose link the save fills from a parent it inserts has no parent to lock: no other
/// writer can see that parent yet. A value that cannot be read as the parent column's type is
/// skipped; the write itself refuses it.</para>
/// </summary>
internal static class ParentLock
{
    /// <summary>One <c>parent-lock</c> column, resolved against the model's links.</summary>
    internal sealed record Link(ColumnDto ChildColumn, IDbTable ParentTable, ColumnDto ParentColumn);

    /// <summary>A write the transaction is about to make: its table, verb and input.</summary>
    internal readonly record struct PlannedWrite(IDbTable Table, MutationType Type, IReadOnlyDictionary<string, object?> Data);

    /// <summary>Whether <paramref name="table"/> declares a <c>parent-lock</c>.</summary>
    public static bool AppliesTo(IDbTable table)
        => !string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Concurrency.ParentLock));

    /// <summary>
    /// The table's <c>parent-lock</c> columns and the parent each one links to. The one parser:
    /// model load and the write path both call it. Throws <see cref="InvalidOperationException"/>
    /// naming the column for a column the table does not have, one that is not a single-column
    /// link to another table, or a column listed twice.
    /// </summary>
    public static IReadOnlyList<Link> Resolve(IDbTable table)
    {
        var raw = table.GetMetadataValue(MetadataKeys.Concurrency.ParentLock);
        var names = PolicyConfigCollector.SplitList(raw).ToList();
        if (names.Count == 0)
            throw new InvalidOperationException("parent-lock must name at least one foreign-key column.");

        var links = new List<Link>();
        foreach (var name in names)
        {
            if (!table.ColumnLookup.TryGetValue(name, out var column))
                throw new InvalidOperationException($"parent-lock column '{name}' does not exist.");
            if (links.Any(l => string.Equals(l.ChildColumn.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"parent-lock column '{name}' is listed twice.");
            var link = table.SingleLinks.Values
                .Where(l => !l.IsComposite
                            && string.Equals(l.ChildId.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase)
                            && !ReferenceEquals(l.ParentTable, table))
                .OrderBy(l => l.RelationshipKind == TableLinkRelationshipKind.ForeignKey ? 0 : 1)
                .FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"parent-lock column '{name}' is not a single-column foreign key to another table.");
            links.Add(new Link(column, link.ParentTable, link.ParentId));
        }
        return links;
    }

    /// <summary>
    /// Locks every parent row <paramref name="writes"/> affect, in the stable order, on the write's
    /// connection and transaction. A no-op when no write's table declares <c>parent-lock</c>, and on
    /// a dialect with no row lock (SQLite).
    /// </summary>
    public static async Task LockAsync(
        IEnumerable<PlannedWrite> writes,
        IDbModel? model,
        DbConnection connection,
        DbTransaction? transaction,
        ISqlDialect dialect,
        CancellationToken cancellationToken)
    {
        if (dialect.UpdateLockClause.Length == 0 && dialect.UpdateLockTableHint.Length == 0)
            return;

        var parents = new Dictionary<(IDbTable Table, string Column), Dictionary<string, object>>();
        foreach (var write in writes)
        {
            if (!AppliesTo(write.Table))
                continue;
            var links = Resolve(write.Table);
            var data = DbParameterBinder.ToDbColumnKeys(write.Table, write.Data);
            foreach (var link in links)
                if (data.TryGetValue(link.ChildColumn.ColumnName, out var value))
                    Add(parents, model, link, value);

            if (write.Type == MutationType.Insert)
                continue;
            var (key, _) = MutationArgumentBinder.SplitKeyAndSet(write.Table, data);
            var keyColumns = write.Table.KeyColumns.ToList();
            if (keyColumns.Count == 0 || !keyColumns.All(c => key.ContainsKey(c.ColumnName)))
                continue;
            // The row's stored parents, read without a lock: under READ COMMITTED (and MVCC) this
            // waits on nothing this write holds, because it holds nothing yet.
            var stored = await MutationCommandExecutor.LoadRowByKey(
                connection, transaction, dialect, write.Table,
                links.Select(l => l.ChildColumn.ColumnName).ToList(), key, forUpdate: false, cancellationToken);
            if (stored is null)
                continue;
            foreach (var link in links)
                if (stored.TryGetValue(link.ChildColumn.ColumnName, out var value))
                    Add(parents, model, link, value);
        }

        foreach (var ((table, column), values) in parents
                     .OrderBy(p => p.Key.Table.TableSchema, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Key.Table.DbName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Key.Column, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var value in values.Values.OrderBy(v => v, KeyOrder.Instance))
            {
                var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [column] = value };
                // A missing parent locks nothing; the write's own foreign key answers for it.
                await MutationCommandExecutor.LoadRowByKey(
                    connection, transaction, dialect, table, new[] { column }, key, forUpdate: true, cancellationToken);
            }
        }
    }

    private static void Add(
        Dictionary<(IDbTable Table, string Column), Dictionary<string, object>> parents,
        IDbModel? model, Link link, object? value)
    {
        if (value is null or DBNull)
            return;
        object typed;
        try
        {
            typed = model is null ? value : ContextValueCoercer.Coerce(model.TypeMapper, link.ParentTable, link.ParentColumn.ColumnName, value);
        }
        catch (BifrostExecutionError)
        {
            return;
        }
        var slot = (link.ParentTable, link.ParentColumn.ColumnName);
        if (!parents.TryGetValue(slot, out var values))
            parents[slot] = values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        values.TryAdd(Text(typed), typed);
    }

    private static string Text(object value)
        => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Numbers by value; anything else by its invariant text, ignoring case.</summary>
    private sealed class KeyOrder : IComparer<object>
    {
        public static readonly KeyOrder Instance = new();

        public int Compare(object? x, object? y)
        {
            var left = Text(x!);
            var right = Text(y!);
            if (decimal.TryParse(left, NumberStyles.Number, CultureInfo.InvariantCulture, out var a)
                && decimal.TryParse(right, NumberStyles.Number, CultureInfo.InvariantCulture, out var b))
                return a.CompareTo(b);
            return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }
    }
}
