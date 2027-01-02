using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Service that applies filter transformers to queries.
/// </summary>
public interface IQueryTransformerService
{
    /// <summary>
    /// Loads what <see cref="ApplyTransformers"/> needs from I/O before it runs
    /// synchronously: the blind-index keys of the model's searchable encrypted columns.
    /// Await it on the request's async path before every <see cref="ApplyTransformers"/>.
    /// </summary>
    ValueTask PrepareAsync(IDbModel model, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>
    /// Applies all registered filter transformers to a query and its nested queries.
    /// </summary>
    void ApplyTransformers(
        GqlObjectQuery query,
        IDbModel model,
        IDictionary<string, object?> userContext);

    /// <summary>
    /// This service narrowed to <paramref name="profile"/>'s module set
    /// (<see cref="BifrostProfileRegistry.FilterBy(IFilterTransformers, BifrostProfile)"/>).
    /// An implementation with no profile-toggleable modules returns itself.
    /// </summary>
    IQueryTransformerService ForProfile(BifrostProfile profile) => this;

    /// <summary>
    /// The transformers this service applies, already narrowed to its profile: a read that
    /// projects another table's values (the change history) asks their column guards about that
    /// table. Null for a host's own implementation, which cannot see this member: the caller then
    /// asks the registered transformers.
    /// </summary>
    internal IFilterTransformers? FilterTransformers => null;

    /// <summary>
    /// This service for one read that holds <see cref="Auth.CallerRuleExemption"/>. A host's own
    /// implementation returns itself, so there the read stays judged by every rule.
    /// </summary>
    internal IQueryTransformerService WithoutCallerRules() => this;
}

public sealed class QueryTransformerService : IQueryTransformerService
{
    private readonly IFilterTransformers _filterTransformers;

    // Optional (fail-closed) key manager for the blind-index equality rewrite. A
    // singleton, resolved by DI when field-level encryption is configured; null when it
    // is not, in which case an equality on an encrypted+blind-indexed column is rejected
    // rather than executed as a raw predicate. Same optional-DI shape as the write path.
    private readonly EnvelopeKeyManager? _keyManager;

    public QueryTransformerService(IFilterTransformers filterTransformers, EnvelopeKeyManager? keyManager = null)
    {
        _filterTransformers = filterTransformers;
        _keyManager = keyManager;
    }

    IFilterTransformers? IQueryTransformerService.FilterTransformers => _filterTransformers;

    public IQueryTransformerService ForProfile(BifrostProfile profile)
        => new QueryTransformerService(BifrostProfileRegistry.FilterBy(_filterTransformers, profile), _keyManager);

