using BifrostQL.Core.Auth;
using BifrostQL.Core.Utils;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The type of sync operation inferred from tree diffing.
/// </summary>
public enum TreeSyncOperationType
{
    Insert,
    Update,
    Delete
}

/// <summary>
/// A single mutation operation inferred by the tree sync engine.
/// Contains the target table, operation type, data to apply,
/// and any foreign key assignments that depend on parent insert results.
/// </summary>
public sealed class TreeSyncOperation
{
    /// <summary>
    /// The database table this operation targets.
    /// </summary>
    public required IDbTable Table { get; init; }

    /// <summary>
    /// The inferred operation type.
    /// </summary>
    public required TreeSyncOperationType OperationType { get; init; }

    /// <summary>Whether the operation was inferred while reconciling an existing tree.</summary>
    public bool Inferred { get; init; }

    /// <summary>
    /// The data dictionary for the operation. For inserts and updates, contains column values.
    /// For deletes, contains primary key values only.
    /// </summary>
    public required Dictionary<string, object?> Data { get; init; }

    /// <summary>
    /// Foreign key assignments that must be resolved after parent inserts.
    /// Key is the child FK column name, value is the parent table's GraphQL name
    /// whose inserted PK should be assigned to this column.
    /// </summary>
    public Dictionary<string, string> ForeignKeyAssignments { get; init; } = new();

    /// <summary>
    /// Columns copied from the parent instance's row (<see cref="ParentInstanceId"/>) once
    /// that row's own links are resolved. Key is the child column, value is the parent
    /// column: the columns of a composite link that are not the parent's single inserted key.
    /// </summary>
    public Dictionary<string, string> ParentColumnAssignments { get; init; } = new();

    /// <summary>
    /// Stable identity of THIS operation's inserted row. The executor records the
    /// produced PK under this id so a child can resolve its deferred FK to its own
    /// parent INSTANCE — not merely to the last-inserted row of the parent table.
    /// </summary>
    public string InstanceId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// When this insert defers its FK to a NEW parent (see
    /// <see cref="ForeignKeyAssignments"/>), the <see cref="InstanceId"/> of that
    /// specific parent operation. Null when there is no deferred parent (root, or a
    /// parent whose PK is already known and written directly into <see cref="Data"/>).
    /// Lets the executor disambiguate two sibling parents of the same table, each
    /// owning their own children, which a table-name-keyed lookup would collapse —
    /// silently attaching the first parent's children to the second parent's PK.
    /// </summary>
    public string? ParentInstanceId { get; init; }

    /// <summary>
    /// The depth level in the tree (0 = root).
    /// </summary>
    public required int Depth { get; init; }

    /// <summary>
    /// For an update or delete of a nested row: that the stored row hangs under the parent it is
    /// nested in (<see cref="TreeSyncEngine.UnderParent"/>). The executor puts it on the statement
    /// and refuses the whole tree when no such row is found. Null for the root, for an insert and
    /// for a delete the diff inferred from rows it read.
    /// </summary>
    internal TableFilter? UnderParent { get; init; }

    /// <summary>
    /// For an update or delete in a save: whether the tree inserts rows directly under this one.
    /// Inserts are written first, so the executor finds this row before them.
    /// </summary>
    internal bool HasNewRows { get; set; }
}

/// <summary>
/// Configuration options for tree sync behavior.
/// </summary>
public sealed class TreeSyncOptions
{
    /// <summary>
    /// Maximum nesting depth for tree traversal. Default is 3.
    /// A value of 1 means only the root entity (no children).
    /// </summary>
    public int MaxDepth { get; init; } = 3;

    /// <summary>
    /// When true, children present in the existing data but absent from the submitted
    /// tree are inferred as DELETE operations. Default is true.
    /// </summary>
    public bool DeleteOrphans { get; init; } = true;
}

/// <summary>
/// Compares a submitted nested object tree against existing database state
/// and infers the INSERT, UPDATE, and DELETE operations needed to synchronize them.
/// Operations are returned in dependency order: parents before children for inserts,
/// children before parents for deletes.
/// </summary>
public sealed class TreeSyncEngine
{
    private readonly TreeSyncOptions _options;

