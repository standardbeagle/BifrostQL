using System.Collections;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Injects automatic filters based on arbitrary user claim-to-column mappings.
///
/// Configuration via table metadata (multiple filters supported):
///   "dbo.orders { auto-filter: org_id:organization_id }"
///   "dbo.orders { auto-filter: org_id:organization_id,region_id:user_region }"
///   "dbo.time_entries { auto-filter: person_id:visible_person_ids | project_id:managed_project_ids }"
///
/// Each mapping is "column:claim" where:
///   - column: the database column to filter on
///   - claim: the key to look up in UserContext
///
/// Comma-separated mappings AND together. <c>|</c> separates ALTERNATIVES: a row is in scope
/// when every mapping of at least one alternative holds (<c>a:x,b:y | c:z</c> is
/// <c>(a AND b) OR c</c>). Every claim the value names must be present: a missing or null claim
/// in any alternative fails the whole filter closed (ACCESS_DENIED) rather than dropping that
/// alternative, so a mis-provisioned identity is refused instead of silently narrowed. To grant
/// nothing through one alternative, the identity carries an empty array for its claim.
///
/// Admin bypass via model metadata:
///   "BifrostQL:Metadata { auto-filter-bypass-role: admin }"
///
/// When configured, the bypass role is checked against UserContext["roles"].
/// If the user has the bypass role, auto-filters are skipped.
///
/// Array claim values produce IN filters instead of equality filters. A present but empty
/// array claim (the caller is scoped to no values) produces an IN over no values, which
/// renders as the constant predicate <c>1 = 0</c> on every dialect: the read returns no rows
/// and an UPDATE or DELETE reaches none. A missing or null claim still fails closed.
///
/// Claim values are coerced to the column's type (<see cref="ContextValueCoercer"/>, the
/// same conversion tenant-filter uses); a value that cannot be coerced is refused with
/// ACCESS_DENIED.
///
/// Writes are scoped by <see cref="AutoFilterMutationTransformer"/> with the same predicate
/// and the same bypass role.
/// </summary>
public sealed class AutoFilterTransformer : IFilterTransformer, IModuleNamed
{
    public const string MetadataKey = MetadataKeys.Security.AutoFilter;
    public const string BypassRoleMetadataKey = MetadataKeys.Security.AutoFilterBypassRole;
    public const string RolesContextKey = "roles";

    public string ModuleName => MetadataKeys.Security.AutoFilter;

    // Security: runs at priority 1, right after tenant filter (priority 0)
    public int Priority => 1;

    public bool AppliesTo(IDbTable table, QueryTransformContext context)
    {
        if (!table.Metadata.TryGetValue(MetadataKey, out var val) || val == null)
            return false;

        var mappingStr = val.ToString();
        if (string.IsNullOrWhiteSpace(mappingStr))
            return false;

        if (HasBypassRole(context.Model, context.UserContext))
            return false;

        return true;
    }

