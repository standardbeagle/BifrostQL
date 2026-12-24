namespace BifrostQL.Core.Auth;

/// <summary>
/// The gate on a state-machine transition's <c>[...]</c> qualifiers. Both the mutation
/// enforcement path (<c>StateMachineMutationTransformer</c>) and the read-only
/// <c>_availableTransitions</c> discovery field reuse this single rule so the
/// "can this caller use this transition" decision is derived in exactly one
/// place. A qualifier is a grant like any other: a role, or a permission the token carries or
/// the host's <see cref="IGrantResolver"/> adds.
/// </summary>
public static class StateMachineRoleGate
{
    /// <summary>
    /// The caller's identity from a request user context: the one every policy check uses
    /// (<see cref="PolicyIdentity"/>), so a transition reads the same grants as
    /// <c>policy-actions</c>.
    /// </summary>
    public static AppIdentity BuildIdentity(IDictionary<string, object?> userContext)
        => PolicyIdentity.FromUserContext(userContext);

    /// <summary>
    /// Answers whether <paramref name="identity"/> is permitted to use
    /// <paramref name="transition"/>, by the one bracket rule
    /// (<see cref="PolicyEvaluator.HoldsAnyGrant"/>): a transition with no qualifier is open to
    /// every caller; otherwise the caller must hold one of them as a role or a permission
    /// (or the table's <paramref name="adminRole"/>, the model's
    /// <c>:root { policy-admin-role }</c>; none when null).
    /// </summary>
    public static bool CanUseTransition(
        StateMachineTransition transition,
        AppIdentity identity,
        PolicyEvaluator evaluator,
        string? adminRole)
    {
        if (transition is null) throw new ArgumentNullException(nameof(transition));
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        if (evaluator is null) throw new ArgumentNullException(nameof(evaluator));

        return evaluator.HoldsAnyGrant(identity, transition.RequiredRoles, adminRole);
    }
}
