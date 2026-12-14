using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The write half of <c>auto-filter</c>: the mutation counterpart to
/// <see cref="AutoFilterTransformer"/>, which scopes reads. Without it a caller could update
/// or delete a row outside its claims by primary key, or insert one there.
///
/// Behavior, for every <c>column:claim</c> mapping on the table:
///   INSERT — the column's value must be one of the claim's values. A scalar claim fills an
///            omitted column; an array claim cannot choose for the caller, so an omitted
///            column is refused.
///   UPDATE — ANDs the read predicate onto the WHERE clause, and a SET of the column must
///            stay inside the claim's values, so a row cannot be moved out of scope.
///   DELETE — ANDs the read predicate onto the WHERE clause.
///
/// With <c>|</c> alternatives (<see cref="AutoFilterTransformer"/>), the rules hold per
/// alternative, and a write needs one alternative that holds:
///   INSERT — the new row must satisfy every mapping of at least one alternative. An omitted
///            column is filled from a scalar claim only when there is a single alternative;
///            with several, the caller writes the column it is scoped by.
///   UPDATE — the WHERE clause gets the read predicate (the row is in scope now) and, when the
///            SET writes a mapped column, the predicate the row must meet afterwards: for each
///            alternative whose written columns are inside their claims, the stored values of
///            its other columns must be inside theirs. A SET that no alternative admits is
///            refused; one that would move this particular row out of every alternative
///            matches no row.
///   DELETE — ANDs the read predicate (the OR of the alternatives) onto the WHERE clause.
///
/// An <c>insert-only</c> alternative counts for an INSERT only; UPDATE and DELETE are judged by
/// the other alternatives, exactly as reads are.
///
/// The model's <c>auto-filter-bypass-role</c> skips it, exactly as it skips the read filter.
/// A missing or null claim fails closed with an access denial. An empty array claim scopes the
/// caller to no values: UPDATE and DELETE reach no rows, and an INSERT is refused (no value is
/// inside the claim).
/// </summary>
public sealed class AutoFilterMutationTransformer : IMutationTransformer, IModuleNamed
{
    internal const string OutOfScopeMessage = "The write is outside the caller's auto-filter scope.";

    public string ModuleName => MetadataKeys.Security.AutoFilter;

    // Security band, beside the tenant write guard.
    public int Priority => 1;

    public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
    {
        if (!table.Metadata.TryGetValue(AutoFilterTransformer.MetadataKey, out var val)
            || string.IsNullOrWhiteSpace(val?.ToString()))
            return false;
        return !AutoFilterTransformer.HasBypassRole(context.Model, context.UserContext);
    }

    public async ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var fullTableName = $"{table.TableSchema}.{table.DbName}";
        var alternatives = AutoFilterTransformer.ParseAlternatives(
            table.Metadata[AutoFilterTransformer.MetadataKey]!.ToString()!, fullTableName);
        // Built first: it checks every column and claim of every alternative, and fails closed
        // on a missing claim.
        var filter = AutoFilterTransformer.CallerFilter(context.Model, table, context.UserContext);

        if (mutationType == MutationType.Delete)
            return Result(mutationType, data, filter);

        var shaped = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
        AutoFilterAlternative? admittedBy = null;
        var anyMappedColumnWritten = false;
        var afterWrite = new List<TableFilter>();
        var afterWriteUnconditional = false;
        // An insert-only alternative admits a new row and nothing else: an update is judged by
        // the others alone, as the read predicate is.
        var scoping = mutationType == MutationType.Insert
            ? alternatives
            : alternatives.Where(alternative => !alternative.InsertOnly).ToList();
        foreach (var alternative in scoping)
        {
            // An alternative is viable when every column it maps that the write sets is inside
            // the claim; its unwritten mappings are what the row must still meet.
            var viable = true;
            var unwritten = new List<AutoFilterMapping>();
            var fills = new Dictionary<string, object?>();
            foreach (var mapping in alternative)
            {
                var values = AutoFilterTransformer.ClaimValues(context.Model, table, context.UserContext, mapping, fullTableName);
                var allowed = values ?? new List<object?>
                {
                    AutoFilterTransformer.ScalarClaimValue(context.Model, table, context.UserContext, mapping),
                };
                if (shaped.TryGetValue(mapping.Column, out var written))
                {
                    anyMappedColumnWritten = true;
                    if (!allowed.Any(v => SameValue(v, written)))
                        viable = false;
                }
                else
                {
                    unwritten.Add(mapping);
                    // Only a single alternative fills an omitted column from a scalar claim:
                    // with several, filling one would choose the alternative for the caller.
                    if (values is null && alternatives.Count == 1)
                        fills[table.ColumnLookup[mapping.Column].ColumnName] = allowed[0];
                }
            }
            if (!viable)
                continue;

            if (mutationType == MutationType.Insert)
            {
                if (unwritten.Count == fills.Count)
                {
                    foreach (var (column, value) in fills)
                        shaped[column] = value;
                    admittedBy = alternative;
                    // A plain alternative decides; an insert-only one only when no other holds.
                    if (!alternative.InsertOnly)
                        break;
                }
                continue;
            }

            if (unwritten.Count == 0)
                afterWriteUnconditional = true;
            else
                afterWrite.Add(AutoFilterTransformer.AllOf(context.Model, table, context.UserContext, unwritten, fullTableName));
        }

