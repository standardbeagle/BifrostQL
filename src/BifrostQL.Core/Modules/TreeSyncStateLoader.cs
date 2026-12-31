using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Loads the existing database state for a submitted object tree so
/// <see cref="TreeSyncEngine"/> can reconcile it (insert new rows, update changed
/// rows, delete orphaned rows). The loaded shape mirrors the submitted tree:
/// scalar columns plus child collections keyed by the same multi-link key the
/// engine reads.
///
/// Only the child collections the client actually included are loaded — an
/// omitted collection is never fetched, so it is never diffed and never
/// orphan-deleted. Polymorphic child collections are filtered by both the id
/// column and the discriminator, so reconciling one parent's notes can never
/// touch another parent's (or another entity type's) rows.
///
/// Single-column primary keys only; composite-key roots return null (the engine
/// then treats the tree as a fresh insert).
/// </summary>
public sealed class TreeSyncStateLoader
{
    private readonly ISqlDialect _dialect;
    private readonly int _maxDepth;
    private readonly IDbModel _model;
    private readonly IDictionary<string, object?> _userContext;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// <paramref name="model"/> and <paramref name="userContext"/> are REQUIRED: they
    /// are what the loader needs to apply each table's read chain (row filter, column
    /// read guard, crypto projection) to its read.
    ///
    /// They used to be optional "so existing callers keep compiling", and the one
    /// production caller — <c>DbTableMutateResolver.SyncObject</c> — then constructed
    /// the loader without them, so NONE of the row security the loader implements ever
    /// ran outside its own tests: a caller could submit another tenant's primary key
    /// and have that tenant's row loaded and diffed. Making them required is what stops
    /// an unsecured loader from being constructible at all.
    /// </summary>
    public TreeSyncStateLoader(
        ISqlDialect dialect,
        IDbModel model,
        IDictionary<string, object?> userContext,
        IServiceProvider? services = null,
        int maxDepth = 3)
    {
        _dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _services = services;
        _maxDepth = maxDepth;
    }

    /// <summary>
    /// Returns the existing subtree for the submitted root, or null when the root
    /// has no primary key, the row does not exist, or the key is composite.
    ///
    /// Reads on <paramref name="conn"/> (open), which is the sync's write connection:
    /// <see cref="TreeSyncExecutor.SyncAsync"/> loads inside the transaction that applies
    /// the diff. Every read takes the dialect's update lock (SQL Server <c>UPDLOCK</c>,
    /// Postgres/MySQL <c>FOR UPDATE</c>), so the loaded rows stay as loaded until the
    /// transaction ends; a child-collection read takes <see cref="ISqlDialect.ChildSetLockTableHint"/>
    /// (SQL Server <c>UPDLOCK, HOLDLOCK</c>), so no new child joins a loaded set either.
    /// Outside a transaction the lock is released when the statement ends.
    /// </summary>
    public async Task<Dictionary<string, object?>?> LoadAsync(
        IDbTable table,
        Dictionary<string, object?> submitted,
        DbConnection conn,
        CancellationToken cancellationToken = default)
    {
        var keyCol = SingleKey(table);
        if (keyCol == null)
            return null;
        if (!TryGetValueCI(submitted, keyCol.ColumnName, out var pk) || pk == null)
            return null;

        var row = await LoadRowAsync(table, keyCol, pk, conn, cancellationToken);
        if (row == null)
            return null;

        await PopulateChildrenAsync(table, new[] { row }, ChildLinkKeys(submitted, table), conn, depth: 0, cancellationToken);
        return row;
    }

    // Loads one level of the tree for every row of `rows` (all of the same table): one query per
    // included link for the whole level, not one per parent row, then the next level the same way.
    private async Task PopulateChildrenAsync(
        IDbTable table,
        IReadOnlyList<Dictionary<string, object?>> rows,
        ISet<string> includedLinks,
        DbConnection conn,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth + 1 >= _maxDepth || rows.Count == 0)
            return;

