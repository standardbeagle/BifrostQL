using BifrostQL.Core.Model;

namespace BifrostQL.Core.Auth;

/// <summary>
/// Stateless evaluator for the server-side authorization policy engine. Given a
/// <see cref="TablePolicy"/> and an <see cref="AppIdentity"/>, answers whether a
/// table action or column access is permitted.
///
/// No I/O, no mutable state — safe to share as a singleton.
///
/// Decision rules (in order):
///   1. Absent policy — <see cref="TablePolicy.None"/> (a table with no policy
///      metadata) imposes no restriction. This opt-in default mirrors the
///      tenant-filter and soft-delete modules: no metadata means no gating.
///   2. An action the allow-list omits is denied for everyone — admins
///      included — when the policy lists any actions at all (D7). The engine's
///      own unforgeable identity is the one exception: its audit writes pass.
///   3. Admin bypass — an identity holding the policy's admin role
///      (<see cref="TablePolicy.AdminRole"/>, the model's
///      <c>:root { policy-admin-role }</c>; none when the model names none), or the
///      engine's own unforgeable identity, passes any listed action's GRANT
///      requirement (and every check of an empty-actions policy).
///   4. Otherwise the action's grant set applies: empty = unconditional,
///      non-empty = the caller must hold ANY listed grant.
///
/// Deny results carry only the generic <see cref="PolicyDecision.Deny"/> message,
/// which never names the table, column, or action — error output cannot be used
/// to probe the schema.
/// </summary>
public sealed class PolicyEvaluator
{
    /// <summary>
    /// The admin role <paramref name="model"/> declares in <c>:root { policy-admin-role }</c>,
    /// or null when it names none. For checks with no table policy to read it from (server
    /// operations, the schema listing); a table's own policy carries the same value.
    /// </summary>
    public static string? AdminRoleOf(IDbModel model)
    {
        if (model is null) throw new ArgumentNullException(nameof(model));
        return PolicyConfigCollector.NormalizeAdminRole(model.GetMetadataValue(MetadataKeys.Policy.AdminRole));
    }

    /// <summary>
    /// Answers whether <paramref name="identity"/> may perform
    /// <paramref name="action"/> on a table governed by <paramref name="policy"/>.
    ///
    /// D7: the admin bypass covers the GRANT requirement only, never an absent
    /// action. A policy that lists any actions refuses an unlisted action to
    /// admins too — the allow-list is a product surface. An empty-actions
    /// policy (deny columns only, or <c>policy-default: deny</c>) keeps the
    /// historical admin behavior so the mutation transformer's admin probe
    /// keeps working, except on a link object (<see cref="TablePolicy.IsLinkObject"/>),
    /// where an unlisted action is refused to admins too. The engine identity passes an unlisted action, so an
    /// <c>audit_log { policy-actions: read }</c> table still records the engine's
    /// audit rows. For a listed action, an admin always passes; a non-admin
    /// passes when the action's grant set is empty (unconditional) or the
    /// caller holds ANY listed grant.
    /// </summary>
    public PolicyDecision CanAct(TablePolicy policy, PolicyAction action, AppIdentity identity)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (identity is null) throw new ArgumentNullException(nameof(identity));

        // Opt-in default: a table with no policy metadata is unrestricted.
        if (!policy.HasPolicy)
            return PolicyDecision.Allow;

        var isAdmin = IsAdmin(policy, identity);
        if (!policy.AllowedActions.TryGetValue(action, out var requiredGrants))
        {
            // An unlisted action is denied for every caller when the policy lists
            // any actions at all (D7); only the empty-actions policy keeps the
            // admin bypass. The engine's own bookkeeping writes (the transition and
            // workflow audit rows) still pass: `policy-actions: read` on audit_log
            // keeps clients from writing audit rows, not the engine. The engine
            // identity comes only from the internal EngineMarker, never a claim.
            // A link object never takes that bypass (X-26): its rows are every account's
            // links, so only an action its own policy-actions lists opens it.
            return (isAdmin && policy.AllowedActions.Count == 0 && !policy.IsLinkObject) || identity.IsEngine
                ? PolicyDecision.Allow
                : PolicyDecision.Deny;
        }

