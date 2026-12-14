using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Auth;

/// <summary>
/// The four data-access actions an authorization policy can gate.
/// </summary>
public enum PolicyAction
{
    Read,
    Create,
    Update,
    Delete,
}

/// <summary>
/// The direction of a column access check: a column may be readable but not
/// writable (or vice versa).
/// </summary>
public enum PolicyDirection
{
    Read,
    Write,
}

/// <summary>
/// How a read of one column resolves for one caller.
/// </summary>
public enum ReadColumnDisposition
{
    /// <summary>The caller may read the value.</summary>
    Allow,

    /// <summary>
    /// The caller may NOT read the value; the selection succeeds with the
    /// column masked to null. Masked columns are still refused as filter,
    /// sort, and aggregate inputs (an ORDER BY oracle is still an oracle).
    /// </summary>
    Mask,

    /// <summary>The caller may NOT read the value; the query is rejected.</summary>
    Refuse,
}

/// <summary>
/// Result of a policy check. Carries the allow/deny verdict plus a
/// non-leaking human-readable reason when denied. The reason is deliberately
/// generic — it never names the table, column, or action involved, so it is
/// safe to surface to an unauthenticated caller.
/// </summary>
/// <param name="Allowed">True when the action is permitted.</param>
/// <param name="Reason">
/// A generic explanation when <paramref name="Allowed"/> is false; empty when allowed.
/// </param>
public sealed record PolicyDecision(bool Allowed, string Reason)
{
    /// <summary>A shared allow result.</summary>
    public static readonly PolicyDecision Allow = new(true, string.Empty);

    /// <summary>
    /// A shared deny result with a generic, non-leaking message. Used for every
    /// deny path so error output never reveals schema or data shape.
    /// </summary>
    public static readonly PolicyDecision Deny =
        new(false, "Access denied by authorization policy.");
}

/// <summary>
/// Pure-data authorization policy for a single table. Contains no behavior and
/// no dependency on Server or ASP.NET — it is produced by
/// <see cref="PolicyConfigCollector"/> from table metadata and consumed by the
/// stateless <see cref="PolicyEvaluator"/>.
///
/// Absent-policy default: a table with no policy metadata yields
/// <see cref="None"/>, whose <see cref="HasPolicy"/> is false. The evaluator
/// treats <see cref="None"/> as "no restriction" — the policy engine is opt-in,
/// matching how the tenant-filter and soft-delete modules behave when their
/// metadata is absent. Tables that need lockdown must declare a policy.
/// </summary>
public sealed record TablePolicy
{
    /// <summary>
    /// Sentinel for a table with no policy metadata. The evaluator allows all
    /// actions and columns for this value (documented opt-in default).
    /// </summary>
    public static readonly TablePolicy None = new();

    /// <summary>
    /// Actions explicitly permitted by this policy, mapped to the grants the
    /// caller must hold for that action. An EMPTY grant set means the action is
    /// unconditional (no <c>[...]</c> brackets in <c>policy-actions</c>) — any
    /// caller who passes the rest of the policy may perform it. A non-empty set
    /// requires the caller to hold ANY listed grant (the admin bypass covers
    /// this grant requirement only, never an absent action — D7).
    /// </summary>
    public IReadOnlyDictionary<PolicyAction, IReadOnlySet<string>> AllowedActions { get; }

    /// <summary>Columns that may not be read (case-insensitive match).</summary>
    public IReadOnlySet<string> ReadDenyColumns { get; }

    /// <summary>
    /// Optional set of role names the <see cref="ReadDenyColumns"/> list applies
    /// to (case-insensitive match). When empty, the read-deny columns are blocked
    /// for every non-admin caller. When non-empty, only a caller holding one of
    /// these roles is blocked from the read-deny columns — other non-admin
    /// callers may read them. This role-qualifies the column read deny so a
    /// finance field can be hidden from officer/member while remaining readable
    /// by finance_manager, mirroring <see cref="RowScopeRoles"/>.
    /// </summary>
    public IReadOnlySet<string> ReadDenyRoles { get; }

    /// <summary>Columns that may not be written (case-insensitive match).</summary>
    public IReadOnlySet<string> WriteDenyColumns { get; }

    /// <summary>
    /// Optional set of role names the <see cref="WriteDenyColumns"/> list applies
    /// to (case-insensitive match). When empty, the write-deny columns are blocked
    /// for every non-admin caller. When non-empty, only a caller holding one of
    /// these roles is blocked — other non-admin callers may write them. Mirrors
    /// <see cref="ReadDenyRoles"/>.
    /// </summary>
    public IReadOnlySet<string> WriteDenyRoles { get; }