        if (SingleKey(table) is not { } keyCol)
            return;

        foreach (var (linkKey, link) in table.MultiLinks)
        {
            if (!includedLinks.Contains(linkKey))
                continue;

            var childTable = link.ChildTable;
            // The children are read by one column of the link, the one that refers to the parent's key if
            // there is one, and must match on the others too. The key itself is not always part of it: a
            // foreign key may name another unique column, and rows found by the key would be another parent's.
            var pairs = TreeSyncEngine.LinkColumnPairs(link).ToList();
            if (pairs.Count == 0)
                continue;
            var by = pairs.FindIndex(p => string.Equals(p.Parent, keyCol.ColumnName, StringComparison.OrdinalIgnoreCase));
            var (fkColumn, referencedColumn) = pairs[Math.Max(by, 0)];
            pairs.RemoveAt(Math.Max(by, 0));
            var parents = new List<(Dictionary<string, object?> Row, object Pk)>(rows.Count);
            foreach (var row in rows)
                if (row.TryGetValue(referencedColumn, out var referenced) && referenced != null)
                    parents.Add((row, referenced));
            if (parents.Count == 0)
                continue;

            var childrenByParent = await LoadChildrenAsync(
                childTable, fkColumn, parents.Select(p => p.Pk).ToList(), link.TypePredicate, conn, cancellationToken);

            // Descend into every one of the child table's own collections (bounded
            // by maxDepth). Freshly loaded child rows carry no nested collections
            // yet, so the set of grand-links to fetch cannot be derived from the
            // rows — it must be the child table's full MultiLinks set. The engine
            // only DIFFS the grand-links present in the submitted subtree (an
            // omitted collection is skipped, never orphan-deleted), but it needs the
            // loaded grandchildren to (a) UPDATE an existing depth-2 row instead of
            // re-INSERTing it into a PK violation, and (b) cascade-delete a deleted
            // child's grandchildren. An empty grand-link set made the recursion a
            // no-op past depth 1, causing both bugs.
            var grandLinks = new HashSet<string>(childTable.MultiLinks.Keys, StringComparer.OrdinalIgnoreCase);
            var level = new List<Dictionary<string, object?>>();
            foreach (var (row, pk) in parents)
            {
                var children = ChildrenOf(childrenByParent, pk);
                if (pairs.Count > 0)
                    children = children.Where(child => pairs.All(p =>
                        child.TryGetValue(p.Child, out var held) && held != null
                        && row.TryGetValue(p.Parent, out var expected) && expected != null
                        && ParentKey.Of(held).Equals(ParentKey.Of(expected)))).ToList();
                row[linkKey] = children;
                level.AddRange(children);
            }
            await PopulateChildrenAsync(childTable, level, grandLinks, conn, depth + 1, cancellationToken);
        }
    }

    // The children placed under one parent key (ParentKey.TryGetGroup carries the text-vs-uuid retry).
    private static List<Dictionary<string, object?>> ChildrenOf(
        Dictionary<ParentKey, List<Dictionary<string, object?>>> childrenByParent, object pk)
        => ParentKey.TryGetGroup(childrenByParent, pk, out var found) ? found : new List<Dictionary<string, object?>>();

    private async Task<Dictionary<string, object?>?> LoadRowAsync(
        IDbTable table, ColumnDto keyCol, object pk, DbConnection conn, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(table,
            $"{_dialect.EscapeIdentifier(keyCol.ColumnName)} = {DbParameterBinder.ComparisonPlaceholder(_dialect, "@pk", keyCol.ParameterDataType, pk)}",
            new Dictionary<string, object?> { ["@pk"] = pk },
            conn, cancellationToken);
        return rows.Count > 0 ? rows[0] : null;
    }

    // The children that refer to each value in parentPks, grouped by it, in database order.
    private async Task<Dictionary<ParentKey, List<Dictionary<string, object?>>>> LoadChildrenAsync(
        IDbTable childTable, string fkColumn, IReadOnlyList<object> parentPks,
        LinkConstantPredicate? predicate, DbConnection conn, CancellationToken cancellationToken)
    {
        var grouped = new Dictionary<ParentKey, List<Dictionary<string, object?>>>();
        var fkDataType = childTable.ColumnLookup[fkColumn].ParameterDataType;
        for (var offset = 0; offset < parentPks.Count; offset += ParentKey.MaxKeysPerQuery)
        {
            var chunk = parentPks.Skip(offset).Take(ParentKey.MaxKeysPerQuery).ToList();
            var parameters = new Dictionary<string, object?>();
            var placeholders = new List<string>(chunk.Count);
            for (var i = 0; i < chunk.Count; i++)
            {
                var name = $"@fk{i}";
                parameters[name] = chunk[i];
                placeholders.Add(DbParameterBinder.ComparisonPlaceholder(_dialect, name, fkDataType, chunk[i]));
            }
            var where = $"{_dialect.EscapeIdentifier(fkColumn)} IN ({string.Join(", ", placeholders)})";
            if (predicate != null)
            {
                where += $" AND {_dialect.EscapeIdentifier(predicate.Column.ColumnName)} = {DbParameterBinder.ComparisonPlaceholder(_dialect, "@disc", predicate.Column.ParameterDataType, predicate.Value)}";
                parameters["@disc"] = predicate.Value;
            }

            var (rows, fkReadable) = await QueryAsync(childTable, where, parameters, conn, cancellationToken,
                groupColumn: fkColumn, tableHint: _dialect.ChildSetLockTableHint);
            foreach (var row in rows)
            {
                // The FK is read to group the rows. A caller who may not read it never sees
                // it in the diff either: it is dropped once the row is placed.
                row.TryGetValue(fkColumn, out var fk);
                if (!fkReadable)
                    row.Remove(fkColumn);
                if (fk is null)
                    continue;
                var key = ParentKey.Of(fk);
                if (!grouped.TryGetValue(key, out var list))
                    grouped[key] = list = new List<Dictionary<string, object?>>();
                list.Add(row);
            }
        }
        return grouped;
    }

    private async Task<List<Dictionary<string, object?>>> QueryAsync(
        IDbTable table, string whereClause, Dictionary<string, object?> parameters, DbConnection conn,
        CancellationToken cancellationToken)
        => (await QueryAsync(table, whereClause, parameters, conn, cancellationToken,
            groupColumn: null, tableHint: _dialect.UpdateLockTableHint)).Rows;

    // groupColumn is selected even when the caller may not read it (Readable reports which), so
    // the loader can place each child under its parent.
    private async Task<(List<Dictionary<string, object?>> Rows, bool GroupColumnReadable)> QueryAsync(
        IDbTable table, string whereClause, Dictionary<string, object?> parameters, DbConnection conn,
        CancellationToken cancellationToken, string? groupColumn, string tableHint)
    {
        // The whole read chain for this table, in one place. InternalDiff because the
        // loaded rows are consumed ONLY by TreeSyncEngine's diff and never returned to
        // the caller (DbTableMutateResolver.SyncObject returns just the root key) —
        // see ReadProjection.InternalDiff for why masking here would be actively
        // wrong: it would make every encrypted field compare unequal to the submitted
        // plaintext and be rewritten on every sync.
        var chain = await TableReadChain.ForAsync(
            _services, _model, table, _userContext, ReadProjection.InternalDiff,
            QueryType.Standard, table.GraphQlName, isNestedQuery: true);

        // Narrow the projection to the columns the caller may read. The loader used to
        // SELECT every column regardless of the column read guard.
        var columns = chain.ReadableColumns;
        if (columns.Count == 0)
            return (new List<Dictionary<string, object?>>(), false);

        var groupColumnReadable = groupColumn is not null
            && columns.Any(c => string.Equals(c.ColumnName, groupColumn, StringComparison.OrdinalIgnoreCase));
        var selected = columns.Select(c => c.ColumnName).ToList();
        if (groupColumn is not null && !groupColumnReadable)
            selected.Add(groupColumn);
        var columnSql = string.Join(", ", selected.Select(_dialect.EscapeIdentifier));
        var tableRef = _dialect.TableReference(table.TableSchema, table.DbName);

        // Apply this table's own tenant/soft-delete/policy filter to the read so
        // the diff never sees a row the caller couldn't otherwise read (and so a
        // caller can't use tree-sync to probe existence of another tenant's PK).
        var securityParams = new SqlParameterCollection();
        var securityWhere = GetSecurityFilterSql(chain, table, securityParams);
        var combinedWhere = string.IsNullOrEmpty(securityWhere)
            ? whereClause
            : $"{whereClause} AND ({securityWhere})";

        // The update lock holds every loaded row until the sync's transaction ends, so a
        // concurrent writer cannot change or delete a row between this diff and its writes.
        // A child read's hint (ChildSetLockTableHint) also holds back a new child of a synced
        // parent, so the set the diff saw is the set its writes commit against.
        var sql = $"SELECT {columnSql} FROM {tableRef}{tableHint} WHERE {combinedWhere}{_dialect.UpdateLockClause}";

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            BifrostQL.Core.Resolvers.DbParameterBinder.SetValue(p, value);
            cmd.Parameters.Add(p);
        }
        foreach (var securityParameter in securityParams.Parameters)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = securityParameter.Name;
            BifrostQL.Core.Resolvers.DbParameterBinder.SetValue(p, securityParameter.Value);
            cmd.Parameters.Add(p);
        }

        try
        {
            // Materialize THROUGH the chain, which is where the crypto projection
            // lives. A raw reader loop here is what left encrypted columns as stored
            // envelopes, so every submitted plaintext compared unequal to them and an
            // unchanged encrypted field was rewritten on every single sync.
            return (await chain.ReadRowsAsync(cmd, StringComparer.OrdinalIgnoreCase, cancellationToken), groupColumnReadable);
        }
        catch (Exception ex) when (ex is not BifrostExecutionError and not OperationCanceledException)
        {
            throw BifrostExecutionError.FromDatabaseException(ex);
        }
    }

    // Renders the combined tenant/soft-delete/policy filter for a table, or ""
    // when no transformer applies.
    private string GetSecurityFilterSql(
        TableReadChain chain, IDbTable table, SqlParameterCollection securityParams)
    {
        var securityFilter = chain.RowFilter;
        if (securityFilter == null)
            return "";

        // The predicate is spliced into an existing WHERE, so a relationship-shaped
        // filter (one that needs an INNER JOIN) cannot be honoured here; refuse it
        // rather than emit "AND (INNER JOIN ...)" and let the database reject it.
        var parts = securityFilter.RenderParts(_model, _dialect, securityParams, alias: table.DbName);
        if (parts.HasRelationship)
            throw new BifrostExecutionError(
                "Tree sync cannot apply a row-scope filter that requires a relationship join.");
        return parts.Where;
    }

    private static ColumnDto? SingleKey(IDbTable table)
    {
        var keys = table.KeyColumns.ToList();
        return keys.Count == 1 ? keys[0] : null;
    }

    // Multi-link keys present in the submitted node (the collections the client
    // chose to reconcile).
    private static HashSet<string> ChildLinkKeys(Dictionary<string, object?> submitted, IDbTable table)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var linkKey in table.MultiLinks.Keys)
        {
            if (TryGetValueCI(submitted, linkKey, out _))
                keys.Add(linkKey);
        }
        return keys;
    }

    private static bool TryGetValueCI(Dictionary<string, object?> dict, string key, out object? value)
    {
        if (dict.TryGetValue(key, out value))
            return true;
        foreach (var kvp in dict)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }
        value = null;
        return false;
    }
}