        if (mutationType == MutationType.Insert)
            return admittedBy is not null && !(admittedBy.InsertOnly && await OutOfWriteScopeAsync(table, shaped, context))
                ? Result(mutationType, shaped, null)
                : Denied(table, mutationType, data);

        // Update: refused when no alternative admits the SET.
        if (!afterWriteUnconditional && afterWrite.Count == 0)
            return Denied(table, mutationType, data);

        // The read predicate already holds the row's unwritten columns in scope when there is one
        // alternative, or when the SET touches no mapped column; otherwise the row must also meet
        // a viable alternative after the write.
        if (scoping.Count == 1 || !anyMappedColumnWritten || afterWriteUnconditional)
            return Result(mutationType, data, filter);
        var after = afterWrite.Count == 1
            ? afterWrite[0]
            : new TableFilter { Or = afterWrite, FilterType = FilterType.Or };
        return Result(mutationType, data, TableFilter.CombineAnd(filter!, after));
    }

    // A row only an insert-only alternative admits names a parent the claims do not hold. Its
    // policy-write-scope judges it here, before the tenant foreign-key check and the INSERT: those
    // answer an existing parent and a missing one differently, and a caller with no right to
    // either must not learn which it named. A scoped column the caller left out is NULL and
    // matches no term, so leaving one out does not skip this; only a column the server or the
    // database still fills leaves the row to the check after the INSERT, which always runs.
    private static async ValueTask<bool> OutOfWriteScopeAsync(
        IDbTable table, IReadOnlyDictionary<string, object?> data, MutationTransformContext context)
    {
        // No connection or dialect: the write scope itself refuses the write, at the chain's end.
        if (context.Connection is null || context.Dialect is null || !Auth.WriteScope.Binds(table, context.UserContext)
            || Auth.WriteScope.Resolve(context.Model, table).Any(term =>
                !data.ContainsKey(term.Column.DbName) && IsFilledLater(table, term.Column)))
            return false;
        var scope = await WriteScopeGuard.EvaluateAsync(table, MutationType.Insert, data, null, context);
        return !await scope.InsertCheck!.ProposedRowInScopeAsync(data);
    }

    // Whether an insert that omits the column may still store a value in it: the database's own
    // (default, identity, computed), an audit or host stamp, or the pinned tenant. A trigger's is
    // not known here.
    private static bool IsFilledLater(IDbTable table, ColumnDto column)
        => column.HasDefault || column.IsIdentity || column.IsComputed
           || MetadataKeys.AutoPopulate.IsServerStamped(column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker))
           || string.Equals(table.GetMetadataValue(MetadataKeys.Security.TenantFilter)?.Trim(), column.DbName, StringComparison.OrdinalIgnoreCase);

    // Claims are coerced to the column's type, but a written value may still arrive as text or
    // another numeric type; compare their text, as the tenant guard compares a captured tenant.
    // Null never matches.
    private static bool SameValue(object? claim, object? written)
        => claim is not null && written is not null
           && string.Equals(Convert.ToString(claim, System.Globalization.CultureInfo.InvariantCulture),
               Convert.ToString(written, System.Globalization.CultureInfo.InvariantCulture),
               StringComparison.OrdinalIgnoreCase);

    private static MutationTransformResult Result(
        MutationType mutationType, Dictionary<string, object?> data, TableFilter? filter)
        => new()
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = filter,
        };

    // The table's write-scope-message when it has one: the refusal is the row scope's alone.
    private static MutationTransformResult Denied(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data)
        => new()
        {
            MutationType = mutationType,
            Data = data,
            Errors = new[] { Auth.WriteScope.RefusalFor(table, OutOfScopeMessage) },
            ErrorCode = BifrostExecutionError.AccessDeniedCode,
        };
}
