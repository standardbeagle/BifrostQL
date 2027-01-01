using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Auth;

/// <summary>
/// Parses a <see cref="TablePolicy"/> from table metadata. Follows the simple
/// per-table metadata-read pattern used by <c>TenantFilterTransformer</c> rather
/// than the multi-table collector pattern used for EAV — a table's policy is
/// fully described by its own metadata, so no cross-table resolution is needed.
/// </summary>
public static class PolicyConfigCollector
{
    // Memoized per table. TablePolicy is an immutable record, so one instance is shared.
    // IDbTable.Metadata is mutable (hosts and tests set policy keys after the model loads),
    // so the memo is keyed on MetadataDictionary.Version: any metadata write recomputes,
    // and a policy from before a row-scope or deny write is never served.
    private static readonly MetadataMemo<TablePolicy> Memo = new();

    /// <summary>
    /// Builds the policy for a single table. Returns <see cref="TablePolicy.None"/>
    /// when the table carries no policy metadata and the model default is allow, unless the
    /// table is a link object (<c>link-read</c>): that one is closed until its lines open it.
    /// </summary>
    public static TablePolicy FromTable(IDbTable table)
    {
        if (table is null)
            throw new ArgumentNullException(nameof(table));

        return Memo.GetOrCompute(table, null, null, () => BuildPolicy(table, string.Equals(
            table.GetMetadataValue(MetadataKeys.Policy.Default), "deny", StringComparison.OrdinalIgnoreCase)));
    }

