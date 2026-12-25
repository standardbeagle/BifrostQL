using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Computes per-row update and delete capability for tables carrying a row scope
/// (<c>policy-row-scope</c>), a self deny (<c>policy-self-deny</c>), a write scope
/// (<c>policy-write-scope</c>) and/or a stored-row rule (<c>policy-write-when</c>). The answer composes the same rules the mutation path
/// enforces: the table's action allow-list, the row-scope match (or its admin /
/// exempt-grant / role bypass), the self-deny refusal of the caller's own row when the
/// listed columns are every column the caller could otherwise write (no bypass lifts it),
/// and the write scope over the stored row (or its admin / exempt-grant
/// bypass, <see cref="WriteScope.Binds"/>), and the stored-row rule for the actions it judges
/// (no bypass lifts it).
///
/// <para>The write scope, the self-deny rule and the stored-row rule are SQL, so they are not evaluated here: the
/// read projects each into the row's own statement as one <c>CASE WHEN</c> per row
/// (<see cref="ProjectPredicates"/>), rendered by the builder the write path uses
/// (<see cref="WriteScope.Render"/> over the stored row, <see cref="SelfDeny.RenderNotOwnRow"/>, <see cref="WriteWhenRule.Render"/>),
/// so the answer and the write cannot drift. The provider reads those values. A row without
/// one (a key or user id missing from the caller's context, a read path that did not project
/// it) answers false.</para>
/// </summary>
public sealed class RowCapabilityProvider : IComputedColumnProvider
{
    public const string ProviderName = "row-capability";
    public const string FieldName = "_can";
    /// <summary>
    /// A named object type, declared once in <see cref="Schema.SchemaGenerator.GetGenericTableTypes"/>.
    /// An inline `{ ... }` literal here is not GraphQL SDL and broke every row-scoped table's schema.
    /// </summary>
    public const string FieldType = "RowCapabilities!";

    /// <summary>The projected write-scope value's column name: engine-only, never a selectable field.</summary>
    internal const string WriteScopeColumn = "__bifrost_can_write_scope";

    /// <summary>The projected self-deny value's column name ("not the caller's own row").</summary>
    internal const string NotOwnRowColumn = "__bifrost_can_not_own_row";

    /// <summary>The projected <c>policy-write-when</c> value's column name (the stored row meets the condition).</summary>
    internal const string WriteWhenColumn = "__bifrost_can_write_when";

    private static readonly RowCapabilities Denied = new(false, false);

    private readonly PolicyEvaluator _evaluator = new();

    public string Name => ProviderName;

    /// <summary>
    /// The row columns (DB names) the provider reads for <paramref name="policy"/>: the
    /// row-scope column and the self column, each when its rule is configured. Empty
    /// when the table has neither rule, in which case no <c>_can</c> field is emitted.
    /// </summary>
    internal static IReadOnlyList<string> DependencyColumns(TablePolicy policy)
    {
        var columns = new List<string>(2);
        if (RowScopeCompiler.TryParse(policy.RowScopeExpression, out var scope))
            columns.Add(scope.Column);
        if (policy.SelfDenyColumns.Count > 0 && !columns.Contains(policy.SelfColumn, StringComparer.OrdinalIgnoreCase))
            columns.Add(policy.SelfColumn);
        return columns;
    }

    public ValueTask<object?> ComputeAsync(ComputedColumnContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        TablePolicy policy;
        try
        {
            policy = PolicyConfigCollector.FromTable(context.Table);
        }
        catch (InvalidOperationException)
        {
            // Unevaluable policy: fail closed on the answer, never throw from a row.
            return new ValueTask<object?>(Denied);
        }

        var scoped = RowScopeCompiler.TryParse(policy.RowScopeExpression, out var scope);
        var selfDeny = policy.SelfDenyColumns.Count > 0;
        var writeScoped = WriteScope.AppliesTo(context.Table);
        var writeWhen = WriteWhenRuleOf(context.Model, context.Table, out var unreadable);
        if (unreadable || (!scoped && !selfDeny && !writeScoped && writeWhen is null))
            return new ValueTask<object?>(Denied);

        var identity = PolicyIdentity.FromUserContext(context.UserContext);
        var inWriteScope = !writeScoped || !WriteScope.Binds(context.Table, context.UserContext)
            || ProjectedTrue(context, WriteScopeColumn);
        // The database login's grants narrow the answer as they narrow _dbSchema.allowedActions.
        var update = _evaluator.CanAct(policy, PolicyAction.Update, identity).Allowed
            && context.Table.LoginGrants.Allows(PolicyAction.Update)
            && !(selfDeny && SelfDenied(context, policy, identity))
            && (!scoped || WithinScope(context, policy, scope, identity))
            && inWriteScope
            && MeetsWriteWhen(context, writeWhen, MutationType.Update);
        var delete = _evaluator.CanAct(policy, PolicyAction.Delete, identity).Allowed
            && context.Table.LoginGrants.Allows(PolicyAction.Delete)
            && (!scoped || WithinScope(context, policy, scope, identity))
            && inWriteScope
            && MeetsWriteWhen(context, writeWhen, MutationType.Delete);
        return new ValueTask<object?>(new RowCapabilities(update, delete));
    }

