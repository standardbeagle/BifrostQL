using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The before-commit veto and post-commit notification facade split out of
    /// <see cref="DbTableMutateResolver"/>. Groups the four DI-resolved lifecycle
    /// hooks (before-commit veto, mutation observers, state-transition observers) and
    /// the workflow-trigger suppression gate that guards them, so the resolver's
    /// per-verb methods read as orchestration rather than plumbing.
    /// </summary>
    internal static class MutationNotifier
    {
        /// <summary>
        /// Runs the before-commit veto phase immediately before the write (inside the
        /// transaction). If any hook returns errors (or throws), the aggregated errors
        /// surface as a <see cref="BifrostExecutionError"/> so the caller's write is
        /// aborted and nothing is committed. The caller builds ONE
        /// <see cref="MutationObserverContext"/> per mutation (connection, transaction,
        /// model, dialect, and the state bag both phases share) and passes it to both
        /// phases; each phase stamps only its phase-specific field — here the result,
        /// which is not known yet (null).
        ///
        /// NOT gated by the workflow-trigger suppression flag, for the same reason the
        /// after-write phase is not: these two phases are the two halves of ONE mutation's
        /// in-transaction observation (the change-history writer reads the before-image in
        /// this phase and records it in the next), so suppressing one and not the other
        /// would leave a workflow-triggered write with no before-image and roll it back.
        /// Suppression exists to stop a workflow trigger from re-firing itself — that
        /// recursion is cut where it happens, in the post-commit observer phase
        /// (<see cref="NotifyMutationAsync"/>, which hosts <c>WorkflowTriggerHost</c>).
        /// Skipping veto hooks here additionally meant a workflow-triggered write bypassed
        /// every veto a normal write must pass — a fail-open. A host hook that genuinely
        /// must stand down inside a workflow can check
        /// <see cref="IsWorkflowTriggerSuppressed"/> on its own user context.
        /// </summary>
        public static async ValueTask RunBeforeCommitHooksAsync(
            IServiceProvider? services, MutationObserverContext context)
        {
            if (services is null)
                return;

            var hooks = services.GetService<BeforeCommitMutationHooks>();
            if (hooks is null)
                return;

            var errors = await hooks.RunAsync(context with { Result = null });

            if (errors.Count > 0)
                throw new BifrostExecutionError(string.Join("; ", errors));
        }

        /// <summary>
        /// Runs the after-write in-transaction phase: immediately after the data write
        /// but before commit, with the write <paramref name="result"/> available (the
        /// generated identity on an INSERT). Takes the SAME per-mutation context the
        /// before-commit phase ran with — including the state bag that phase wrote into,
        /// so a hook can pair its pre-write observation with the write's result — and
        /// stamps the now-known result onto it. A hook throw is NOT caught — it rolls the
        /// transaction back so the event and its data change commit or fail as a unit.
        /// Not gated by the workflow-trigger suppression flag: CDC captures every
        /// committed data change regardless of origin, and the outbox writer cannot
        /// recurse into workflow triggers the way an observer can.
        /// </summary>
        public static async ValueTask RunInTransactionHooksAsync(
            IServiceProvider? services, MutationObserverContext context, object? result, int affectedRows)
        {
            if (services is null)
                return;

            var hooks = services.GetService<InTransactionMutationHooks>();
            if (hooks is null)
                return;

            await hooks.RunAsync(context with { Result = result, AffectedRows = affectedRows });
        }

        /// <summary>
        /// One row of a write of many rows, right after its statement: the in-transaction hooks
        /// that are not set-aware (<see cref="InTransactionMutationHooks.RunPerRowAsync"/>).
        /// </summary>
        public static async ValueTask RunPerRowInTransactionHooksAsync(
            IServiceProvider? services, MutationObserverContext context, object? result, int affectedRows)
        {
            var hooks = services?.GetService<InTransactionMutationHooks>();
            if (hooks is null)
                return;
            await hooks.RunPerRowAsync(context with { Result = result, AffectedRows = affectedRows });
        }

        /// <summary>
        /// A write of many rows, once every row is written: each set-aware in-transaction hook
        /// once with every changed row. A throw rolls the whole write back.
        /// </summary>
        public static async ValueTask RunSetAwareInTransactionHooksAsync(IServiceProvider? services, MutationSetContext set)
        {
            var hooks = services?.GetService<InTransactionMutationHooks>();
            if (hooks is null)
                return;
            await hooks.RunSetAwareAsync(set);
        }

        /// <summary>Whether a per-row in-transaction hook applies to <paramref name="table"/>.</summary>
        public static bool AnyPerRowInTransactionHookApplies(IServiceProvider? services, IDbTable table)
            => services?.GetService<InTransactionMutationHooks>()?.AnyPerRowApplies(table) == true;

        /// <summary>Whether an in-transaction hook must run between the rows of an insert run on <paramref name="table"/>.</summary>
        public static bool AnyPerRowInTransactionHookAppliesToInsertRun(IServiceProvider? services, IDbModel model, IDbTable table)
            => services?.GetService<InTransactionMutationHooks>()?.AnyPerRowAppliesToInsertRun(model, table) == true;

        /// <summary>Whether writes to <paramref name="table"/> are recorded by the change-history writer.</summary>
        public static bool RecordsHistory(IServiceProvider? services, IDbTable table)
            => services?.GetService<InTransactionMutationHooks>()?.RecordsHistory(table) == true;

        /// <summary>Whether a run of writes to <paramref name="table"/> leaves undo records, built from its history images.</summary>
        public static bool RecordsUndoOfRuns(IServiceProvider? services, IDbTable table)
            => services?.GetService<InTransactionMutationHooks>()?.RecordsUndoOfRuns(table) == true;

        /// <summary>Whether a before-commit hook other than the change-history writer applies to <paramref name="table"/>.</summary>
        public static bool AnyBeforeCommitHookAppliesBesideHistory(IServiceProvider? services, IDbTable table)
            => services?.GetService<BeforeCommitMutationHooks>()?.AnyAppliesBesideHistory(table) == true;

        /// <summary>
        /// The observers of a write that has committed, or null when the host registered none or they
        /// cannot be built (an observer whose constructor throws). That fault is logged and costs the
        /// notification: thrown, it would answer an error for a write that is stored, and the client
        /// would send it again.
        /// </summary>
        public static T? ObserversAfterCommit<T>(IServiceProvider services) where T : class
        {
            try
            {
                return services.GetService<T>();
            }
            catch (Exception ex)
            {
                BifrostErrorSink.Handled(nameof(MutationNotifier),
                    $"The write committed, but its {typeof(T).Name} could not be built, so none was notified.", ex);
                return null;
            }
        }

        public static async ValueTask NotifyStateTransitionAsync(
            IServiceProvider? services,
            StateTransitionInfo? transition,
            IDictionary<string, object?> userContext)
        {
            if (transition is null || services is null)
                return;

            var observers = ObserversAfterCommit<StateTransitionObservers>(services);
            if (observers is not null)
                await observers.NotifyAsync(transition, userContext);
        }

        public static async ValueTask NotifyMutationAsync(
            IServiceProvider? services,
            IDbModel model,
            IDbTable table,
            MutationType mutationType,
            IDictionary<string, object?> data,
            object? result,
            IDictionary<string, object?> userContext,
            int? affectedRows = null)
        {
            if (services is null || IsWorkflowTriggerSuppressed(userContext))
                return;

            var observers = ObserversAfterCommit<MutationObservers>(services);
            if (observers is not null)
            {
                await observers.NotifyAsync(new MutationObserverContext
                {
                    // The model the write ran against: observers that resolve configured
                    // table names (workflow triggers) resolve them here, per endpoint.
                    Model = model,
                    Table = table,
                    MutationType = mutationType,
                    Data = data,
                    Result = result,
                    AffectedRows = affectedRows,
                    UserContext = userContext,
                    // Post-commit: no hook phase pairs with this notification, so the bag
                    // is fresh and empty — readers see "not captured" and fail closed.
                    MutationState = MutationObserverContext.NewMutationState(),
                });
            }
        }

        /// <summary>
        /// True when the user context carries the workflow-trigger suppression marker,
        /// placed by the workflow runner while a workflow-triggered mutation runs so
        /// mutation observers don't recursively re-fire workflow triggers. The value
        /// under the key must BE the engine's <see cref="Workflows.WorkflowTriggerSuppression"/>
        /// instance (reference equality) — a claim, wire entry, or any other scalar
        /// under the same key is external input and never suppresses.
        /// </summary>
        public static bool IsWorkflowTriggerSuppressed(IDictionary<string, object?> userContext)
            => userContext.TryGetValue(BifrostQL.Core.Workflows.WorkflowTriggerHost.SuppressTriggersKey, out var value)
               && ReferenceEquals(value, BifrostQL.Core.Workflows.WorkflowTriggerSuppression.Instance);
    }
}
