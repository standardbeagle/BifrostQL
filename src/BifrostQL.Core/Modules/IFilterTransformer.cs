using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Transforms queries by injecting additional filters.
/// Used for mandatory query modifications like tenant isolation, soft-delete filtering, row-level security.
/// Transformers are applied in Priority order (lower = applied first, becomes innermost filter).
/// </summary>
public interface IFilterTransformer
{
    /// <summary>
    /// Lower priority transformers are applied first (innermost).
    /// Recommended ranges:
    /// - 0-99: Security (tenant, RLS) - must be innermost
    /// - 100-199: Data filtering (soft-delete)
    /// - 200+: Application-specific
    /// </summary>
    int Priority { get; }

    /// <summary>
    /// Determines if this transformer applies to the given table.
    /// Check table metadata, schema, or other properties.
    /// </summary>
    bool AppliesTo(IDbTable table, QueryTransformContext context);

    /// <summary>
    /// Returns an additional filter to AND with the existing query filter.
    /// Return null if no filter should be added for this query.
    /// Throw to abort the query (e.g., missing required context like tenant ID).
    /// </summary>
    TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context);
}

/// <summary>
/// Optional companion to <see cref="IFilterTransformer"/> for transformers that
/// enforce column-level read permission. <see cref="IFilterTransformer"/> only
/// sees the table, not the selected columns, so a transformer that needs to
/// reject a query referencing a read-denied column implements this interface and
/// <see cref="QueryTransformerService"/> calls it with the query's selected
/// columns. This is the same enforcement mechanism as
/// <see cref="IFilterTransformer.GetAdditionalFilter"/> — reject by throwing —
/// surfaced for the column-selection path; it does not introduce a second
/// mechanism.
/// </summary>
public interface IColumnReadGuard
{
    /// <summary>
    /// Throws to abort the query when <paramref name="requestedColumns"/> includes
    /// any column the caller may not read under <paramref name="table"/>'s policy.
    /// The thrown error message must be generic and never name the column or table.
    /// </summary>
    void AssertColumnsReadable(
        IDbTable table,
        IEnumerable<string> requestedColumns,
        QueryTransformContext context);

    /// <summary>
    /// The masking answer companion to <see cref="AssertColumnsReadable"/>: the
    /// subset of <paramref name="requestedColumns"/> the caller may not read but
    /// may SELECT — the row materialiser writes null for them instead of the
    /// guard rejecting the query. Masked columns are STILL refused as filter,
    /// sort, and aggregate inputs by the caller (<see cref="QueryTransformerService"/>);
    /// masking is for selection only. Default: nothing is masked (a guard that
    /// predates masking keeps pure reject semantics). Returned names are DB
    /// column names.
    /// </summary>
    IReadOnlySet<string> MaskedColumns(
        IDbTable table,
        IEnumerable<string> requestedColumns,
        QueryTransformContext context) =>
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Optional companion to <see cref="IFilterTransformer"/> for transformers that must
/// reject a query which references a column in a FILTER, SORT, or AGGREGATE position
/// (as opposed to selecting it for output). Distinct from <see cref="IColumnReadGuard"/>,
/// which is passed every referenced column including selected/output columns: a guard
/// implementing this interface receives ONLY the non-output columns, so it can forbid
/// using a column as a query predicate while still allowing it to be read out.
///
/// Field-level encryption uses this: an encrypted column may be SELECTed (it is then
/// decrypted/masked on read) but must never appear in a WHERE / ORDER BY / aggregate,
/// because a non-deterministic ciphertext used as a predicate would either be useless
/// or an information oracle. Reject by throwing, same mechanism as
/// <see cref="IColumnReadGuard.AssertColumnsReadable"/>.
/// </summary>
public interface IColumnFilterGuard
{
    /// <summary>
    /// Throws to abort the query when <paramref name="filteredColumns"/> — the columns
    /// used in filter/sort/aggregate positions on <paramref name="table"/> — includes
    /// any column that may not be used as a query predicate. The message must be
    /// generic and never name the column or table.
    /// </summary>
    void AssertColumnsFilterable(
        IDbTable table,
        IEnumerable<string> filteredColumns,
        QueryTransformContext context);
}

/// <summary>
/// Context available to filter transformers during query transformation.
/// </summary>
public sealed class QueryTransformContext
{
    public required IDbModel Model { get; init; }
    public required IDictionary<string, object?> UserContext { get; init; }
    public required QueryType QueryType { get; init; }

    /// <summary>
    /// Path of the current query in the GraphQL hierarchy (e.g., "orders->items").
    /// </summary>
    public string Path { get; init; } = "";

    /// <summary>
    /// True if this is a nested query (via join/link), false if top-level.
    /// </summary>
    public bool IsNestedQuery { get; init; }

    /// <summary>
    /// This node's own filter as the request gave it (<c>filter</c> merged with
    /// <c>_primaryKey</c>), before any transformer adds to it; null when the request gave
    /// none. Set on top-level and nested nodes, so a transformer can refuse a read that pins
    /// one record outside the caller's scope instead of only narrowing it to nothing. Null on
    /// a context with no request filter of its own (an aggregate join hop, a filter traversal,
    /// a guard check). Read it; never mutate it, the same tree is rendered to SQL.
    /// </summary>
    public TableFilter? Filter { get; init; }
}

/// <summary>
/// Composite wrapper for multiple filter transformers.
/// Applies transformers in priority order and combines their filters.
/// </summary>
public interface IFilterTransformers : IReadOnlyCollection<IFilterTransformer>
{
    /// <summary>
    /// Gets combined filter from all applicable transformers.
    /// Filters are ANDed together in priority order.
    /// </summary>
    TableFilter? GetCombinedFilter(IDbTable table, QueryTransformContext context);
}

public sealed class FilterTransformersWrap : IFilterTransformers
{
    public IReadOnlyCollection<IFilterTransformer> Transformers { get; init; } = Array.Empty<IFilterTransformer>();