    /// <summary>
    /// Adds to <paramref name="query"/> the per-row predicates its <c>_can</c> reads, for the
    /// caller in <paramref name="userContext"/>: "not the caller's own row" when the table has a
    /// self-deny rule, and the write scope over the stored row when it binds the caller. Called once per query node by the read transformers (which hold the caller's
    /// context), before the statement is built; replaces any earlier projection on the node. A
    /// scope that cannot be evaluated for this caller (a missing or null key) adds nothing, so the
    /// row answers false rather than the read failing.
    /// </summary>
    internal static void ProjectPredicates(GqlObjectQuery query, IDbModel model, IDictionary<string, object?> userContext)
    {
        query.ProjectedPredicates.RemoveAll(c => c.GraphQlDbName is WriteScopeColumn or NotOwnRowColumn or WriteWhenColumn);
        var table = query.DbTable;
        if (!query.ScalarColumns.Any(c => c.ComputedColumn is { Kind: ComputedColumnKind.Provider, ExpressionOrProvider: ProviderName }))
            return;

        ProjectNotOwnRow(query, model, userContext);
        if (WriteWhenRuleOf(model, table, out _) is { } writeWhen)
            query.ProjectedPredicates.Add(GqlObjectColumn.ProjectedPredicate(WriteWhenColumn, writeWhen.Render));
        if (!WriteScope.Binds(table, userContext))
            return;

        IReadOnlyList<ResolvedWriteScopeTerm> terms;
        IReadOnlyList<IReadOnlyList<object>> values;
        try
        {
            terms = WriteScope.Resolve(model, table);
            values = WriteScope.ContextValues(model, table, terms, userContext);
        }
        catch (Exception ex) when (ex is BifrostExecutionError or InvalidOperationException)
        {
            return;
        }
        query.ProjectedPredicates.Add(GqlObjectColumn.ProjectedPredicate(WriteScopeColumn,
            (dialect, parameters, alias) => WriteScope.Render(terms, values, WriteScope.StoredRowOf(alias), dialect, parameters)));
    }

    /// <summary>The self-deny rule's "not the caller's own row", when the table has one and the caller a user id.</summary>
    private static void ProjectNotOwnRow(GqlObjectQuery query, IDbModel model, IDictionary<string, object?> userContext)
    {
        SelfDenyRule? rule;
        try
        {
            rule = SelfDeny.For(model, query.DbTable, PolicyConfigCollector.FromTable(query.DbTable), userContext, out _);
        }
        catch (Exception ex) when (ex is BifrostExecutionError or InvalidOperationException)
        {
            return;
        }
        if (rule is null)
            return;
        query.ProjectedPredicates.Add(GqlObjectColumn.ProjectedPredicate(NotOwnRowColumn,
            (dialect, parameters, alias) => SelfDeny.RenderNotOwnRow(rule.Column, rule.UserId, dialect, parameters, alias)));
    }

    /// <summary>
    /// The table's <c>policy-write-when</c>, or null when it has none. <paramref name="unreadable"/>
    /// when it cannot be read (model load refuses such a table): the answer is then "no", never a
    /// throw from a row.
    /// </summary>
    private static WriteWhenRule? WriteWhenRuleOf(IDbModel model, IDbTable table, out bool unreadable)
    {
        unreadable = false;
        try
        {
            return WriteWhen.For(model, table);
        }
        catch (InvalidOperationException)
        {
            unreadable = true;
            return null;
        }
    }

    private static bool MeetsWriteWhen(ComputedColumnContext context, WriteWhenRule? rule, MutationType mutationType)
        => rule is null || !rule.Judges(mutationType) || ProjectedTrue(context, WriteWhenColumn);

    private static bool ProjectedTrue(ComputedColumnContext context, string column)
        => context.Row.TryGetValue(column, out var value) && value is not null and not DBNull
           && Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 1;