    /// <summary>
    /// Per-column write grants (column name case-insensitive → grant names,
    /// case-insensitive). A column present here may be written only by a caller
    /// holding ANY of the listed grants; a caller holding none is denied.
    /// Collected from column-selector <c>write-requires</c> metadata. Never
    /// applies to DELETE — a delete carries no writable columns.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> WriteRequires { get; }

    public IReadOnlyDictionary<string, IReadOnlySet<string>> WritableValues { get; }

    /// <summary>
    /// Per-column read grants (column name case-insensitive → grant names,
    /// case-insensitive). A column present here may be read only by a caller
    /// holding ANY of the listed grants; a caller holding none is denied —
    /// MASKED to null by default, REFUSED when <c>deny-mode: refuse</c> applies.
    /// Collected from column-selector <c>read-requires</c> metadata.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ReadRequires { get; }

    /// <summary>
    /// Per-column <c>deny-mode</c> overrides (column name case-insensitive →
    /// normalized "null" or "refuse"). Collected from column-selector
    /// <c>deny-mode</c> metadata; wins over <see cref="TableDenyMode"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> ColumnDenyModes { get; }

    /// <summary>
    /// Table-level <c>deny-mode</c> default ("null" or "refuse"), or null when
    /// unset. Applies to every read-denied column without a
    /// <see cref="ColumnDenyModes"/> entry.
    /// </summary>
    public string? TableDenyMode { get; }

    /// <summary>
    /// Optional row-scope policy expression, stored verbatim. Compilation of this
    /// expression into a query filter is sub-task 2's responsibility; sub-task 1
    /// only parses and carries it.
    /// </summary>
    public string? RowScopeExpression { get; }

    /// <summary>
    /// Optional set of role names the <see cref="RowScopeExpression"/> applies to
    /// (case-insensitive match). When empty, the row scope applies to every
    /// non-admin caller. When non-empty, only a caller holding one of these roles
    /// is narrowed by the row-scope filter — other non-admin callers are left
    /// unscoped, so a tenant-scoped officer keeps full-table access while a
    /// member is constrained to their own rows.
    /// </summary>
    public IReadOnlySet<string> RowScopeRoles { get; }

    /// <summary>Grants that exempt a caller from row scope.</summary>
    public IReadOnlySet<string> RowScopeExemptGrants { get; }

    public IReadOnlySet<string> SelfDenyColumns { get; }
    public string SelfColumn { get; }

    /// <summary>
    /// True when this policy carries any configured restriction. False only for
    /// <see cref="None"/>.
    /// </summary>
    public bool HasPolicy { get; }

    /// <summary>
    /// The role whose holder bypasses this policy's grants: the model's
    /// <c>:root { policy-admin-role }</c>, which the model load stamps onto every table.
    /// Null when the model names none, and then no claim bypasses — a role spelled
    /// <c>admin</c> is an ordinary grant. Not a restriction, so it leaves
    /// <see cref="HasPolicy"/> alone.
    /// </summary>
    public string? AdminRole { get; init; }

    /// <summary>
    /// True when the table is a link object (<c>link-read</c>). A signed-in caller reaches a
    /// link object only through the actions its own <c>policy-actions</c> lists: the
    /// empty-actions admin bypass does not apply (<see cref="PolicyEvaluator.CanAct(TablePolicy, PolicyAction, AppIdentity)"/>),
    /// so the admin role does not read every account's link rows. Not a restriction on its own;
    /// <see cref="PolicyConfigCollector"/> forces <see cref="HasPolicy"/> for a link object.
    /// </summary>
    public bool IsLinkObject { get; init; }

