using System.Collections.Generic;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Approval
{
    /// <summary>
    /// The privilege of the one write that applies an approved change: the approval gate lets it
    /// through and records the decision with it, and its encrypted columns are taken as the queue
    /// kept them (ciphertext, judged when the change was queued).
    ///
    /// <para><b>One write, not one identity.</b> It is held by the replay's
    /// <see cref="MutationIntent"/> and by that write's own
    /// <see cref="MutationObserverContext.MutationState"/>, and never by the user context. What the
    /// write sets off (a workflow, a transition's audit row, a host's observer or hook) runs under
    /// a copy of the requester's user context, and its writes are ordinary ones.</para>
    ///
    /// <para><b>Mint boundary.</b> The type is internal: only BifrostQL.Core and the assemblies on
    /// its <c>InternalsVisibleTo</c> list can make one, and only <see cref="ApprovalDecisionService"/>
    /// does, after it has authorized the approver.</para>
    /// </summary>
    internal sealed class ApprovedReplay
    {
        private const string StateKey = "bifrost.approval.replay";

        internal ApprovedReplay(long pendingChangeId, string approver, bool erasesRow = false)
        {
            ErasesRow = erasesRow;
            PendingChangeId = pendingChangeId;
            Approver = approver;
        }

        /// <summary>The pending change this write applies.</summary>
        internal long PendingChangeId { get; }

        /// <summary>Who approved it.</summary>
        internal string Approver { get; }

        /// <summary>
        /// The change is a retention purge, and its row is due by the table's rule now: a physical delete
        /// then erases what history and the undo store keep of the row, as the purge itself does.
        /// </summary>
        internal bool ErasesRow { get; }

        /// <summary>The entry the replay's own <see cref="MutationObserverContext.MutationState"/> starts from.</summary>
        internal IReadOnlyDictionary<string, object?> ToMutationState()
            => new Dictionary<string, object?> { [StateKey] = this };

        /// <summary>The privilege the write owning <paramref name="mutationState"/> holds, or null for every other write.</summary>
        internal static ApprovedReplay? Of(IDictionary<string, object?> mutationState)
            => mutationState.TryGetValue(StateKey, out var value) ? value as ApprovedReplay : null;
    }
}