    public TreeSyncEngine(IDbModel model, TreeSyncOptions? options = null)
    {
        if (model == null) throw new ArgumentNullException(nameof(model));
        _options = options ?? new TreeSyncOptions();

        if (_options.MaxDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDepth must be at least 1.");
    }

    /// <summary>
    /// Computes the sync operations needed to make existing data match the submitted tree.
    /// </summary>
    /// <param name="table">The root table for the submitted tree.</param>
    /// <param name="submitted">The submitted nested object tree. Child collections are keyed by link name.</param>
    /// <param name="existing">
    /// The existing data for comparison. Same structure as submitted: scalar columns plus
    /// child collections keyed by link name. Null means the root record does not exist yet.
    /// </param>
    /// <returns>Ordered list of sync operations respecting FK dependencies.</returns>
    public IReadOnlyList<TreeSyncOperation> ComputeOperations(
        IDbTable table,
        Dictionary<string, object?> submitted,
        Dictionary<string, object?>? existing)
    {
        var operations = new List<TreeSyncOperation>();
        DiffNode(table, submitted, existing, depth: 0, parentLink: null, parentKnown: null, parentInstanceId: null, operations);
        return OrderOperations(operations);
    }

    private void DiffNode(
        IDbTable table,
        Dictionary<string, object?> submitted,
        Dictionary<string, object?>? existing,
        int depth,
        TableLinkDto? parentLink,
        IReadOnlyDictionary<string, object?>? parentKnown,
        string? parentInstanceId,
        List<TreeSyncOperation> operations)
    {
        // A submitted node past the depth bound is refused, as save refuses it: dropping it
        // would answer success for a write that never happened.
        if (depth >= _options.MaxDepth)
            throw new BifrostExecutionError(
                $"Sync tree exceeds the maximum depth of {_options.MaxDepth}.");

        var scalarData = ExtractScalarData(table, submitted);
        var hasPrimaryKey = HasPrimaryKeyValues(table, scalarData);

        // Instance id of THIS node's insert (null when this node is an update or is
        // skipped), handed to its children so their deferred FK resolves to this
        // specific parent instance rather than the last-inserted row of the table.
        string? thisInstanceId = null;

        if (existing != null && hasPrimaryKey)
        {
            var existingScalar = ExtractScalarData(table, existing);
            var changedData = FindChangedColumns(table, scalarData, existingScalar);

            if (changedData.Count > 0)
            {
                foreach (var keyCol in table.KeyColumns)
                {
                    if (scalarData.TryGetValue(keyCol.ColumnName, out var keyVal))
                        changedData[keyCol.ColumnName] = keyVal;
                }

                operations.Add(new TreeSyncOperation
                {
                    Table = table,
                    OperationType = TreeSyncOperationType.Update,
                    Data = changedData,
                    UnderParent = parentLink is null ? null : UnderParent(parentLink, parentKnown, parentInstanceId),
                    Depth = depth,
                });
            }
        }
        else if (parentLink != null && NamesStoredRow(table, scalarData, parentLink, parentKnown))
        {
            // Named by a key that no row under this parent has: not a new row. The executor refuses it.
            operations.Add(new TreeSyncOperation
            {
                Table = table,
                OperationType = TreeSyncOperationType.Update,
                Data = scalarData,
                UnderParent = Nowhere,
                Depth = depth,
            });
            return;
        }
        else
        {
            thisInstanceId = AddInsertOperation(table, scalarData, parentLink, parentKnown, parentInstanceId, depth, operations);
        }

        // The values to hand down to children: an inserted parent's row as built (a generated
        // key is not known yet, so children defer to it), an existing parent's submitted and
        // stored values.
        var thisKnown = thisInstanceId != null
            ? KnownValues(operations[^1].Data, null)
            : KnownValues(scalarData, existing != null ? ExtractScalarData(table, existing) : null);

        DiffChildren(table, submitted, existing, depth, thisKnown, thisInstanceId, operations);
    }

    /// <summary>
    /// Whether a submitted child the stored tree lacks still names a stored row, by a key a new row
    /// cannot bring: one the database generates, or one that spells another parent than the child
    /// is nested in. Any other full key is the caller's own choice for a new row.
    /// </summary>
    private static bool NamesStoredRow(
        IDbTable table, Dictionary<string, object?> scalarData, TableLinkDto parentLink,
        IReadOnlyDictionary<string, object?>? parentKnown)
        => HasPrimaryKeyValues(table, scalarData)
           && (table.KeyColumns.Any(k => k.IsIdentity)
               || LinkColumnPairs(parentLink).Any(pair =>
                   IsKeyColumn(table, pair.Child)
                   && parentKnown != null && parentKnown.TryGetValue(pair.Parent, out var parentValue)
                   && !ValuesEqual(scalarData[pair.Child], parentValue)));

    private static bool IsKeyColumn(IDbTable table, string columnName)
        => table.KeyColumns.Any(k => string.Equals(k.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The condition that a stored child hangs under the existing parent it is nested in: every column
    /// of the link holds the parent's value, and a polymorphic link its discriminator. A parent column
    /// outside the parent's key is read from the stored parent, never from what the caller sent for it.
    /// No stored row hangs under a parent this tree inserts (<paramref name="parentInstanceId"/>).
    /// </summary>
    internal static TableFilter UnderParent(
        TableLinkDto link, IReadOnlyDictionary<string, object?>? parentKnown, string? parentInstanceId)
    {
        var (child, parent) = (link.ChildTable, link.ParentTable);
        if (parentInstanceId != null || parentKnown == null || parent.KeyColumns.Any(k => !parentKnown.ContainsKey(k.ColumnName)))
            return Nowhere;

        var conditions = LinkColumnPairs(link)
            .Select(pair => IsKeyColumn(parent, pair.Parent)
                ? TableFilterFactory.Equals(child, pair.Child, parentKnown[pair.Parent])
                : HoldsStoredValue(child, pair.Child, parent, pair.Parent, parentKnown))
            .ToList();
        if (conditions.Count == 0)
            return Nowhere;
        if (link.TypePredicate is { } predicate)
            conditions.Add(TableFilterFactory.Equals(child, predicate.Column.ColumnName, predicate.Value));
        return conditions.Aggregate(TableFilter.CombineAnd);
    }

    /// <summary>The condition no stored row meets.</summary>
    private static readonly TableFilter Nowhere = TableFilter.MutationPredicate(
        (_, _) => new ParameterizedSql("1 = 0", Array.Empty<SqlParameterInfo>()));

    // child column = the value the stored parent row holds, for a link to a unique column that is not the key.
    private static TableFilter HoldsStoredValue(
        IDbTable child, string childColumn, IDbTable parent, string parentColumn, IReadOnlyDictionary<string, object?> parentKnown)
        => TableFilter.MutationPredicate((dialect, parameters) =>
        {
            var before = parameters.Parameters.Count;
            var key = parent.KeyColumns.Select(column =>
            {
                var value = parentKnown[column.ColumnName];
                var name = parameters.AddParameter(value).Name;
                return $"p.{dialect.EscapeIdentifier(column.ColumnName)} = " +
                       DbParameterBinder.ComparisonPlaceholder(dialect, name, column.ParameterDataType, value);
            }).ToList();
            var sql = $"{dialect.EscapeIdentifier(childColumn)} = (SELECT p.{dialect.EscapeIdentifier(parentColumn)} " +
                      $"FROM {dialect.TableReference(parent.TableSchema, parent.DbName)} p WHERE {string.Join(" AND ", key)})";
            return new ParameterizedSql(sql, parameters.Parameters.Skip(before).ToList());
        });

    internal static string AddInsertOperation(
        IDbTable table,
        Dictionary<string, object?> scalarData,
        TableLinkDto? parentLink,
        IReadOnlyDictionary<string, object?>? parentKnown,
        string? parentInstanceId,
        int depth,
        List<TreeSyncOperation> operations)
    {
        var data = new Dictionary<string, object?>(scalarData, StringComparer.OrdinalIgnoreCase);
        var fkAssignments = new Dictionary<string, string>();
        var parentColumnAssignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? deferredParentInstanceId = null;
        if (parentLink != null)
        {
            var parentGraphQlName = parentLink.ParentTable.GraphQlName;
            var parentKeys = parentLink.ParentTable.KeyColumns.ToList();
            // The child's columns come from the link the child is nested under, every column
            // of it: a child table with two links to one parent (follows_by_follower and
            // follows_by_followee) takes the column of THIS link, and a composite link
            // ((repo_id, child_sha) -> commits) wires each column from its parent column.
            foreach (var (childColumn, parentColumn) in LinkColumnPairs(parentLink))
            {
                // An existing parent's value is written now. Under a parent this tree inserts,
                // every column waits for that parent's write, a key the caller gave it included:
                // the insert may be diverted to an approval queue, and then this row must not be
                // written (TreeSyncExecutor.ResolveForeignKeys). A value the parent's row holds
                // is read off that instance's row once its own links are resolved; a generated
                // single key is the one its insert returned. A value the caller wrote into a
                // waiting column is dropped: the nesting says which parent the row has.
                var isKnown = parentKnown != null && parentKnown.TryGetValue(parentColumn, out var value) && value != null;
                if (isKnown && parentInstanceId == null)
                    data[childColumn] = parentKnown![parentColumn];
                else if (isKnown)
                {
                    data.Remove(childColumn);
                    parentColumnAssignments[childColumn] = parentColumn;
                    deferredParentInstanceId = parentInstanceId;
                }
                else if (parentKeys.Count == 1
                         && string.Equals(parentKeys[0].ColumnName, parentColumn, StringComparison.OrdinalIgnoreCase))
                {
                    data.Remove(childColumn);
                    fkAssignments[childColumn] = parentGraphQlName;
                    deferredParentInstanceId = parentInstanceId;
                }
                else if (parentInstanceId != null)
                {
                    data.Remove(childColumn);
                    parentColumnAssignments[childColumn] = parentColumn;
                    deferredParentInstanceId = parentInstanceId;
                }
            }

            // Polymorphic link: stamp the discriminator constant (e.g.
            // entity_type = 'company') so the child row resolves back through
            // the same polymorphic collection it was inserted under.
            if (parentLink.TypePredicate is { } predicate)
                data[predicate.Column.ColumnName] = predicate.Value;
        }

        // The tree inputs take a database-managed token (SQL Server rowversion) for a row that
        // exists; a new row gets its own from the database, which refuses a sent one.
        if (table.GetMetadataValue(MetadataKeys.Concurrency.Token)?.Trim() is { } token
            && table.ColumnLookup.TryGetValue(token, out var tokenColumn) && tokenColumn.IsComputed)
            data.Remove(tokenColumn.ColumnName);

        var op = new TreeSyncOperation
        {
            Table = table,
            OperationType = TreeSyncOperationType.Insert,
            Data = data,
            ForeignKeyAssignments = fkAssignments,
            ParentColumnAssignments = parentColumnAssignments,
            ParentInstanceId = deferredParentInstanceId,
            Depth = depth,
        };
        operations.Add(op);
        return op.InstanceId;
    }

    private void DiffChildren(
        IDbTable table,
        Dictionary<string, object?> submitted,
        Dictionary<string, object?>? existing,
        int depth,
        IReadOnlyDictionary<string, object?>? known,
        string? knownInstanceId,
        List<TreeSyncOperation> operations)
    {
        foreach (var multiLink in table.MultiLinks)
        {
            var linkName = multiLink.Key;
            var link = multiLink.Value;
            var childTable = link.ChildTable;

            var submittedChildren = ExtractChildList(submitted, linkName);
            var existingChildren = existing != null ? ExtractChildList(existing, linkName) : new List<Dictionary<string, object?>>();

            if (submittedChildren == null)
                continue;

            var existingByKey = IndexByPrimaryKey(childTable, existingChildren);

            foreach (var submittedChild in submittedChildren)
            {
                var childKey = GetPrimaryKeyValue(childTable, ExtractScalarData(childTable, submittedChild));
                Dictionary<string, object?>? matchingExisting = null;

                if (childKey != null && existingByKey.TryGetValue(childKey, out matchingExisting))
                {
                    existingByKey.Remove(childKey);
                }

                DiffNode(childTable, submittedChild, matchingExisting, depth + 1, link, known, knownInstanceId, operations);
            }

            if (_options.DeleteOrphans)
            {
                foreach (var orphan in existingByKey.Values)
                {
                    DeleteNodeAndChildren(childTable, orphan, depth + 1, operations);
                }
            }
        }
    }

    private void DeleteNodeAndChildren(
        IDbTable table,
        Dictionary<string, object?> existing,
        int depth,
        List<TreeSyncOperation> operations)
    {
        if (depth >= _options.MaxDepth)
            return;

        foreach (var multiLink in table.MultiLinks)
        {
            var childTable = multiLink.Value.ChildTable;
            var existingChildren = ExtractChildList(existing, multiLink.Key);
            if (existingChildren == null)
                continue;

            foreach (var child in existingChildren)
            {
                DeleteNodeAndChildren(childTable, child, depth + 1, operations);
            }
        }

        var keyData = new Dictionary<string, object?>();
        foreach (var keyCol in table.KeyColumns)
        {
            if (existing.TryGetValue(keyCol.ColumnName, out var keyVal))
                keyData[keyCol.ColumnName] = keyVal;
        }

        if (keyData.Count > 0)
        {
            operations.Add(new TreeSyncOperation
            {
                Table = table,
                OperationType = TreeSyncOperationType.Delete,
                Inferred = true,
                Data = keyData,
                Depth = depth,
            });
        }
    }

    // Internal (not private): SaveTreeBuilder walks explicit-op trees with the SAME
    // extraction/FK/ordering machinery, so the two graph writers cannot drift.
    internal static Dictionary<string, object?> ExtractScalarData(
        IDbTable table,
        Dictionary<string, object?> data)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in data)
        {
            // Submitted input is keyed by GraphQL field name; existing DB rows are
            // keyed by column name. Resolve either to the DB column name so the
            // rest of the engine (which works in DB-name space) sees the field —
            // a ColumnLookup-only filter silently dropped sanitized/prefixed
            // columns whose GraphQL name differs. Non-column keys (child links)
            // match neither lookup and are skipped, as before.
            if (table.GraphQlLookup.TryGetValue(kvp.Key, out var byGraphQl))
                result[byGraphQl.DbName] = kvp.Value;
            else if (table.ColumnLookup.ContainsKey(kvp.Key))
                result[kvp.Key] = kvp.Value;
        }
        return result;
    }

    internal static bool HasPrimaryKeyValues(IDbTable table, Dictionary<string, object?> data)
    {
        var keyColumns = table.KeyColumns.ToList();
        if (keyColumns.Count == 0)
            return false;

        return keyColumns.All(k =>
            data.TryGetValue(k.ColumnName, out var val) && val != null);
    }

    /// <summary>
    /// The submitted non-key columns that differ from the stored row. A submitted concurrency token goes
    /// with any of them although it does not differ: it says which version the caller read, and the write
    /// is refused without it. Alone it is a change only when it is not the stored one, so that a
    /// stale token is answered as a conflict and a current one writes nothing.
    /// </summary>
    private static Dictionary<string, object?> FindChangedColumns(
        IDbTable table,
        Dictionary<string, object?> submitted,
        Dictionary<string, object?> existing)
    {
        var token = table.GetMetadataValue(MetadataKeys.Concurrency.Token)?.Trim();
        var changed = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in submitted)
        {
            if (table.KeyColumns.Any(k =>
                    string.Equals(k.ColumnName, kvp.Key, StringComparison.OrdinalIgnoreCase)))
                continue;

            existing.TryGetValue(kvp.Key, out var existingVal);
            var isToken = string.Equals(kvp.Key, token, StringComparison.OrdinalIgnoreCase);
            if (!(isToken ? SameVersion(kvp.Value, existingVal) : ValuesEqual(kvp.Value, existingVal)))
                changed[kvp.Key] = kvp.Value;
        }
        if (changed.Count > 0 && token != null && submitted.TryGetValue(token, out var version))
            changed[token] = version;
        return changed;
    }