    /// <summary>
    /// Creates a table policy. <paramref name="allowedActions"/> names
    /// unconditional actions (empty grant sets); <paramref name="actionGrants"/>
    /// carries the bracketed grant lists — the two are merged into one map.
    /// All collection arguments are normalized to non-null sets; column
    /// matching is case-insensitive.
    /// </summary>
    public TablePolicy(
        IEnumerable<PolicyAction>? allowedActions = null,
        IReadOnlyDictionary<PolicyAction, IEnumerable<string>>? actionGrants = null,
        IEnumerable<string>? readDenyColumns = null,
        IEnumerable<string>? writeDenyColumns = null,
        string? rowScopeExpression = null,
        IEnumerable<string>? rowScopeRoles = null,
        IEnumerable<string>? rowScopeExemptGrants = null,
        IEnumerable<string>? readDenyRoles = null,
        IEnumerable<string>? writeDenyRoles = null,
        IReadOnlyDictionary<string, IEnumerable<string>>? writeRequires = null,
        IReadOnlyDictionary<string, IEnumerable<string>>? writableValues = null,
        IReadOnlyDictionary<string, IEnumerable<string>>? readRequires = null,
        IReadOnlyDictionary<string, string>? columnDenyModes = null,
        string? tableDenyMode = null,
        IEnumerable<string>? selfDenyColumns = null,
        string? selfColumn = null,
        bool forceHasPolicy = false)
    {
        AllowedActions = NormalizeAllowedActions(allowedActions, actionGrants);
        ReadDenyColumns = new HashSet<string>(
            readDenyColumns ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        ReadDenyRoles = new HashSet<string>(
            readDenyRoles ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        WriteDenyColumns = new HashSet<string>(
            writeDenyColumns ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        WriteDenyRoles = new HashSet<string>(
            writeDenyRoles ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        WriteRequires = NormalizeWriteRequires(writeRequires);
        WritableValues = NormalizeWriteRequires(writableValues);
        ReadRequires = NormalizeWriteRequires(readRequires);
        ColumnDenyModes = NormalizeDenyModes(columnDenyModes);
        TableDenyMode = string.IsNullOrWhiteSpace(tableDenyMode)
            ? null
            : StringNormalizer.Normalize(tableDenyMode);
        RowScopeExpression = string.IsNullOrWhiteSpace(rowScopeExpression)
            ? null
            : rowScopeExpression.Trim();
        RowScopeRoles = new HashSet<string>(
            rowScopeRoles ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        RowScopeExemptGrants = new HashSet<string>(
            rowScopeExemptGrants ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        SelfDenyColumns = new HashSet<string>(
            selfDenyColumns ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        // The self column defaults to the user-id context key whenever a self deny is
        // configured, so every reader (mutation transformer, row-capability provider,
        // validator) sees the same column without repeating the default.
        SelfColumn = !string.IsNullOrWhiteSpace(selfColumn)
            ? selfColumn.Trim()
            : SelfDenyColumns.Count > 0 ? MetadataKeys.Auth.DefaultUserIdContextKey : string.Empty;

        HasPolicy =
            AllowedActions.Count > 0 ||
            ReadDenyColumns.Count > 0 ||
            WriteDenyColumns.Count > 0 ||
            WriteRequires.Count > 0 ||
            WritableValues.Count > 0 ||
            ReadRequires.Count > 0 ||
            SelfDenyColumns.Count > 0 ||
            RowScopeExpression is not null || forceHasPolicy;
    }

    private static IReadOnlyDictionary<PolicyAction, IReadOnlySet<string>> NormalizeAllowedActions(
        IEnumerable<PolicyAction>? allowedActions,
        IReadOnlyDictionary<PolicyAction, IEnumerable<string>>? actionGrants)
    {
        var result = new Dictionary<PolicyAction, IReadOnlySet<string>>();
        if (allowedActions is not null)
        {
            foreach (var action in allowedActions)
                result[action] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        if (actionGrants is not null)
        {
            foreach (var (action, grants) in actionGrants)
            {
                result[action] = new HashSet<string>(
                    grants ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            }
        }
        return result;
    }

    private static IReadOnlyDictionary<string, string> NormalizeDenyModes(
        IReadOnlyDictionary<string, string>? columnDenyModes)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (columnDenyModes is null)
            return result;
        foreach (var (column, mode) in columnDenyModes)
        {
            if (string.IsNullOrWhiteSpace(column) || string.IsNullOrWhiteSpace(mode))
                continue;
            result[column.Trim()] = StringNormalizer.Normalize(mode);
        }
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> NormalizeWriteRequires(
        IReadOnlyDictionary<string, IEnumerable<string>>? writeRequires)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        if (writeRequires is null)
            return result;
        foreach (var (column, grants) in writeRequires)
        {
            if (string.IsNullOrWhiteSpace(column))
                continue;
            // An empty grant list gates the column for EVERY non-admin caller
            // (fail closed): no grant can satisfy it.
            result[column.Trim()] = new HashSet<string>(
                grants ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }
}