    private static TablePolicy BuildPolicy(IDbTable table, bool denyByDefault)
    {
        var actionsRaw = table.GetMetadataValue(MetadataKeys.Policy.Actions);
        var readDenyRaw = table.GetMetadataValue(MetadataKeys.Policy.ReadDeny);
        var readDenyRolesRaw = table.GetMetadataValue(MetadataKeys.Policy.ReadDenyRoles);
        var writeDenyRaw = table.GetMetadataValue(MetadataKeys.Policy.WriteDeny);
        var writeDenyRolesRaw = table.GetMetadataValue(MetadataKeys.Policy.WriteDenyRoles);
        var rowScopeRaw = table.GetMetadataValue(MetadataKeys.Policy.RowScope);
        var rowScopeRolesRaw = table.GetMetadataValue(MetadataKeys.Policy.RowScopeRoles);
        var rowScopeExemptRaw = table.GetMetadataValue(MetadataKeys.Policy.RowScopeExempt);
        var writeRequires = CollectWriteRequires(table);
        var writableValues = CollectWritableValues(table);
        var readRequires = CollectReadRequires(table);
        var columnDenyModes = CollectColumnDenyModes(table);
        var tableDenyModeRaw = table.GetMetadataValue(MetadataKeys.Policy.DenyMode);
        var selfDenyRaw = table.GetMetadataValue(MetadataKeys.Policy.SelfDeny);
        var selfColumn = table.GetMetadataValue(MetadataKeys.Policy.SelfColumn);
        if (string.IsNullOrWhiteSpace(selfDenyRaw)) selfDenyRaw = null;

        var hasAny =
            !string.IsNullOrWhiteSpace(actionsRaw) ||
            !string.IsNullOrWhiteSpace(readDenyRaw) ||
            !string.IsNullOrWhiteSpace(writeDenyRaw) ||
            writeRequires.Count > 0 ||
            writableValues.Count > 0 ||
            readRequires.Count > 0 ||
            !string.IsNullOrWhiteSpace(rowScopeRaw) ||
            selfDenyRaw is not null;

        var adminRole = AdminRoleOf(table);
        // A link object (link-read) is closed to signed-in callers unless its own lines open
        // it, whatever the model's default: with none it carries an empty-actions policy, which
        // the evaluator refuses to every caller, the admin role included (X-26).
        var isLinkObject = !string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Security.LinkRead));
        if (!hasAny)
            return denyByDefault || isLinkObject
                ? new TablePolicy(forceHasPolicy: true) { AdminRole = adminRole, IsLinkObject = isLinkObject }
                : TablePolicy.None;

        return new TablePolicy(
            actionGrants: ParseActions(actionsRaw),
            readDenyColumns: SplitList(readDenyRaw),
            writeDenyColumns: SplitList(writeDenyRaw),
            rowScopeExpression: rowScopeRaw,
            rowScopeRoles: SplitList(rowScopeRolesRaw),
            rowScopeExemptGrants: SplitList(rowScopeExemptRaw),
            readDenyRoles: SplitList(readDenyRolesRaw),
            writeDenyRoles: SplitList(writeDenyRolesRaw),
            writeRequires: writeRequires.Count > 0 ? writeRequires : null,
            writableValues: writableValues.Count > 0 ? writableValues : null,
            readRequires: readRequires.Count > 0 ? readRequires : null,
            columnDenyModes: columnDenyModes.Count > 0 ? columnDenyModes : null,
            tableDenyMode: string.IsNullOrWhiteSpace(tableDenyModeRaw)
                ? null
                : NormalizeDenyMode(tableDenyModeRaw),
            selfDenyColumns: SplitList(selfDenyRaw),
            selfColumn: selfColumn)
        {
            AdminRole = adminRole,
            IsLinkObject = isLinkObject,
        };
    }

    /// <summary>
    /// The admin role in force on <paramref name="table"/>: the model's
    /// <c>:root { policy-admin-role }</c>, stamped onto every table at load. Null when the
    /// model names none. For a check that needs the role without a whole policy.
    /// </summary>
    public static string? AdminRoleOf(IDbTable table)
    {
        if (table is null) throw new ArgumentNullException(nameof(table));
        return NormalizeAdminRole(table.GetMetadataValue(MetadataKeys.Policy.AdminRole));
    }

    /// <summary>
    /// The admin role a <c>policy-admin-role</c> value names, trimmed; null for an absent
    /// or blank value, which names no role.
    /// </summary>
    public static string? NormalizeAdminRole(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    /// <summary>
    /// Collects the column-selector <c>read-requires</c> grants
    /// (<c>public.members.cost_rate { read-requires: rates.view_cost }</c>) into a
    /// column → grants map keyed by the column's DB name. A column whose
    /// selector value parses to no grants is kept with an EMPTY set — fail
    /// closed: no caller can satisfy it.
    /// </summary>
    private static Dictionary<string, IEnumerable<string>> CollectReadRequires(IDbTable table)
    {
        var result = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
        {
            var raw = column.GetMetadataValue(MetadataKeys.Policy.ReadRequires);
            if (raw is null)
                continue;
            result[column.DbName] = SplitList(raw).ToArray();
        }
        return result;
    }

    /// <summary>
    /// Collects per-column <c>deny-mode</c> overrides (normalized lowercase).
    /// The closed grammar (null|refuse) is enforced at model load by
    /// <c>ModelConfigValidator</c>; an unrecognized value that somehow reaches
    /// the collector is treated as <c>refuse</c> — fail closed.
    /// </summary>
    private static Dictionary<string, string> CollectColumnDenyModes(IDbTable table)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
        {
            var raw = column.GetMetadataValue(MetadataKeys.Policy.DenyMode);
            if (raw is null)
                continue;
            result[column.DbName] = NormalizeDenyMode(raw);
        }
        return result;
    }

    /// <summary>
    /// Normalizes a <c>deny-mode</c> value. Shared by the collector and the
    /// load-time validator so both parse with the SAME rule. Throws on any
    /// value outside the closed grammar — a typo must fail load, never read as
    /// a mode.
    /// </summary>
    public static string NormalizeDenyMode(string raw)
    {
        var mode = StringNormalizer.Normalize(raw);
        if (mode is "null" or "refuse")
            return mode;
        throw new InvalidOperationException(
            $"Unknown deny-mode '{raw}'. Valid modes: null, refuse.");
    }

    /// <summary>
    /// Collects the column-selector <c>write-requires</c> grants
    /// (<c>public.users.cost_rate { write-requires: team.manage }</c>) into a
    /// column → grants map keyed by the column's DB name. A column whose
    /// selector value parses to no grants is kept with an EMPTY set — fail
    /// closed: no caller can satisfy it.
    /// </summary>
    private static Dictionary<string, IEnumerable<string>> CollectWriteRequires(IDbTable table)
    {
        var result = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
        {
            var raw = column.GetMetadataValue(MetadataKeys.Policy.WriteRequires);
            if (raw is null)
                continue;
            result[column.DbName] = SplitList(raw).ToArray();
        }
        return result;
    }

    private static Dictionary<string, IEnumerable<string>> CollectWritableValues(IDbTable table)
    {
        var result = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
        {
            var raw = column.GetMetadataValue(MetadataKeys.Policy.WritableValues);
            if (raw is not null)
                result[column.DbName] = SplitList(raw).ToArray();
        }
        return result;
    }

    /// <summary>
    /// The one reading of <c>:root { policy-extra-grants: … }</c>
    /// (<see cref="MetadataKeys.Policy.ExtraGrants"/>): grant names used only outside policy
    /// metadata (in SQL or server code), split like every other grant list
    /// (<see cref="SplitList"/>). Empty when the key is absent. Throws
    /// <see cref="InvalidOperationException"/> for a list naming no grant, as
    /// <c>policy-row-scope-exempt</c> and <c>policy-write-scope-exempt</c> are refused;
    /// ModelConfigValidator calls this at load.
    /// </summary>
    public static IReadOnlyList<string> ExtraGrants(IDbModel model)
    {
        if (model.GetMetadataValue(MetadataKeys.Policy.ExtraGrants) is not { } raw)
            return Array.Empty<string>();
        var grants = SplitList(raw).ToArray();
        if (grants.Length == 0)
            throw new InvalidOperationException(
                $"{MetadataKeys.Policy.ExtraGrants} must contain comma-separated grant names");
        return grants;
    }

    /// <summary>
    /// Every grant name referenced anywhere in the model's policy metadata (E18):
    /// action brackets, read/write deny roles, row-scope roles and exemptions, write-scope
    /// exemptions,
    /// per-column read/write-requires, and the model's <c>policy-extra-grants</c>. Sorted (ordinal-ignore-case) and de-duplicated —
    /// the catalogue an app's profile editor lists. A table whose policy cannot be
    /// parsed contributes nothing: the load-time validator already refuses such a
    /// model, so the catalogue never throws.
    /// </summary>
    public static IReadOnlyList<string> ReferencedGrants(IDbModel model)
    {
        if (model is null) throw new ArgumentNullException(nameof(model));

        var grants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in model.Tables)
        {
            TablePolicy policy;
            try
            {
                policy = FromTable(table);
            }
            catch
            {
                continue;
            }

            void AddAll(IEnumerable<string> names)
            {
                foreach (var name in names)
                    grants.Add(name);
            }

            foreach (var set in policy.AllowedActions.Values) AddAll(set);
            AddAll(policy.ReadDenyRoles);
            AddAll(policy.WriteDenyRoles);
            AddAll(policy.RowScopeRoles);
            AddAll(policy.RowScopeExemptGrants);
            AddAll(WriteScope.ExemptGrants(table));
            foreach (var set in policy.ReadRequires.Values) AddAll(set);
            foreach (var set in policy.WriteRequires.Values) AddAll(set);
        }
        try
        {
            foreach (var name in ExtraGrants(model))
                grants.Add(name);
        }
        catch (InvalidOperationException)
        {
            // Refused at model load; the catalogue never throws.
        }
        return grants.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The one reading of <c>policy-actions</c>: each allowed action with its grants (none = any caller).</summary>
    internal static Dictionary<PolicyAction, IEnumerable<string>> ParseActions(string? raw)
    {
        var result = new Dictionary<PolicyAction, IEnumerable<string>>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        // Bracket-aware top-level split: commas inside a grant bracket
        // (delete[projects.manage,invoices.manage]) do not split the token.
        foreach (var token in BracketGrammar.SplitTopLevel(raw, ',', () => MalformedBracket(raw)))
        {
            var (name, bracket) = BracketGrammar.SplitOptionalBracket(token, () => MalformedBracket(token));
            if (!Enum.TryParse<PolicyAction>(name, ignoreCase: true, out var action))
            {
                // Fail fast on an unrecognized action token. Silently dropping it is a
                // fail-OPEN hazard: if `policy-actions` is the only policy metadata on a
                // table and every token is a typo, the resulting empty allow-list makes
                // TablePolicy.HasPolicy false, which the evaluator treats as "no policy
                // = unrestricted" — the intended lockdown silently becomes allow-all.
                throw new InvalidOperationException(
                    $"Unknown policy action '{name}' in 'policy-actions'. " +
                    $"Valid actions: {string.Join(", ", Enum.GetNames<PolicyAction>())}.");
            }

            if (bracket is null)
            {
                result[action] = Array.Empty<string>();
                continue;
            }

            var grants = SplitList(bracket).ToArray();
            if (grants.Length == 0)
            {
                // A present-but-empty bracket (`delete[]`) must not degrade to
                // UNCONDITIONAL (an empty grant set) — that is a fail-open typo.
                throw MalformedBracket(token);
            }
            result[action] = grants;
        }
        return result;
    }

    /// <summary>A valid <c>policy-actions</c> value with only the entries of <paramref name="kept"/>, grants included.</summary>
    internal static string KeepActions(string raw, IReadOnlyCollection<PolicyAction> kept) =>
        string.Join(",", BracketGrammar.SplitTopLevel(raw, ',', () => MalformedBracket(raw)).Where(token => ParseActions(token).Keys.Any(kept.Contains)));

    private static InvalidOperationException MalformedBracket(string token) => new(
        $"Malformed bracket in 'policy-actions' token '{token}'. " +
        $"Valid actions: {string.Join(", ", Enum.GetNames<PolicyAction>())}, " +
        "each optionally followed by one [grant,list] bracket.");

    /// <summary>The grant-list split of a [grant,list] bracket; shared with server operations.</summary>
    internal static IEnumerable<string> SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
