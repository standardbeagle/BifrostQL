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

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var fullTableName = $"{table.TableSchema}.{table.DbName}";
        var mappings = AutoFilterTransformer.ParseMappings(
            table.Metadata[AutoFilterTransformer.MetadataKey]!.ToString()!, fullTableName);
        // Built first: it checks every column and claim, and fails closed on a missing claim.
        var filter = AutoFilterTransformer.CallerFilter(context.Model, table, context.UserContext);

        if (mutationType == MutationType.Delete)
            return Result(mutationType, data, filter);

        var shaped = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            var values = AutoFilterTransformer.ClaimValues(context.Model, table, context.UserContext, mapping, fullTableName);
            var allowed = values ?? new List<object?>
            {
                AutoFilterTransformer.ScalarClaimValue(context.Model, table, context.UserContext, mapping),
            };
            if (shaped.TryGetValue(mapping.Column, out var written))
            {
                if (!allowed.Any(v => SameValue(v, written)))
                    return Denied(mutationType, data);
            }
            else if (mutationType == MutationType.Insert)
            {
                if (values is not null)
                    return Denied(mutationType, data);
                shaped[table.ColumnLookup[mapping.Column].ColumnName] = allowed[0];
            }
        }

        return Result(mutationType, mutationType == MutationType.Insert ? shaped : data,
            mutationType == MutationType.Update ? filter : null);
    }

    // Claims are coerced to the column's type, but a written value may still arrive as text or
    // another numeric type; compare their text, as the tenant guard compares a captured tenant.
    // Null never matches.
    private static bool SameValue(object? claim, object? written)
        => claim is not null && written is not null
           && string.Equals(Convert.ToString(claim, System.Globalization.CultureInfo.InvariantCulture),
               Convert.ToString(written, System.Globalization.CultureInfo.InvariantCulture),
               StringComparison.OrdinalIgnoreCase);

    private static ValueTask<MutationTransformResult> Result(
        MutationType mutationType, Dictionary<string, object?> data, TableFilter? filter)
        => ValueTask.FromResult(new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            AdditionalFilter = filter,
        });

    private static ValueTask<MutationTransformResult> Denied(MutationType mutationType, Dictionary<string, object?> data)
        => ValueTask.FromResult(new MutationTransformResult
        {
            MutationType = mutationType,
            Data = data,
            Errors = new[] { OutOfScopeMessage },
            ErrorCode = BifrostExecutionError.AccessDeniedCode,
        });
}