    /// <summary>
    /// Whether a submitted concurrency token is the stored one: <see cref="ValuesEqual"/>, and also a
    /// binary row version sent as the base64 text, or a date-time sent as the ISO text, that a read answers with.
    /// </summary>
    private static bool SameVersion(object? submitted, object? existing)
    {
        if (ValuesEqual(submitted, existing))
            return true;
        if (existing is byte[] stored)
            return submitted is byte[] sent
                ? sent.AsSpan().SequenceEqual(stored)
                : submitted is string text && text == Convert.ToBase64String(stored);
        return IsTime(submitted) && IsTime(existing)
            && DeferredTimestamp.ReadUtc(submitted!) == DeferredTimestamp.ReadUtc(existing!);

        static bool IsTime(object? value) => value is DateTime or DateTimeOffset
            || (value is string text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out _));
    }

    /// <summary>
    /// Type-tolerant equality for change detection. Submitted values arrive
    /// GraphQL-typed (int/string) while loaded DB values are provider-typed
    /// (long/decimal/DateTime), so a plain <see cref="object.Equals(object?,object?)"/>
    /// reports an unchanged row as changed and churns audit stamps on every sync.
    /// Numeric CLR types are compared by decimal value; everything else falls back
    /// to an invariant-culture string comparison.
    /// </summary>
    private static bool ValuesEqual(object? submitted, object? existing)
    {
        if (submitted == null && existing == null)
            return true;
        if (submitted == null || existing == null)
            return false;
        if (Equals(submitted, existing))
            return true;

        if (TryToDecimal(submitted, out var a) && TryToDecimal(existing, out var b))
            return a == b;

        return string.Equals(
            Convert.ToString(submitted, CultureInfo.InvariantCulture),
            Convert.ToString(existing, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool TryToDecimal(object value, out decimal result)
    {
        switch (value)
        {
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal or float or double:
                try { result = DecimalConvert.ToDecimal(value); return true; }
                catch { result = 0m; return false; }
            default:
                result = 0m;
                return false;
        }
    }

    // (child column, parent column) for each column of the link. A link whose column lists
    // disagree in length falls back to its first columns (a polymorphic link has one each).
    internal static IEnumerable<(string Child, string Parent)> LinkColumnPairs(TableLinkDto link)
    {
        var childIds = link.ChildIds;
        var parentIds = link.ParentIds;
        if (childIds.Count > 0 && childIds.Count == parentIds.Count)
        {
            for (var i = 0; i < childIds.Count; i++)
                yield return (childIds[i].ColumnName, parentIds[i].ColumnName);
        }
        else if (link.ChildId != null && link.ParentId != null)
            yield return (link.ChildId.ColumnName, link.ParentId.ColumnName);
    }

    /// <summary>
    /// The column values a parent hands its children at build time: the first dictionary's
    /// non-null values, then the second's for columns the first lacks.
    /// </summary>
    internal static Dictionary<string, object?> KnownValues(
        IReadOnlyDictionary<string, object?> primary, IReadOnlyDictionary<string, object?>? fallback)
    {
        var known = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (fallback != null)
            foreach (var (column, value) in fallback)
                if (value != null)
                    known[column] = value;
        foreach (var (column, value) in primary)
            if (value != null)
                known[column] = value;
        return known;
    }

    internal static List<Dictionary<string, object?>>? ExtractChildList(
        Dictionary<string, object?> data,
        string linkName)
    {
        if (!data.TryGetValue(linkName, out var childObj))
            return null;

        if (childObj is List<Dictionary<string, object?>> typed)
            return typed;

        if (childObj is IEnumerable<object> enumerable)
        {
            return enumerable
                .OfType<Dictionary<string, object?>>()
                .ToList();
        }

        return null;
    }

    private static string? GetPrimaryKeyValue(
        IDbTable table,
        Dictionary<string, object?> data)
    {
        var keyColumns = table.KeyColumns.ToList();
        if (keyColumns.Count == 0)
            return null;

        var parts = new List<string>();
        foreach (var keyCol in keyColumns)
        {
            if (!data.TryGetValue(keyCol.ColumnName, out var val) || val == null)
                return null;
            parts.Add(val.ToString()!);
        }
        return string.Join("|", parts);
    }

    private static Dictionary<string, Dictionary<string, object?>> IndexByPrimaryKey(
        IDbTable table,
        List<Dictionary<string, object?>>? items)
    {
        var index = new Dictionary<string, Dictionary<string, object?>>();
        if (items == null)
            return index;

        foreach (var item in items)
        {
            var key = GetPrimaryKeyValue(table, item);
            if (key != null)
                index[key] = item;
        }
        return index;
    }

    internal static IReadOnlyList<TreeSyncOperation> OrderOperations(
        List<TreeSyncOperation> operations)
    {
        var inserts = operations
            .Where(op => op.OperationType == TreeSyncOperationType.Insert)
            .GroupBy(op => op.Depth)
            .OrderBy(level => level.Key)
            .SelectMany(MembershipFirst)
            .ToList();

        var updates = operations
            .Where(op => op.OperationType == TreeSyncOperationType.Update)
            .OrderBy(op => op.Depth)
            .ToList();

        var deletes = operations
            .Where(op => op.OperationType == TreeSyncOperationType.Delete)
            .OrderByDescending(op => op.Depth)
            .ToList();

        var ordered = new List<TreeSyncOperation>(operations.Count);
        ordered.AddRange(inserts);
        ordered.AddRange(updates);
        ordered.AddRange(deletes);
        return ordered;
    }

    /// <summary>
    /// The inserts of one depth, with the rows a <c>policy-write-scope</c> reads as membership
    /// before the rows it judges: a save that creates a project, its manager row and its fees
    /// writes the manager row first, whichever order the tables are in.
    ///
    /// <para>The tables are sorted topologically, ties in their original order. A foreign key
    /// between two of them holds; a write-scope read that is part of a cycle (two scopes
    /// that read each other, or a scope against a foreign key) is ignored, as the write may be
    /// admitted without it. With no read left to honour, the order is exactly the one given.</para>
    /// </summary>
    private static IEnumerable<TreeSyncOperation> MembershipFirst(IEnumerable<TreeSyncOperation> level)
    {
        var inserts = level.ToList();
        var tables = inserts.Select(op => op.Table).Distinct().ToList();
        if (tables.Count < 2 || !tables.Any(WriteScope.AppliesTo))
            return inserts;

        // For each table, the tables to write before it.
        var count = tables.Count;
        var foreignKeys = Edges((table, other) => table.SingleLinks.Values.Any(link =>
            link.RelationshipKind == TableLinkRelationshipKind.ForeignKey && IsSameTable(link.ParentTable, other)));
        var reads = Edges(WriteScope.ReadsMembershipFrom);
        var all = Enumerable.Range(0, count).Select(i => foreignKeys[i].Union(reads[i]).ToHashSet()).ToArray();
        // Table i reading j closes a cycle when j itself waits, directly or not, for i.
        var honoured = Enumerable.Range(0, count).Select(i => reads[i].Where(j => !Waits(all, j, i)).ToList()).ToArray();
        if (honoured.All(edges => edges.Count == 0))
            return inserts;
        // No order satisfies foreign keys that form a cycle of their own; those tables tie.
        for (var i = 0; i < count; i++)
            honoured[i].AddRange(foreignKeys[i].Where(j => !Waits(foreignKeys, j, i)));

        var order = new List<int>(count);
        while (order.Count < count)
            order.Add(Enumerable.Range(0, count).First(i => !order.Contains(i) && honoured[i].All(order.Contains)));
        // A level no scope reorders keeps its rows interleaved as submitted.
        return order.SequenceEqual(Enumerable.Range(0, count))
            ? inserts
            : inserts.OrderBy(op => order.IndexOf(tables.IndexOf(op.Table)));

        HashSet<int>[] Edges(Func<IDbTable, IDbTable, bool> dependsOn)
            => Enumerable.Range(0, count)
                .Select(i => Enumerable.Range(0, count).Where(j => i != j && dependsOn(tables[i], tables[j])).ToHashSet())
                .ToArray();

        static bool Waits(HashSet<int>[] edges, int from, int target)
        {
            var seen = new HashSet<int> { from };
            var pending = new Queue<int>(seen);
            while (pending.TryDequeue(out var next))
            {
                if (next == target)
                    return true;
                foreach (var before in edges[next])
                    if (seen.Add(before))
                        pending.Enqueue(before);
            }
            return false;
        }

        static bool IsSameTable(IDbTable a, IDbTable b)
            => string.Equals(a.DbName, b.DbName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(a.TableSchema, b.TableSchema, StringComparison.OrdinalIgnoreCase);
    }
}