        return HoldsAnyGrant(identity, requiredGrants, policy.AdminRole)
            ? PolicyDecision.Allow
            : PolicyDecision.Deny;
    }

    /// <summary>
    /// The one grant rule for a <c>[grant,list]</c> bracket: an empty list admits everyone,
    /// <paramref name="adminRole"/> (none when null) is admitted, and otherwise the caller must hold at least one listed
    /// role or permission. Shared by table actions and server operations.
    /// </summary>
    public bool HoldsAnyGrant(AppIdentity identity, IReadOnlyCollection<string> requiredGrants, string? adminRole)
    {
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        if (requiredGrants is null) throw new ArgumentNullException(nameof(requiredGrants));
        return requiredGrants.Count == 0 || IsAdmin(adminRole, identity) || identity.Grants.Any(requiredGrants.Contains);
    }

    public PolicyDecision CanAct(TablePolicy policy, PolicyAction action, AppIdentity identity, string requiredRole)
    {
        var policyDecision = CanAct(policy, action, identity);
        if (!policyDecision.Allowed || string.IsNullOrWhiteSpace(requiredRole)) return PolicyDecision.Deny;
        return identity.Grants.Contains(requiredRole)
            ? PolicyDecision.Allow : PolicyDecision.Deny;
    }

    /// <summary>
    /// Whether a non-admin write of <paramref name="column"/> is refused by its
    /// <see cref="TablePolicy.WriteRequires"/> grants: the column has them and the caller holds
    /// none. Never for a delete. Admin bypass is the caller's to apply (<see cref="IsColumnAllowed"/>).
    /// </summary>
    internal static bool LacksWriteGrant(TablePolicy policy, string column, AppIdentity identity, bool forDelete = false)
        => !forDelete && policy.WriteRequires.TryGetValue(column, out var requiredGrants)
           && !identity.Grants.Any(requiredGrants.Contains);

    /// <summary>
    /// Whether a non-admin write of <paramref name="column"/> is refused by the deny list
    /// (<see cref="TablePolicy.WriteDenyColumns"/>), role-qualified by
    /// <see cref="TablePolicy.WriteDenyRoles"/> when the policy names them, mirroring the read side.
    /// </summary>
    internal static bool WriteDenied(TablePolicy policy, string column, AppIdentity identity)
        => policy.WriteDenyColumns.Contains(column)
           && (policy.WriteDenyRoles.Count == 0 || identity.Grants.Any(policy.WriteDenyRoles.Contains));

    /// <summary>
    /// Answers whether <paramref name="identity"/> may access
    /// <paramref name="column"/> in the given <paramref name="direction"/> on a
    /// table governed by <paramref name="policy"/>.
    ///
    /// Write direction, in order:
    ///   1. <see cref="TablePolicy.WriteRequires"/> — a column gated by
    ///      <c>write-requires</c> is allowed when the caller holds ANY listed
    ///      grant, denied otherwise (an empty grant list denies every non-admin
    ///      caller). The check is presence-keyed: sending the column at all —
    ///      even with the currently stored value — is a write (E4).
    ///   2. <see cref="TablePolicy.WriteDenyColumns"/> — an unconditional deny
    ///      blocks every non-admin caller; a deny qualified by
    ///      <see cref="TablePolicy.WriteDenyRoles"/> blocks only callers holding
    ///      one of those roles.
    /// <paramref name="forDelete"/> exempts the write-requires gate only (E5):
    /// a delete carries no writable columns; action brackets gate the delete
    /// itself. The deny list still applies, preserving the pre-existing
    /// delete-data semantics.
    /// </summary>
    public PolicyDecision IsColumnAllowed(
        TablePolicy policy, string column, PolicyDirection direction, AppIdentity identity,
        bool forDelete = false)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        if (string.IsNullOrWhiteSpace(column))
            throw new ArgumentException("Column name is required.", nameof(column));

        if (IsAdmin(policy, identity))
            return PolicyDecision.Allow;

        // Opt-in default: a table with no policy metadata is unrestricted.
        if (!policy.HasPolicy)
            return PolicyDecision.Allow;

        if (direction == PolicyDirection.Write)
        {
            // A held write-requires grant does NOT override the deny list:
            // spec order is requires (allow if any held) THEN deny.
            return LacksWriteGrant(policy, column, identity, forDelete) || WriteDenied(policy, column, identity)
                ? PolicyDecision.Deny
                : PolicyDecision.Allow;
        }

        if (!policy.ReadDenyColumns.Contains(column))
            return PolicyDecision.Allow;

        // Role-qualified read deny: when the policy names the roles its
        // read-deny columns apply to, a caller holding none of them may still
        // read the column (e.g. finance_manager reads a finance field that is
        // hidden from officer/member). An unqualified deny blocks every
        // non-admin caller.
        if (policy.ReadDenyRoles.Count > 0)
        {
            return identity.Grants.Any(policy.ReadDenyRoles.Contains)
                ? PolicyDecision.Deny
                : PolicyDecision.Allow;
        }

        return PolicyDecision.Deny;
    }

    /// <summary>
    /// Answers how a READ of <paramref name="column"/> resolves for
    /// <paramref name="identity"/>: <see cref="ReadColumnDisposition.Allow"/>,
    /// <see cref="ReadColumnDisposition.Mask"/> (the selection succeeds with the
    /// value nulled), or <see cref="ReadColumnDisposition.Refuse"/> (the query
    /// is rejected). Read denial has two sources, evaluated deny-first:
    ///   1. <see cref="TablePolicy.ReadDenyColumns"/> — an unconditional deny
    ///      blocks every non-admin caller; a deny qualified by
    ///      <see cref="TablePolicy.ReadDenyRoles"/> blocks only callers holding
    ///      one of those roles, and a caller outside those roles falls through
    ///      to the column's <c>read-requires</c> gate when one is declared.
    ///   2. <see cref="TablePolicy.ReadRequires"/> — a column gated by
    ///      <c>read-requires</c> is denied when the caller holds none of the
    ///      listed grants (an empty grant list denies every non-admin caller).
    /// <see cref="ModelConfigValidator"/> rejects a column named in both
    /// lists at load, so the deny-first order only matters when the validator
    /// is bypassed.
    /// The deny MODE resolves column <c>deny-mode</c> first, then the table
    /// <c>deny-mode</c>, then the source default: <c>refuse</c> for the deny
    /// list (shipped behaviour), <c>null</c> (mask) for <c>read-requires</c>.
    /// </summary>
    public ReadColumnDisposition GetReadDisposition(
        TablePolicy policy, string column, AppIdentity identity)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        if (string.IsNullOrWhiteSpace(column))
            throw new ArgumentException("Column name is required.", nameof(column));

        if (IsAdmin(policy, identity))
            return ReadColumnDisposition.Allow;

        // Opt-in default: a table with no policy metadata is unrestricted.
        if (!policy.HasPolicy)
            return ReadColumnDisposition.Allow;

        bool denied;
        var defaultRefuse = false;
        if (policy.ReadDenyColumns.Contains(column))
        {
            defaultRefuse = true;
            denied = policy.ReadDenyRoles.Count == 0
                || identity.Grants.Any(policy.ReadDenyRoles.Contains);
            if (!denied && policy.ReadRequires.TryGetValue(column, out var requiredOutsideDeny))
            {
                denied = !identity.Grants.Any(requiredOutsideDeny.Contains);
                defaultRefuse = false;
            }
        }
        else if (policy.ReadRequires.ContainsKey(column))
        {
            var requiredGrants = policy.ReadRequires[column];
            denied = !identity.Grants.Any(requiredGrants.Contains);
        }
        else
        {
            return ReadColumnDisposition.Allow;
        }

        if (!denied)
            return ReadColumnDisposition.Allow;

        var mode = policy.ColumnDenyModes.TryGetValue(column, out var columnMode)
            ? columnMode
            : policy.TableDenyMode;
        var refuse = mode is null
            ? defaultRefuse
            : string.Equals(mode, "refuse", StringComparison.OrdinalIgnoreCase);
        return refuse ? ReadColumnDisposition.Refuse : ReadColumnDisposition.Mask;
    }

    /// <summary>
    /// True when <paramref name="identity"/> is the engine's own identity or holds
    /// <paramref name="policy"/>'s admin role. The one definition of "admin" every policy
    /// consumer reads — the transformers and the row-capability provider used to probe it
    /// through a denying policy.
    /// </summary>
    public bool IsAdmin(TablePolicy policy, AppIdentity identity)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        return IsAdmin(policy.AdminRole, identity);
    }

    /// <summary>
    /// True when <paramref name="identity"/> is the engine's own identity or holds
    /// <paramref name="adminRole"/>. A null role means no claim bypasses: a role spelled
    /// <c>admin</c> is an ordinary grant unless the model names it.
    /// </summary>
    public bool IsAdmin(string? adminRole, AppIdentity identity)
    {
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        return identity.IsEngine || (adminRole is not null && identity.Grants.Contains(adminRole));
    }
}