    public TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context)
        => CallerFilter(context.Model, table, context.UserContext);

    /// <summary>
    /// The row filter the table's <c>auto-filter</c> mappings put on this caller, shared by
    /// reads and writes. Fail-closed: a missing or null claim throws an access denial; an empty
    /// array claim yields a filter that matches no rows.
    /// </summary>
    internal static TableFilter? CallerFilter(IDbModel model, IDbTable table, IDictionary<string, object?> userContext)
    {
        var mappingStr = table.Metadata[MetadataKey]?.ToString();
        if (string.IsNullOrWhiteSpace(mappingStr))
            return null;

        var fullTableName = $"{table.TableSchema}.{table.DbName}";
        // Every alternative is built before any is combined, so a missing claim in ANY of them
        // throws: the fail-closed reading of an alternative whose identity is absent.
        var alternatives = ParseAlternatives(mappingStr, fullTableName)
            .Select(alternative => AllOf(model, table, userContext, alternative, fullTableName))
            .ToList();
        return alternatives.Count == 1
            ? alternatives[0]
            : new TableFilter { Or = alternatives, FilterType = FilterType.Or };
    }

    /// <summary>The AND of <paramref name="mappings"/>' predicates for this caller.</summary>
    internal static TableFilter AllOf(
        IDbModel model, IDbTable table, IDictionary<string, object?> userContext,
        IReadOnlyList<AutoFilterMapping> mappings, string fullTableName)
    {
        TableFilter? combined = null;
        foreach (var mapping in mappings)
        {
            var filter = CreateFilterForMapping(model, table, userContext, mapping, fullTableName);
            combined = combined == null
                ? filter
                : new TableFilter
                {
                    And = new List<TableFilter> { combined, filter },
                    FilterType = FilterType.And,
                };
        }
        return combined!;
    }

    private static TableFilter CreateFilterForMapping(
        IDbModel model,
        IDbTable table,
        IDictionary<string, object?> userContext,
        AutoFilterMapping mapping,
        string fullTableName)
    {
        // Verify the column exists
        if (!table.ColumnLookup.ContainsKey(mapping.Column))
        {
            throw new BifrostExecutionError(
                $"Auto-filter column '{mapping.Column}' not found in table '{fullTableName}'.");
        }

        var values = ClaimValues(model, table, userContext, mapping, fullTableName);
        if (values is null)
            return TableFilterFactory.Equals(table, mapping.Column,
                ScalarClaimValue(model, table, userContext, mapping));
        return TableFilterFactory.In(table, mapping.Column, values);
    }

    /// <summary>
    /// The claim's values for <paramref name="mapping"/>, coerced to the column's type: null for
    /// a scalar claim (read it with <see cref="ScalarClaimValue"/>), the list for an array claim.
    /// Fail-closed: a missing or null claim, a null element, or a value that cannot be coerced
    /// throws an access denial. A present, empty array claim returns an empty list: the caller
    /// is scoped to no values, so the IN filter built from it matches no rows (and no value is
    /// inside it for a write).
    /// </summary>
    internal static List<object?>? ClaimValues(
        IDbModel model, IDbTable table,
        IDictionary<string, object?> userContext, AutoFilterMapping mapping, string fullTableName)
    {
        // Get claim value from user context. A missing/null claim is a
        // fail-closed access denial (the caller lacks the identity this filter
        // scopes on), not a server fault — tag it so per-table skippers such as
        // bifrost_search treat it like tenant/policy denial rather than a hard
        // error. Metadata-shape faults below (unknown column, bad mapping) stay
        // untagged so they propagate as the misconfiguration they are.
        if (!userContext.TryGetValue(mapping.Claim, out var claimValue))
        {
            throw new BifrostExecutionError(
                $"Auto-filter claim '{mapping.Claim}' required but not found in user context " +
                $"for column '{mapping.Column}' on table '{fullTableName}'.")
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        if (claimValue == null)
        {
            throw new BifrostExecutionError(
                $"Auto-filter claim '{mapping.Claim}' cannot be null " +
                $"for column '{mapping.Column}' on table '{fullTableName}'.")
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        // Array claims produce IN filters
        if (IsArrayClaim(claimValue))
        {
            // An empty array is a scope of no values, not a missing identity: it falls
            // through to an empty list, and TableFilter.BuildInList renders an IN over no
            // values as the constant `1 = 0` (never `IN ()`, which no dialect parses).
            var values = ToObjectList(claimValue);
            // Each element is coerced to the column's type like a tenant claim: an
            // uncoercible element (or a null one) is an access denial, not a bound
            // parameter of the wrong type.
            var coerced = new List<object?>(values.Count);
            foreach (var value in values)
            {
                if (value is null)
                    throw new BifrostExecutionError(
                        $"Auto-filter claim '{mapping.Claim}' cannot contain null " +
                        $"for column '{mapping.Column}' on table '{fullTableName}'.")
                    { ErrorCode = BifrostExecutionError.AccessDeniedCode };
                coerced.Add(ContextValueCoercer.Coerce(model.TypeMapper, table, mapping.Column, value));
            }
            return coerced;
        }

        return null;
    }

    /// <summary>
    /// A scalar claim's value coerced to the column's type. Call after <see cref="ClaimValues"/>
    /// returned null, which has already refused a missing or null claim.
    /// </summary>
    internal static object ScalarClaimValue(
        IDbModel model, IDbTable table, IDictionary<string, object?> userContext, AutoFilterMapping mapping)
        => ContextValueCoercer.Coerce(model.TypeMapper, table, mapping.Column, userContext[mapping.Claim]!);

    /// <summary>Whether the caller holds the model's <c>auto-filter-bypass-role</c>.</summary>
    internal static bool HasBypassRole(IDbModel model, IDictionary<string, object?> userContext)
    {
        if (!model.Metadata.TryGetValue(BypassRoleMetadataKey, out var bypassRole)
            || bypassRole is not string role
            || string.IsNullOrWhiteSpace(role))
        {
            return false;
        }

        if (!userContext.TryGetValue(RolesContextKey, out var rolesValue) || rolesValue == null)
            return false;

        if (rolesValue is string singleRole)
            return string.Equals(singleRole, role, StringComparison.OrdinalIgnoreCase);

        if (rolesValue is IEnumerable<string> roleList)
            return roleList.Any(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));

        if (IsArrayClaim(rolesValue))
        {
            var items = ToObjectList(rolesValue);
            return items.Any(r => string.Equals(r?.ToString(), role, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    /// <summary>
    /// Parses an <c>auto-filter</c> value into its alternatives (separated by <c>|</c>, ORed),
    /// each a list of <c>column:claim</c> mappings (separated by <c>,</c>, ANDed). The one parser:
    /// the read filter, the write guard, the model-load validator and the claim-key collector
    /// all call it. An empty alternative (<c>a:x |</c>) or mapping is refused.
    /// </summary>
    internal static List<List<AutoFilterMapping>> ParseAlternatives(string value, string fullTableName)
    {
        var alternatives = new List<List<AutoFilterMapping>>();
        foreach (var alternative in value.Split('|', StringSplitOptions.TrimEntries))
        {
            if (alternative.Length == 0)
                throw new BifrostExecutionError(
                    $"Invalid auto-filter '{value}' on table '{fullTableName}': an alternative between '|' separators is empty.");
            alternatives.Add(ParseMappings(alternative, fullTableName));
        }
        return alternatives;
    }

    private static List<AutoFilterMapping> ParseMappings(string mappingStr, string fullTableName)
    {
        var results = new List<AutoFilterMapping>();
        var parts = mappingStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var part in parts)
        {
            var colonIndex = part.IndexOf(':');
            if (colonIndex <= 0 || colonIndex >= part.Length - 1)
            {
                throw new BifrostExecutionError(
                    $"Invalid auto-filter mapping '{part}' on table '{fullTableName}'. " +
                    $"Expected format 'column:claim'.");
            }

            var column = part[..colonIndex].Trim();
            var claim = part[(colonIndex + 1)..].Trim();

            if (string.IsNullOrWhiteSpace(column) || string.IsNullOrWhiteSpace(claim))
            {
                throw new BifrostExecutionError(
                    $"Invalid auto-filter mapping '{part}' on table '{fullTableName}'. " +
                    $"Column and claim must not be empty.");
            }

            results.Add(new AutoFilterMapping(column, claim));
        }

        if (results.Count == 0)
        {
            throw new BifrostExecutionError(
                $"No valid auto-filter mappings found on table '{fullTableName}'.");
        }

        return results;
    }

    private static bool IsArrayClaim(object value)
    {
        return value is IEnumerable and not string;
    }

    private static List<object?> ToObjectList(object value)
    {
        if (value is IEnumerable<object?> objEnumerable)
            return objEnumerable.ToList();

        var result = new List<object?>();
        foreach (var item in (IEnumerable)value)
            result.Add(item);
        return result;
    }
}

internal readonly record struct AutoFilterMapping(string Column, string Claim);
