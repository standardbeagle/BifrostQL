using System.Collections.Generic;
using BifrostQL.Core.Modules;

namespace BifrostQL.Core.Auth;

/// <summary>
/// The privilege of one engine read or one engine write that the configuration asks for and no caller
/// makes: the rules that judge who the caller is do not apply to it.
///
/// <para><b>What it lifts.</b> The table policy (its actions, row scope, self deny, and column read and write
/// rules), <c>auto-filter</c>, <c>policy-write-scope</c>, and the refusal of a <c>link-read</c> table to a
/// caller without a link. <b>What stays:</b> the tenant filter, which an engine runs under one tenant at a
/// time; every rule about the stored row and not the caller (<c>policy-write-when</c>, soft delete,
/// concurrency, the state machine); and a host's own transformers, which cannot be known to ask only for a
/// caller.</para>
///
/// <para><b>One read or write, not one identity.</b> It is held by the <see cref="Resolvers.QueryIntent"/>, or by the
/// <see cref="Resolvers.MutationIntent"/> and that write's own <see cref="MutationObserverContext.MutationState"/>,
/// never by the user context, where an identity claim could carry a value under any key and which what the
/// write sets off inherits.</para>
///
/// <para><b>Mint boundary.</b> The type and the intents' properties are internal, and only
/// <see cref="Modules.Retention.RetentionPurgeEngine"/> uses it, and
/// <see cref="Modules.Approval.ApprovalDecisionService"/> for the delete of an approved purge.</para>
/// </summary>
internal sealed class CallerRuleExemption
{
    private const string StateKey = "bifrost.caller-rules.exempt";

    internal static readonly CallerRuleExemption Granted = new();

    private CallerRuleExemption() { }

    /// <summary>Whether the transformer judges reads by who the caller is. The tenant filter does too, and stays.</summary>
    internal static bool Lifts(IFilterTransformer transformer)
        => transformer is PolicyFilterTransformer or AutoFilterTransformer;

    /// <summary>The write twin of <see cref="Lifts(IFilterTransformer)"/>.</summary>
    internal static bool Lifts(IMutationTransformer transformer)
        => transformer is PolicyMutationTransformer or AutoFilterMutationTransformer;

    /// <summary>Adds the exemption to the entries a write's own <see cref="MutationObserverContext.MutationState"/> starts from.</summary>
    internal IReadOnlyDictionary<string, object?> AddTo(IReadOnlyDictionary<string, object?>? state)
        => new Dictionary<string, object?>(state ?? new Dictionary<string, object?>()) { [StateKey] = this };

    /// <summary>Whether the write owning <paramref name="mutationState"/> holds the exemption.</summary>
    internal static bool IsHeldBy(IDictionary<string, object?> mutationState)
        => mutationState.TryGetValue(StateKey, out var value) && value is CallerRuleExemption;
}