    IQueryTransformerService IQueryTransformerService.WithoutCallerRules()
        => new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = _filterTransformers.Where(t => !Auth.CallerRuleExemption.Lifts(t)).ToList(),
            HasCaller = false,
        }, _keyManager);

    /// <summary>
    /// Loads the original (version 1) DEK of every key-ref a blind-indexed column names, so
    /// the synchronous equality rewrite derives search tokens from the cache. Version 1 never
    /// changes once persisted, so after the first request this is a cache hit per key-ref.
    /// </summary>
    public async ValueTask PrepareAsync(IDbModel model, CancellationToken cancellationToken = default)
    {
        if (_keyManager is null)
            return;
        foreach (var keyRef in BlindIndexedKeyRefs(model))
        {
            // The model may name keys this query does not need. A failed one was logged, and is
            // refused by GetCachedBlindIndexKey if a predicate does need it.
            try { await _keyManager.GetDataKeyAsync(keyRef, cancellationToken); }
            catch (BifrostExecutionError) { }
        }
    }

    private static IEnumerable<string> BlindIndexedKeyRefs(IDbModel model)
        => model.Tables
            .SelectMany(table => table.Columns)
            .Where(column => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt))
                && !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex)))
            .Select(column => column.GetMetadataValue(MetadataKeys.Crypto.KeyRef))
            .Where(keyRef => !string.IsNullOrWhiteSpace(keyRef))
            .Select(keyRef => keyRef!)
            .Distinct(StringComparer.Ordinal);

    public void ApplyTransformers(
        GqlObjectQuery query,
        IDbModel model,
        IDictionary<string, object?> userContext)
    {
        ApplyTransformersRecursive(query, model, userContext, isNested: false);
    }

    private void ApplyTransformersRecursive(
        GqlObjectQuery query,
        IDbModel model,
        IDictionary<string, object?> userContext,
        bool isNested)
    {
        // Scope this node's module query arguments (e.g. _includeDeleted) into the
        // user context under table-scoped keys before computing its filter, so a
        // module filter transformer honors arguments supplied on this very node —
        // nested join fields included, not just the root. The root field's args
        // are also captured here (idempotent with the field-context capture).
        //
        // The scope is table-keyed but the user context is shared across the whole
        // request, so a sibling field over the SAME table would otherwise inherit
        // this node's args (e.g. one field's _includeDeleted leaking onto the other).
        // Save the prior value of each scoped key and restore it once this node and
        // its subtree are done, so the scope lives exactly for this node's lifetime.
        var savedScopes = new List<(string Key, bool Existed, object? Prior)>();
        foreach (var moduleArg in query.ModuleQueryArguments)
        {
            var scopedKey = ModuleApiRegistry.ScopedKey(moduleArg.Key, query.DbTable);
            var existed = userContext.TryGetValue(scopedKey, out var prior);
            savedScopes.Add((scopedKey, existed, prior));
            userContext[scopedKey] = moduleArg.Value;
        }

        try
        {
            ApplyTransformersToNode(query, model, userContext, isNested);
        }
        finally
        {
            foreach (var (key, existed, prior) in savedScopes)
            {
                if (existed)
                    userContext[key] = prior;
                else
                    userContext.Remove(key);
            }
        }
    }

    private void ApplyTransformersToNode(
        GqlObjectQuery query,
        IDbModel model,
        IDictionary<string, object?> userContext,
        bool isNested)
    {
        var context = new QueryTransformContext
        {
            Model = model,
            UserContext = userContext,
            QueryType = query.QueryType,
            Path = query.Path,
            IsNestedQuery = isNested,
            // Captured before the blind-index rewrite and every transformer's addition.
            Filter = query.Filter,
        };

        // Field-level encryption equality routing. BEFORE the read guard rejects a
        // filter on an encrypted column, transparently rewrite an `_eq`/`_in` predicate
        // on an encrypted column that carries a `blind-index` sibling into an
        // equality/IN on that sibling column, deriving the search token with the SAME
        // derivation as encrypt-on-write. Every other operator on an encrypted column,
        // and an encrypted column without a sibling, is left in place so the guard below
        // still rejects it — the oracle guard is not weakened.
        //
        // The rewrite REPLACES the encrypted column's name in the filter, which
        // would otherwise remove it from the guard sets — a policy read-deny on
        // the encrypted column must still bind to the equality probe (the result
        // set is an oracle for the denied value). Each rewritten leaf is marked
        // ServerDerived (guard collection skips it) and its ORIGINAL column is
        // recorded here and fed to the read guards instead.
        var rewrittenOriginals = new List<(IDbTable Table, string Column)>();
        query.Filter = RewriteBlindIndexEquality(query.Filter, query.DbTable,
            (t, c) => rewrittenOriginals.Add((t, c)));

        // Column-level read enforcement. IFilterTransformer only sees the table,
        // so transformers that enforce column-read-deny (the policy engine)
        // implement IColumnReadGuard and are called here with every column this
        // query node references — not just the columns it selects for output.
        // A caller denied read on a column could otherwise still filter on it
        // (`salary: { _gt: 100000 }`) or sort by it (`_order: { salary: asc }`)
        // and use the boolean result-set/ordering as an oracle to exfiltrate the
        // value. Same reject mechanism as GetAdditionalFilter — a denied column
        // aborts the query rather than being silently stripped.
        EnforceColumnReadGuards(query, context, rewrittenOriginals);

        // `_can` reads caller-dependent SQL (the write scope's membership subqueries) projected
        // into this same statement: one expression per row, no extra read.
        RowCapabilityProvider.ProjectPredicates(query, model, userContext);

        // Get additional filters from transformers
        var additionalFilter = _filterTransformers.GetCombinedFilter(query.DbTable, context);

        if (additionalFilter != null)
        {
            // Combine with existing filter
            query.Filter = query.Filter == null
                ? additionalFilter
                : CombineFilters(query.Filter, additionalFilter);
        }

        // Aggregate columns (`_agg`) join to destination tables through their own
        // INNER JOIN chain that never passes through query.Joins, so recursing
        // Joins alone leaves those joins unfiltered — a tenant/soft-delete bypass.
        // Compute each linked destination table's combined filter and hand it to
        // the aggregate column so it can scope every join level.
        foreach (var aggregate in query.AggregateColumns)
        {
            aggregate.LinkFilters.Clear();
            for (var i = 0; i < aggregate.Links.Count; ++i)
            {
                var (direction, link) = aggregate.Links[i];
                var destinationTable = direction == LinkDirection.ManyToOne ? link.ParentTable : link.ChildTable;
                var destinationContext = new QueryTransformContext
                {
                    Model = model,
                    UserContext = userContext,
                    QueryType = query.QueryType,
                    Path = query.Path,
                    IsNestedQuery = true,
                };
                var transformed = _filterTransformers.GetCombinedFilter(destinationTable, destinationContext);
                var declared = i < aggregate.DeclaredLinkFilters.Count
                    ? aggregate.DeclaredLinkFilters[i]
                    : null;
                var hopFilter = declared is null
                    ? transformed
                    : transformed is null
                        ? declared
                        : CombineFilters(declared, transformed);
                // A hop's filter may itself traverse a relationship; that sub-query needs the
                // traversed table's own scope, exactly as on a node's filter (below).
                ScopeFilterTraversals(hopFilter, destinationTable, model, userContext, query);
                aggregate.LinkFilters.Add(hopFilter);
            }
        }

        // A filter can TRAVERSE a relationship into another table
        // (`comments(filter: { posts: { title: {_eq: …} } })`), which renders a
        // sub-query over that PARENT table. That sub-query needs the parent's own
        // row scoping, or the caller matches child rows through parent rows it
        // cannot see and reads the parent back out of the child result set.
        // query.Filter is walked AFTER the node's own filter was ANDed in above, so
        // a transformer that itself emits a relationship-shaped filter gets its
        // traversal scoped on the same pass.
        ScopeFilterTraversals(query.Filter, query.DbTable, model, userContext, query);

        // A sort by a to-one relationship's column (`clients__name_asc`) reads the PARENT
        // table in a correlated sub-query, which needs the parent's own row scoping for the
        // same reason as a filter traversal: an ordering over rows the caller cannot see
        // leaks their values. A to-many existence sort (`pins__exists_desc`) reads the CHILD
        // table the same way, scoped by the child's filters.
        ScopeSortLinks(query, model, userContext);

        // A many-to-many collection reads its junction table in the bridge FROM, outside
        // query.Joins' own nodes: scope it like any traversed table, so a junction row the
        // caller cannot see (a soft-deleted membership) links nothing.
        foreach (var join in query.Joins)
        {
            if (join.Bridge is not { JunctionDbTable: { } junctionTable } bridge)
                continue;
            var junctionContext = new QueryTransformContext
            {
                Model = model,
                UserContext = userContext,
                QueryType = query.QueryType,
                Path = join.JoinName,
                IsNestedQuery = true,
            };
            bridge.Filter = _filterTransformers.GetCombinedFilter(junctionTable, junctionContext);
            ScopeFilterTraversals(bridge.Filter, junctionTable, model, userContext, query);
        }

        // Recursively apply to joined/linked tables
        foreach (var join in query.Joins)
        {
            ApplyTransformersRecursive(join.ConnectedTable, model, userContext, isNested: true);
        }
    }

    /// <summary>
    /// Walks a filter tree and attaches each relationship traversal's TRAVERSED
    /// table's combined transformer filter to that node, for the SQL renderer to AND
    /// into the sub-query. The traversal decision uses
    /// <see cref="TableFilter.IsLeafColumnPredicate"/> — the same predicate the
    /// renderer and the column-guard collector use — so the scoped set and the
    /// emitted SQL cannot diverge.
    /// </summary>
    private void ScopeFilterTraversals(
        TableFilter? filter,
        IDbTable table,
        IDbModel model,
        IDictionary<string, object?> userContext,
        GqlObjectQuery query)
    {
        if (filter == null)
            return;

        if (filter.Next == null)
        {
            foreach (var branch in filter.And)
                ScopeFilterTraversals(branch, table, model, userContext, query);
            foreach (var branch in filter.Or)
                ScopeFilterTraversals(branch, table, model, userContext, query);
            return;
        }

        if (filter.IsLeafColumnPredicate)
            return;

        if (!table.SingleLinks.TryGetValue(filter.ColumnName, out var link))
            return;

        var traversedContext = new QueryTransformContext
        {
            Model = model,
            UserContext = userContext,
            QueryType = query.QueryType,
            Path = query.Path,
            IsNestedQuery = true,
        };
        filter.TraversedTableFilter = _filterTransformers.GetCombinedFilter(link.ParentTable, traversedContext);

        ScopeFilterTraversals(filter.Next, link.ParentTable, model, userContext, query);
    }

    /// <summary>
    /// Records, for each to-one relationship a sort token orders by, the parent table's combined
    /// transformer filter on <see cref="GqlObjectQuery.SortLinkScopes"/>, and for each to-many
    /// existence token (<c>pins__exists_desc</c>) the child table's on
    /// <see cref="GqlObjectQuery.SortExistsScopes"/>. Resolution goes through
    /// <see cref="LinkSortColumns"/>, the same map the renderer and the read guards use.
    /// </summary>
    private void ScopeSortLinks(GqlObjectQuery query, IDbModel model, IDictionary<string, object?> userContext)
    {
        query.SortLinkScopes.Clear();
        query.SortExistsScopes.Clear();
        foreach (var token in query.Sort)
        {
            // A to-many existence token counts only the child rows the caller can read: the
            // child table's combined read filter (a policy row scope narrows it to the caller's).
            if (LinkSortColumns.TryResolveExists(query.DbTable, StripSortSuffix(token), out var exists))
            {
                if (query.SortExistsScopes.ContainsKey(exists.LinkName))
                    continue;
                var childContext = new QueryTransformContext
                {
                    Model = model,
                    UserContext = userContext,
                    QueryType = query.QueryType,
                    Path = query.Path,
                    IsNestedQuery = true,
                };
                var childScope = _filterTransformers.GetCombinedFilter(exists.Link.ChildTable, childContext);
                ScopeFilterTraversals(childScope, exists.Link.ChildTable, model, userContext, query);
                query.SortExistsScopes[exists.LinkName] = childScope;
                continue;
            }
            if (!LinkSortColumns.TryResolve(query.DbTable, StripSortSuffix(token), out var target)
                || query.SortLinkScopes.ContainsKey(target.LinkName))
                continue;
            var parentContext = new QueryTransformContext
            {
                Model = model,
                UserContext = userContext,
                QueryType = query.QueryType,
                Path = query.Path,
                IsNestedQuery = true,
            };
            var scope = _filterTransformers.GetCombinedFilter(target.Link.ParentTable, parentContext);
            ScopeFilterTraversals(scope, target.Link.ParentTable, model, userContext, query);
            query.SortLinkScopes[target.LinkName] = scope;
        }
    }

    private static TableFilter CombineFilters(TableFilter existing, TableFilter additional) =>
        TableFilter.CombineAnd(existing, additional);

    /// <summary>
    /// Rewrites routable equality predicates on encrypted columns onto their blind-index
    /// sibling. Walks the filter tree mirroring <see cref="CollectFilterColumns"/>'s own
    /// traversal (AND/OR wrappers, leaf predicates, and SingleLinks relationship chains
    /// attributed to the linked table) so a rewrite lands on the same column the guard
    /// would otherwise reject. Returns the (possibly replaced) node so the caller can
    /// splice it back in — a leaf whose target column changes is a brand-new node because
    /// <see cref="TableFilter.ColumnName"/> is init-only.
    /// </summary>
    private TableFilter? RewriteBlindIndexEquality(
        TableFilter? filter, IDbTable table, Action<IDbTable, string> recordOriginal)
    {
        if (filter is null)
            return null;

        // Copy-on-write: a node with a rewritten descendant is a new node, and the request's
        // tree stays as the client sent it, because QueryTransformContext.Filter hands that
        // tree to every filter transformer (which must see the column the client named).

        // AND/OR wrapper: recurse into each branch.
        if (filter.Next is null)
        {
            var and = RewriteBranches(filter.And, table, recordOriginal);
            var or = RewriteBranches(filter.Or, table, recordOriginal);
            return and is null && or is null
                ? filter
                : CopyWith(filter, filter.Next, and ?? filter.And, or ?? filter.Or);
        }

        // Leaf predicate: `column: { _op: value }` — Next is the terminal operator node.
        // Use the SHARED IsLeafColumnPredicate, not `Next.Next is null`: the latter is TRUE
        // for a relationship node whose child is an AND wrapper of sibling predicates
        // (customer: { ssn: {_eq}, active: {_eq} }), so it mis-classified that relationship
        // as a leaf, failed the column lookup, and never routed the nested encrypted _eq to
        // its blind-index sibling — the query then fell to the filter guard. This is the same
        // divergence the collector already fixed (see TableFilter.IsLeafColumnPredicate).
        if (filter.IsLeafColumnPredicate)
            return RewriteLeafPredicate(filter, table, recordOriginal);

        // Relationship chain: ColumnName names a SingleLinks relationship into another
        // table; the remaining chain is attributed to that table.
        if (table.SingleLinks.TryGetValue(filter.ColumnName, out var link))
        {
            var next = RewriteBlindIndexEquality(filter.Next, link.ParentTable, recordOriginal);
            if (!ReferenceEquals(next, filter.Next))
                return CopyWith(filter, next, filter.And, filter.Or);
        }

        return filter;
    }

    /// <summary>The rewritten branch list, or null when no branch changed.</summary>
    private List<TableFilter>? RewriteBranches(
        List<TableFilter> branches, IDbTable table, Action<IDbTable, string> recordOriginal)
    {
        List<TableFilter>? rewritten = null;
        for (var i = 0; i < branches.Count; i++)
        {
            var branch = RewriteBlindIndexEquality(branches[i], table, recordOriginal)!;
            if (rewritten is null && ReferenceEquals(branch, branches[i]))
                continue;
            rewritten ??= branches.Take(i).ToList();
            rewritten.Add(branch);
        }
        return rewritten;
    }

    private static TableFilter CopyWith(
        TableFilter node, TableFilter? next, List<TableFilter> and, List<TableFilter> or) => new()
        {
            Table = node.Table,
            ColumnName = node.ColumnName,
            RelationName = node.RelationName,
            Value = node.Value,
            FilterType = node.FilterType,
            Next = next,
            ServerDerived = node.ServerDerived,
            And = and,
            Or = or,
        };

    private TableFilter RewriteLeafPredicate(
        TableFilter leaf, IDbTable table, Action<IDbTable, string> recordOriginal)
    {
        // Resolve the leaf column tolerant of both name spaces; unknown columns are
        // left untouched (the render path will surface a clear error).
        var column = table.GraphQlLookup.TryGetValue(leaf.ColumnName, out var byGraphQl) ? byGraphQl
            : table.ColumnLookup.TryGetValue(leaf.ColumnName, out var byDb) ? byDb
            : null;
        if (column is null)
            return leaf;

        // Only encrypted columns participate; a plain column passes through unchanged.
        if (string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
            return leaf;

        var op = leaf.Next!.RelationName;

        // Only equality/IN route. `_eq: null` is an IS NULL check, not a value search —
        // routing it would hash the empty string and match the wrong rows, so it (and
        // every other operator) is left in place for the guard to reject.
        var isRoutableEq = op == FilterOperators.Eq && leaf.Next.Value is not null;
        var isRoutableIn = op == FilterOperators.In;
        if (!isRoutableEq && !isRoutableIn)
            return leaf;

        // Equality is routable strictly when a blind-index sibling exists to route it to;
        // an encrypted column without one still hits the guard (no partial oracle).
        var blindIndexColumn = column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex);
        if (string.IsNullOrWhiteSpace(blindIndexColumn))
            return leaf;

        // Fail closed: without a resolvable key manager or key-ref no token can be
        // derived — reject rather than emit a raw predicate on ciphertext or the _bidx
        // column.
        var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
        if (_keyManager is null || string.IsNullOrWhiteSpace(keyRef))
            throw new BifrostExecutionError(EncryptedColumnReadGuard.FilterDeniedMessage)
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };

        // Derive the search token(s) with the IDENTICAL derivation as the write path.
        // Bind the token to THIS physical column (schema, table, column) — identical to the
        // write path's binding — so the derived index key is column-specific (no cross-column
        // oracle) yet write and read still agree.
        // The key was loaded by PrepareAsync; a missing one is a wiring fault and throws.
        var indexKey = _keyManager.GetCachedBlindIndexKey(
            keyRef, CryptoAad.Build(table.TableSchema, table.DbName, column.ColumnName));
        object? routedValue = isRoutableEq
            ? BlindIndexComputer.ComputeSearchToken(indexKey, leaf.Next.Value)
            : ((leaf.Next.Value as IEnumerable<object?>) ?? Array.Empty<object?>())
                .Select(v => (object?)BlindIndexComputer.ComputeSearchToken(indexKey, v))
                .ToList();

        // Replace the predicate: target the blind-index sibling with the token(s).
        // Record the ORIGINAL column so the read guards (policy) still bind to it,
        // and mark the injected node ServerDerived so guard collection skips it —
        // a client-authored predicate on the sibling column is a distinct,
        // unmarked node and is rejected by BlindIndexColumnGuard.
        recordOriginal(table, column.DbName);
        return new TableFilter
        {
            Table = table,
            ColumnName = blindIndexColumn,
            FilterType = FilterType.Join,
            ServerDerived = true,
            Next = new TableFilter
            {
                RelationName = op,
                Value = routedValue,
                FilterType = FilterType.Relation,
            },
        };
    }

    private void EnforceColumnReadGuards(
        GqlObjectQuery query,
        QueryTransformContext context,
        IReadOnlyList<(IDbTable Table, string Column)>? extraReadColumns = null)
    {
        var guards = _filterTransformers.OfType<IColumnReadGuard>().ToArray();
        var filterGuards = _filterTransformers.OfType<IColumnFilterGuard>().ToArray();
        if (guards.Length == 0 && filterGuards.Length == 0)
            return;

        // Columns are collected per-table (a filter can traverse a SingleLinks
        // relationship into a different table entirely), so each table's set is
        // asserted against that table's own policy rather than the query node's.
        // Two sets: every referenced column (read guard) and only the non-output
        // filter/sort/aggregate columns (filter guard). A column used ONLY for output
        // is in the first set, not the second — so an encrypted column can be selected
        // (then decrypted/masked on read) but not used as a query predicate.
        var columnsByTable = new Dictionary<IDbTable, HashSet<string>>();
        var filteredByTable = new Dictionary<IDbTable, HashSet<string>>();

        static void AddTo(Dictionary<IDbTable, HashSet<string>> map, IDbTable table, string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;
            if (!map.TryGetValue(table, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                map[table] = set;
            }
            set.Add(name);
        }

        // Read-only (output) column.
        void AddRead(IDbTable table, string? name) => AddTo(columnsByTable, table, name);
        // Column used as a filter/sort/aggregate predicate — counts for BOTH guards.
        void AddFiltered(IDbTable table, string? name)
        {
            AddTo(columnsByTable, table, name);
            AddTo(filteredByTable, table, name);
        }

        CollectNodeColumns(query, AddRead, AddFiltered);

        // Columns the blind-index rewrite REMOVED from the filter: the guards
        // must still bind to the original encrypted column (read direction only —
        // equality-via-token is the sanctioned filter path, so the filter guards
        // must not see it).
        if (extraReadColumns is not null)
            foreach (var (table, column) in extraReadColumns)
                AddRead(table, column);

        var maskedByTable = new Dictionary<IDbTable, IReadOnlySet<string>>();
        foreach (var (table, columns) in columnsByTable)
        {
            if (columns.Count == 0)
                continue;

            var names = columns.ToArray();
            foreach (var guard in guards)
                guard.AssertColumnsReadable(table, names, context);

            // Masking half of the read guard: columns the caller may SELECT but
            // not READ. Union of every guard's answer; recorded for the row
            // materialiser below.
            var masked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var guard in guards)
                foreach (var name in guard.MaskedColumns(table, names, context))
                    masked.Add(name);
            if (masked.Count > 0)
                maskedByTable[table] = masked;
        }

        // A masked column is selection-only: as a filter/sort/aggregate input
        // it is a value oracle (the boolean result set or the ordering reveals
        // the denied value), so it is refused exactly like a read deny.
        const string maskedPredicateMessage = PolicyFilterTransformer.ColumnReadDeniedMessage;
        foreach (var (table, columns) in filteredByTable)
        {
            if (columns.Count == 0)
                continue;
            if (maskedByTable.TryGetValue(table, out var masked) && columns.Overlaps(masked))
                throw new BifrostExecutionError(maskedPredicateMessage)
                { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        // Computed columns: a computed column whose inputs (declared dependencies
        // and expression-tree columns) include a masked column is itself masked;
        // one whose inputs cannot be named is refused outright whenever its table masks
        // anything — projecting it could evaluate over the denied value.
        if (query.DbTable is not null
            && maskedByTable.TryGetValue(query.DbTable, out var tableMask)
            && tableMask.Count > 0)
        {
            var expanded = new HashSet<string>(tableMask, StringComparer.OrdinalIgnoreCase);
            foreach (var column in query.ScalarColumns)
            {
                if (column.ComputedColumn is null)
                    continue;
                var inputs = column.ComputedColumn.InputColumns(query.DbTable);
                if (inputs.Count == 0)
                    throw new BifrostExecutionError(maskedPredicateMessage)
                    { ErrorCode = BifrostExecutionError.AccessDeniedCode };
                if (inputs.Any(expanded.Contains))
                    expanded.Add(column.DbDbName);
            }
            maskedByTable[query.DbTable] = expanded;
        }

        ColumnMaskRegistry.Set(query, maskedByTable);

        foreach (var (table, columns) in filteredByTable)
        {
            if (columns.Count == 0)
                continue;

            var names = columns.ToArray();
            foreach (var guard in filterGuards)
                guard.AssertColumnsFilterable(table, names, context);
        }
    }

    /// <summary>
    /// Every column one query node references, split by position: <paramref name="AddRead"/>
    /// for output-only columns, <paramref name="AddFiltered"/> for filter, sort, aggregate,
    /// group and window columns. The column read guards and the intent seam's hidden-column
    /// refusal (<see cref="Resolvers.QueryIntentExecutor"/>) both collect through this one
    /// walker, so the set one checks cannot drift from the set the other checks.
    /// </summary>
    internal static void CollectNodeColumns(
        GqlObjectQuery query, Action<IDbTable, string?> AddRead, Action<IDbTable, string?> AddFiltered)
    {
        // Selected/output columns (scalar + computed-column dependencies) — read only.
        foreach (var name in query.ScalarColumns.SelectMany(c => ReadGuardColumnNames(query.DbTable, c)))
            AddRead(query.DbTable, name);

        // Filter (`filter` / WHERE) columns, including relationship traversals.
        CollectFilterColumns(query.Filter, query.DbTable, AddFiltered);

        // Predicate-position columns a non-GraphQL-tree surface declares directly
        // (the pivot's GROUP BY / aggregated / distinct-discovery columns). Same
        // position as sort/_agg columns, so the same two guards.
        foreach (var name in query.PredicateColumns)
            AddFiltered(query.DbTable, name);

        // Sort (`_order`) columns. Tokens are "<GraphQlName>_asc" / "..._desc".
        // A to-one relationship token (`clients__name_asc`) sorts by the PARENT table's
        // column, so that table's guards decide it: a masked or denied parent column is
        // refused exactly like an own one.
        foreach (var s in query.Sort)
        {
            var name = StripSortSuffix(s);
            if (LinkSortColumns.TryResolve(query.DbTable, name, out var target))
                AddFiltered(target.Link.ParentTable, target.Column.DbName);
            else if (LinkSortColumns.TryResolveExists(query.DbTable, name, out var exists))
            {
                // A to-many existence token reads the child's key columns (and a polymorphic
                // link's discriminator), so the child table's guards decide them.
                foreach (var childKey in exists.Link.ChildIds)
                    AddFiltered(exists.Link.ChildTable, childKey.DbName);
                if (exists.Link.TypePredicate is { } discriminator)
                    AddFiltered(exists.Link.ChildTable, discriminator.Column.DbName);
            }
            else
                AddFiltered(query.DbTable, ResolveColumnDbName(query.DbTable, name));
        }

        // An object-key window orders and filters on text computed from every key
        // column: the same position as a sort on those columns.
        if (query.ObjectKeyRange != null)
            foreach (var keyColumn in query.DbTable.KeyColumns)
                AddFiltered(query.DbTable, keyColumn.DbName);

        // Aggregate (`_agg`) value columns resolve against the final linked
        // table in the aggregate's join chain, mirroring the destination-table
        // resolution used for aggregate link filters above.
        foreach (var aggregate in query.AggregateColumns)
        {
            if (aggregate.Links.Count == 0)
                continue;

            for (var i = 0; i < aggregate.Links.Count; ++i)
            {
                var (filterDirection, filterLink) = aggregate.Links[i];
                var filterTable = filterDirection == LinkDirection.ManyToOne
                    ? filterLink.ParentTable
                    : filterLink.ChildTable;
                var declaredFilter = i < aggregate.DeclaredLinkFilters.Count
                    ? aggregate.DeclaredLinkFilters[i]
                    : null;
                CollectFilterColumns(declaredFilter, filterTable, AddFiltered);
            }

            var (direction, link) = aggregate.Links[^1];
            var targetTable = direction == LinkDirection.ManyToOne ? link.ParentTable : link.ChildTable;
            AddFiltered(targetTable, ResolveColumnDbName(targetTable, aggregate.FinalColumnName));
        }

        // GROUP BY aggregate (`<table>Aggregate`) group-key and value columns live
        // directly on the queried table. They must clear the same guards as
        // scalar/filter/sort/_agg columns, or a policy-denied (or encrypted) column
        // could be grouped by or aggregated (SUM/AVG/MIN/MAX) through the aggregate
        // surface — using the group partition or the aggregate value as an oracle.
        if (query.GroupedAggregate is { } grouped)
        {
            foreach (var g in grouped.GroupColumns)
                AddFiltered(query.DbTable, g.Column.DbName);
            foreach (var v in grouped.ValueColumns)
                AddFiltered(query.DbTable, v.Column.DbName);
            // An orderBy measure need not be selected, but its order still reveals the
            // column's values (top-N by SUM(salary)), so it clears the same guards.
            foreach (var o in grouped.OrderBy)
                if (o.Column is not null)
                    AddFiltered(query.DbTable, o.Column.DbName);
        }
    }

    /// <summary>
    /// Recursively walks a filter tree collecting the columns it references,
    /// attributing each to the table it actually lives on. The leaf-vs-traversal
    /// decision uses <see cref="TableFilter.IsLeafColumnPredicate"/> — the SAME
    /// predicate <see cref="TableFilter.RenderParts(IDbModel, ISqlDialect, SqlParameterCollection, string?)"/> uses to decide whether to
    /// emit a WHERE comparison or a relationship INNER JOIN. A leaf names a column
    /// on <paramref name="table"/>; anything else means <c>ColumnName</c> is a
    /// <see cref="IDbTable.SingleLinks"/> relationship name into another table, so
    /// the remaining sub-filter is walked against that linked table instead.
    ///
    /// The two used to decide this differently (<c>Next.Next == null</c> here vs
    /// the node type there), which silently un-guarded every column referenced
    /// through a relationship filter carrying two or more sibling predicates —
    /// the guard set and the emitted SQL must be derived from one predicate.
    /// </summary>
    // Internal (not private): the filtered-update pipeline collects a caller-supplied
    // WHERE's columns with the SAME walker, so the write path's guard set cannot
    // diverge from the read path's.
    internal static void CollectFilterColumns(TableFilter? filter, IDbTable table, Action<IDbTable, string?> add)
    {
        if (filter == null)
            return;

        if (filter.Next == null)
        {
            foreach (var branch in filter.And)
                CollectFilterColumns(branch, table, add);
            foreach (var branch in filter.Or)
                CollectFilterColumns(branch, table, add);
            return;
        }

        if (filter.IsLeafColumnPredicate)
        {
            // Server-injected leaves (the blind-index rewrite) are not caller
            // references; the guards bind to the recorded ORIGINAL column instead.
            if (!filter.ServerDerived)
                add(table, ResolveColumnDbName(table, filter.ColumnName));
            return;
        }

        if (table.SingleLinks.TryGetValue(filter.ColumnName, out var link))
            CollectFilterColumns(filter.Next, link.ParentTable, add);
    }

    /// <summary>
    /// Resolves a filter/sort column reference to its DB name, tolerant of both
    /// name spaces exactly like <see cref="TableFilter.RenderParts(IDbModel, ISqlDialect, SqlParameterCollection, string?)"/>: user
    /// filters/sorts key by GraphQL name, but security transformers build
    /// filters keyed by the raw DB column name.
    /// </summary>
    private static string? ResolveColumnDbName(IDbTable table, string? columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
            return null;

        if (table.GraphQlLookup.TryGetValue(columnName, out var byGraphQl))
            return byGraphQl.DbName;

        if (table.ColumnLookup.TryGetValue(columnName, out var byDb))
            return byDb.DbName;

        return null;
    }

    /// <summary>
    /// Strips the "_asc"/"_desc" suffix from a sort token, mirroring
    /// <c>GqlObjectQuery.RenderSortColumns</c>'s own suffix parsing.
    /// </summary>
    private static string StripSortSuffix(string token)
    {
        if (token.EndsWith("_asc")) return token[..^4];
        if (token.EndsWith("_desc")) return token[..^5];
        return token;
    }

    private static IEnumerable<string> ReadGuardColumnNames(IDbTable table, GqlObjectColumn column)
    {
        yield return column.DbDbName;

        if (column.ComputedColumn == null)
            yield break;

        // Declared dependencies plus every column an expression tree reads: a tree column left
        // out of Dependencies is still guarded.
        var inputs = column.ComputedColumn.InputColumns(table);
        var dependencies = inputs.Count == 0
            ? table.KeyColumns.Select(c => c.DbName)
            : inputs;

        foreach (var dependency in dependencies)
            yield return dependency;
    }
}

/// <summary>
/// No-op implementation when no transformers are registered.
/// </summary>
public sealed class NullQueryTransformerService : IQueryTransformerService
{
    public static readonly NullQueryTransformerService Instance = new();

    public void ApplyTransformers(
        GqlObjectQuery query,
        IDbModel model,
        IDictionary<string, object?> userContext)
    {
        // No-op
    }
}