    /// <summary>
    /// The self-deny rule narrows update only, and the admin bypass is deliberately not
    /// consulted (PolicyMutationTransformer). Whose row it is comes from the projected
    /// <see cref="SelfDeny.RenderNotOwnRow"/>, the predicate the update itself carries, so a row
    /// whose self column is NULL is nobody's own row on both sides. No projection (a missing
    /// user id, a read that did not project it) fails closed.
    /// <para>On the caller's own row the write refuses only an update that writes a listed column
    /// or the self column, so the row answers "no update" only when those are every column the
    /// caller could otherwise write (<see cref="SelfDenyCoversEveryWritableColumn"/>). Otherwise an
    /// update that writes none of them succeeds, and <c>update</c> follows the other rules.</para>
    /// </summary>
    private bool SelfDenied(ComputedColumnContext context, TablePolicy policy, AppIdentity identity)
    {
        if (!context.Row.TryGetValue(NotOwnRowColumn, out var value) || value is null or DBNull)
            return true;
        if (ProjectedTrue(context, NotOwnRowColumn))
            return false;
        return SelfDenyCoversEveryWritableColumn(context.Table, policy, identity);
    }

    /// <summary>
    /// Whether every column an update of <paramref name="table"/> can SET, and that
    /// <paramref name="identity"/> may write by the column policy, is one the self-deny rule
    /// refuses on the caller's own row: a <c>policy-self-deny</c> column, or the self column when
    /// it is not a key (the rule the write applies, PolicyMutationTransformer "Self deny"). True
    /// outright when a listed column is a key column, which every update sends.
    /// </summary>
    private bool SelfDenyCoversEveryWritableColumn(IDbTable table, TablePolicy policy, AppIdentity identity)
    {
        // Every keyed update sends the key, and the write judges every sent column against the
        // list: a listed key column refuses every update of the caller's own row.
        if (table.KeyColumns.Any(k => policy.SelfDenyColumns.Contains(k.ColumnName)))
            return true;
        return !Schema.TableSchemaGenerator.UpdateSetColumns(table)
            .Where(column => !policy.SelfDenyColumns.Contains(column.ColumnName)
                && !string.Equals(column.ColumnName, policy.SelfColumn, StringComparison.OrdinalIgnoreCase))
            .Any(column => _evaluator.IsColumnAllowed(policy, column.ColumnName, PolicyDirection.Write, identity).Allowed);
    }

    private bool WithinScope(ComputedColumnContext context, TablePolicy policy, RowScopeTerm scope, AppIdentity identity)
    {
        if (_evaluator.IsAdmin(policy, identity) || identity.Grants.Any(policy.RowScopeExemptGrants.Contains))
            return true;
        if (policy.RowScopeRoles.Count > 0 && !identity.Grants.Any(policy.RowScopeRoles.Contains))
            return true;
        return RowMatchesContext(context, scope.Column, scope.ContextKey) == true;
    }

    /// <summary>
    /// Compares the row's <paramref name="column"/> with the caller's <paramref name="contextKey"/>
    /// value, both coerced to the column's CLR type the way the transformers coerce the
    /// context value (<see cref="ContextValueCoercer"/>). Null when either side is missing
    /// or cannot be coerced — the caller decides which way that fails.
    /// </summary>
    private static bool? RowMatchesContext(ComputedColumnContext context, string column, string contextKey)
    {
        var rowValue = ReadRowValue(context, column);
        if (rowValue is null)
            return null;
        if (!context.UserContext.TryGetValue(contextKey, out var contextValue) || contextValue is null)
            return null;
        if (!context.Table.ColumnLookup.TryGetValue(column, out var columnDto))
            return null;

        try
        {
            var expected = ContextValueCoercer.Coerce(context.Model.TypeMapper, context.Table, column, contextValue);
            var actual = ContextValueCoercer.ConvertToClrType(context.Model.TypeMapper, rowValue, columnDto);
            return actual is string actualText && expected is string expectedText
                ? string.Equals(actualText, expectedText, StringComparison.OrdinalIgnoreCase)
                : Equals(actual, expected);
        }
        catch (Exception ex) when (ex is BifrostExecutionError or FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    private static object? ReadRowValue(ComputedColumnContext context, string column)
    {
        // The synthesized definition declares the column (DB name) as a dependency, so
        // the projected row is keyed by that name. Fall back to the GraphQL name.
        if (context.Row.TryGetValue(column, out var value) && value is not null)
            return value;

        if (context.Table.ColumnLookup.TryGetValue(column, out var byDb)
            && context.Row.TryGetValue(byDb.GraphQlName, out var graphQlValue))
            return graphQlValue;

        return null;
    }
}

/// <summary>Per-row answer to `_can`: resolved by property name (`update`, `delete`).</summary>
public sealed record RowCapabilities(bool Update, bool Delete);