    public int Count => Transformers.Count;

    /// <summary>False for a read that holds <see cref="Auth.CallerRuleExemption"/>: no link or grant of a caller is asked for.</summary>
    internal bool HasCaller { get; init; } = true;

    public TableFilter? GetCombinedFilter(IDbTable table, QueryTransformContext context)
    {
        var applicableTransformers = Transformers
            .Where(t => t.AppliesTo(table, context))
            .OrderBy(t => t.Priority);

        // The deferred-effects reverse-delta store is never readable through the API: it holds
        // full row images of every deferrable table, with no tenant column and outside their
        // policies (DeferredConfig.IsDeltaStore).
        if (Deferred.DeferredConfig.IsDeltaStore(context.Model, table))
            throw new BifrostExecutionError("Access denied by authorization policy.")
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };

        // A link object (link-read) and a link caller are decided here, at the funnel every read
        // surface shares, whatever transformers the host or profile composed: a link caller's
        // read of a link object is scoped to its exact link value; a strict link caller reaches
        // no other object; anyone else reads a link object only through its policy lines
        // (Auth.LinkRead.TryScope). The identity-bound transformers (tenant, auto-filter,
        // policy) do not apply to a link read, since the caller has no identity; every other
        // one (soft-delete, a host's own row filter) still narrows it.
        TableFilter? linkScope = null;
        var linkRead = HasCaller && Auth.LinkRead.TryScope(table, context, out linkScope);
        if (linkRead)
        {
            // A link caller's own module arguments (_includeDeleted, _onlyDeleted) do not widen
            // a link read: the remaining transformers judge it without them.
            context = Auth.LinkRead.WithoutRequestArguments(table, context);
            var linkContext = context;
            applicableTransformers = Transformers
                .Where(t => !Auth.LinkRead.BindsIdentity(t) && t.AppliesTo(table, linkContext))
                .OrderBy(t => t.Priority);
        }

        // The approval queue is tenant- and audience-scoped on every read, whatever transformers the host
        // composed: it is applied here, at the one funnel every read surface shares, the read
        // twin of the write refusal in TableMutationPipeline.GuardNotHistoryTarget.
        TableFilter? combined = Approval.PendingChangeStore.IsApprovalQueue(context.Model, table)
            ? Approval.PendingChangeStore.ReadScopeFilter(context.Model, table, context.UserContext)
            : null;
        if (linkRead)
            combined = combined == null ? linkScope : CombineFilters(combined, linkScope!);
        foreach (var transformer in applicableTransformers)
        {
            var filter = transformer.GetAdditionalFilter(table, context);
            if (filter == null) continue;

            combined = combined == null
                ? filter
                : CombineFilters(combined, filter);
        }

        return combined;
    }

    private static TableFilter CombineFilters(TableFilter existing, TableFilter additional)
    {
        // Create an AND filter combining both
        return new TableFilter
        {
            And = new List<TableFilter> { existing, additional },
            FilterType = FilterType.And,
        };
    }

    public IEnumerator<IFilterTransformer> GetEnumerator() => Transformers.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Factory for creating TableFilter instances for common patterns.
/// </summary>
public static class TableFilterFactory
{
    /// <summary>
    /// Creates an equality filter: column = value
    /// </summary>
    public static TableFilter Equals(IDbTable table, string columnName, object? value)
    {
        return new TableFilter
        {
            Table = table,
            ColumnName = columnName,
            FilterType = FilterType.Join,
            Next = new TableFilter
            {
                RelationName = "_eq",
                Value = value,
                FilterType = FilterType.Relation,
            }
        };
    }

    /// <summary>
    /// Creates an IS NULL filter: column IS NULL
    /// </summary>
    public static TableFilter IsNull(IDbTable table, string columnName)
    {
        return Equals(table, columnName, null);
    }

    /// <summary>
    /// Creates an IS NOT NULL filter: column IS NOT NULL
    /// </summary>
    public static TableFilter IsNotNull(IDbTable table, string columnName)
        => NotEquals(table, columnName, null);

    /// <summary>A column &lt;&gt; value filter, or IS NOT NULL for a null value.</summary>
    internal static TableFilter NotEquals(IDbTable table, string columnName, object? value)
    {
        return new TableFilter
        {
            Table = table,
            ColumnName = columnName,
            FilterType = FilterType.Join,
            Next = new TableFilter
            {
                RelationName = FilterOperators.Neq,
                Value = value,
                FilterType = FilterType.Relation,
            }
        };
    }

    /// <summary>
    /// Creates a less-than filter: column &lt; value
    /// </summary>
    public static TableFilter LessThan(IDbTable table, string columnName, object value)
    {
        return new TableFilter
        {
            Table = table,
            ColumnName = columnName,
            FilterType = FilterType.Join,
            Next = new TableFilter
            {
                RelationName = FilterOperators.Lt,
                Value = value,
                FilterType = FilterType.Relation,
            }
        };
    }

    /// <summary>
    /// Creates an IN filter: column IN (value1, value2, ...)
    /// </summary>
    public static TableFilter In(IDbTable table, string columnName, IEnumerable<object?> values)
    {
        return new TableFilter
        {
            Table = table,
            ColumnName = columnName,
            FilterType = FilterType.Join,
            Next = new TableFilter
            {
                RelationName = "_in",
                Value = values,
                FilterType = FilterType.Relation,
            }
        };
    }
}
