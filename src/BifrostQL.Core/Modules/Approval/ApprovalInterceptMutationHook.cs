using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Approval
{
    /// <summary>
    /// The approval write-gate (Approval slice 2). On a table that opts into approval
    /// (<c>ApprovalConfig.FromTable(table).RequiresApproval</c>), this before-commit hook
    /// serializes the intended change into a <c>pending_changes</c> row (state
    /// <c>pending</c>) and DIVERTS the mutation: the target write is skipped and the caller
    /// is told the change is pending approval, so the data change never lands — only the
    /// pending row does. An ungated table is a pure no-op (one metadata read), so a
    /// non-approval host pays nothing.
    ///
    /// <para><b>Divert, not veto — why.</b> The pending row is written on the mutation's OWN
    /// <see cref="MutationObserverContext.Connection"/>/<see cref="MutationObserverContext.Transaction"/>
    /// so that on SQLite (a single-writer engine whose outer transaction already holds a
    /// reserved lock) a second connection would deadlock. But a before-commit VETO surfaces as
    /// a <c>BifrostExecutionError</c> that ROLLS the mutation's transaction back — which would
    /// discard the pending row written on it. So instead of returning a veto error, the hook
    /// records a DIVERT signal in <see cref="MutationObserverContext.MutationState"/> (via
    /// <see cref="TryGetDivertMessage"/>) and returns no error. Each write path, after running
    /// the before-commit hooks, checks that signal: it SKIPS the target write, lets the
    /// transaction COMMIT (so the pending row lands), and only then surfaces the
    /// pending-approval error to the caller. Net effect on a gated write: ZERO target rows
    /// changed, EXACTLY ONE pending row committed.</para>
    ///
    /// <para><b>Ordering — the security crux.</b> This hook runs in the before-commit phase,
    /// which every write path enters AFTER its mutation transformers have already shaped the
    /// intent (tenant pin, policy scope): the pipelines call
    /// <c>ctx.Transformers.TransformAsync</c>, adopt <c>transformResult.Data</c>, and only then
    /// build the hook context and run the before-commit hooks. So the payload serialized here
    /// is the SCOPED, post-transformer intent — an out-of-tenant value the client sent has
    /// already been overwritten with the caller's tenant before it reaches this hook — and a
    /// slice-3 replay can therefore never resurrect an out-of-scope write. Two values are kept as
    /// the requester sent them (<see cref="KeepRequestedValue"/>): the concurrency token, which the
    /// replay must compare with the row and raise itself, and an enum's name. The requester
    /// identity and tenant are captured from <see cref="MutationObserverContext.UserContext"/>
    /// at enqueue time, so replay runs under the REQUESTER's scope, not the approver's.</para>
    ///
    /// <para><b>Fail-closed.</b> A gated write whose pending_changes store is missing from the
    /// model, or whose enqueue INSERT fails, throws — the mutation aborts with nothing written.
    /// There is no path on which a gated table's write reaches the target table un-enqueued.</para>
    /// </summary>
    public sealed class ApprovalInterceptMutationHook : IBeforeCommitMutationHook
    {
        /// <summary>
        /// <see cref="BifrostExecutionError.ErrorCode"/> for a write to a table that requires approval:
        /// the target table is unchanged and one pending change was recorded, which runs only when an
        /// approver approves it. Transport gates map it by this code.
        /// </summary>
        public const string PendingApprovalCode = "PENDING_APPROVAL";

        // The divert signal + the message the pipeline surfaces once the enqueue is committed.
        // Stored in the mutation's shared MutationState bag (ordinal key, code-owned).
        internal const string DivertMessageKey = "bifrost.approval.pending-message";

        // The caller's logical verb, retained in the hook's non-serialized state bag when
        // a transformer rewrites it physically (Delete -> soft-delete Update).
        internal const string LogicalMutationTypeKey = "bifrost.approval.logical-mutation-type";

        internal static void SetLogicalMutationType(MutationObserverContext context, MutationType type)
            => context.MutationState[LogicalMutationTypeKey] = type;

        private static MutationType LogicalMutationType(MutationObserverContext context)
            => context.MutationState.TryGetValue(LogicalMutationTypeKey, out var value) && value is MutationType type
                ? type
                : context.MutationType;

        /// <summary>Internal marker used only when an already-approved intent is replayed.</summary>
        internal const string ReplayMarkerKey = "bifrost.approval.replay";
        private static readonly object ApprovedReplayToken = new();

        /// <summary>
        /// Replay user-context keys (ordinal, code-owned) carrying the pending-change id and the
        /// approver identity, so the SAME before-commit phase that lets an approved replay through
        /// the gate ALSO stamps the pending row's <c>pending -&gt; approved</c> transition on the
        /// replay's OWN transaction — the state transition and the replayed data write therefore
        /// commit atomically or roll back together (a failed replay leaves the row pending; a
        /// pending row that was already decided fails the guarded UPDATE and rolls the replay
        /// back). TRUST BOUNDARY: as with <see cref="ReplayMarkerKey"/>, these are set ONLY by
        /// <see cref="ApprovalDecisionService"/> after full authorization; the auth-context factory
        /// must never project client input into a <c>bifrost.approval.*</c> key.
        /// </summary>
        internal const string ReplayPendingIdKey = "bifrost.approval.replay.pending-id";

        /// <inheritdoc cref="ReplayPendingIdKey"/>
        internal const string ReplayApproverKey = "bifrost.approval.replay.approver";

        /// <summary>
        /// Adds the non-serializable, identity-checked replay capability after approval
        /// authorization. A wire caller cannot forge this private token through UserContext.
        /// </summary>
        internal static void MarkApprovedReplay(IDictionary<string, object?> context, long pendingChangeId, string approver)
        {
            context[ReplayMarkerKey] = ApprovedReplayToken;
            context[ReplayPendingIdKey] = pendingChangeId;
            context[ReplayApproverKey] = approver;
        }

        internal static bool IsApprovedReplay(IDictionary<string, object?> context)
            => context.TryGetValue(ReplayMarkerKey, out var replay) && ReferenceEquals(replay, ApprovedReplayToken);

        // Per write (MutationState), never read off the user context: what an approved replay sets
        // off after its commit runs under a copy of that context and decides no pending change.
        private const string StampedReplayKey = "bifrost.approval.replay.stamped";

        /// <summary>
        /// True when this write's transaction holds a <c>pending -&gt; approved</c> stamp, so
        /// committing it says the change was applied.
        /// </summary>
        internal static bool IsStampedReplay(MutationObserverContext context)
            => context.MutationState.ContainsKey(StampedReplayKey);

        /// <summary>
        /// What an approver is told when the replayed change wrote no row. One text for every
        /// reason: naming the reason would tell whether a row exists outside the requester's scope.
        /// </summary>
        internal const string ReplayWroteNoRowMessage =
            "The change wrote no row, so it was not applied and is still pending. Its row may be gone, " +
            "changed since the request, or out of the requester's reach. Reject the change, or approve " +
            "it again once the row can be written.";

        internal static BifrostExecutionError ReplayWroteNoRow(string tableName)
            => BifrostErrorSink.Sanitized(
                ReplayWroteNoRowMessage,
                $"The approved replay on '{tableName}' affected no row; the approval is rolled back.",
                nameof(ApprovalInterceptMutationHook), BifrostExecutionError.ConflictCode);

        /// <summary>
        /// The answer to a replay of a change that does not say which version of the row its requester
        /// read: it was queued before the queue kept that, or before the table had a concurrency token.
        /// </summary>
        internal const string ReplayWithoutTokenMessage =
            "The change was queued without the version of the row its requester read, so it cannot be checked " +
            "against the row and is still pending. Reject it and have it sent again.";

        // What the requester sent for a column whose value the transformers replaced, per write.
        private const string RequestedValuesKey = "bifrost.approval.requested-values";
        // The columns the requester sent, per write.
        private const string SentColumnsKey = "bifrost.approval.sent-columns";

        /// <summary>
        /// Requester-context entry: the queued payload holds the concurrency token as the requester
        /// read it. A payload without this entry may hold the raised one, which looks the same.
        /// </summary>
        private const string TokenAsReadKey = "bifrost.approval.token-as-read";

        /// <summary>
        /// Requester-context entry: the queued columns that the transformers added. On every delete, whose
        /// other columns are its condition, and where a policy will judge the replay.
        /// </summary>
        private const string StampedColumnsKey = "bifrost.approval.stamped-columns";

        /// <summary>
        /// Requester-context entry: the queued columns that held a <see cref="DateTime"/>. The JSON payload
        /// spells one as text: MySQL refuses the <c>Z</c> of a UTC time, and SQLite stores the text as it is.
        /// </summary>
        private const string TimeColumnsKey = "bifrost.approval.time-columns";

        /// <summary>
        /// Requester-context entry: the retention purge queued this delete
        /// (<see cref="PendingChangeStore.ReadPendingPurgesAsync"/>).
        /// </summary>
        internal const string PurgeKey = "bifrost.approval.retention-purge";

        /// <summary>
        /// Called by a transformer whose output is not its own input (a raised token, an enum name turned
        /// into its stored value): the pending change then keeps <paramref name="value"/>, what the
        /// requester sent, because the replay runs the transformer again. A no-op on a table without the gate.
        /// </summary>
        internal static void KeepRequestedValue(
            IDbTable table, MutationTransformContext context, string column, object? value)
        {
            if (!ApprovalConfig.FromTable(table).RequiresApproval)
                return;
            if (!context.MutationState.TryGetValue(RequestedValuesKey, out var kept) || kept is not Dictionary<string, object?> values)
                context.MutationState[RequestedValuesKey] = values = new(StringComparer.OrdinalIgnoreCase);
            values[column] = value;
        }

        /// <summary>
        /// Records which columns the caller sent, before any transformer adds its own. A no-op on a table
        /// without the gate.
        /// </summary>
        internal static void NoteSentColumns(IDbTable table, MutationTransformContext context, IEnumerable<string> columns)
        {
            if (ApprovalConfig.FromTable(table).RequiresApproval)
                context.MutationState[SentColumnsKey] = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>False on a replay whose payload may hold a raised concurrency token (<see cref="ReplayWithoutTokenMessage"/>).</summary>
        internal static bool HoldsTokenAsRead(IDictionary<string, object?> context)
            => !IsApprovedReplay(context) || context.TryGetValue(TokenAsReadKey, out var kept) && kept is true;

        /// <summary>
        /// Turns the columns that held a <see cref="DateTime"/> when the change was queued back into one, so
        /// the replay binds what the request would have. A time the caller sent as text stays that text.
        /// </summary>
        internal static void RestoreTimes(IDictionary<string, object?> values, IDictionary<string, object?> requesterContext)
        {
            foreach (var name in RecordedColumns(requesterContext, TimeColumnsKey) ?? Enumerable.Empty<string>())
                if (values.TryGetValue(name, out var value) && value is string text && TryReadJsonTime(text, out var time))
                    values[name] = time;
        }

        private static bool TryReadJsonTime(string text, out DateTime time)
            => DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out time);

        /// <summary>
        /// Reduces a queued delete's payload to the condition its requester sent beside the key. A change
        /// queued before the queue recorded the stamped columns loses every column a delete can stamp.
        /// </summary>
        internal static void KeepDeleteCondition(
            IDbModel model, IDbTable table, IDictionary<string, object?> values, IDictionary<string, object?> requesterContext)
        {
            var recorded = RecordedColumns(requesterContext, StampedColumnsKey);
            foreach (var column in table.Columns)
            {
                var name = column.ColumnName;
                if (!values.TryGetValue(name, out var value))
                    continue;
                if (recorded?.Contains(name) ?? IsStampedOnDelete(table, column))
                    values.Remove(name);
                // JSON spells a time with a T. SQLite compares text, and binds a time with a space.
                else if (value is string text && model.TypeMapper.GetGraphQlType(column.EffectiveDataType) == "DateTime"
                    && TryReadJsonTime(text, out var time))
                    values[name] = time;
            }
        }

        private static bool IsStampedOnDelete(IDbTable table, ColumnDto column)
            => MetadataKeys.AutoPopulate.IsServerStamped(column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker))
               || new[] { MetadataKeys.SoftDelete.Column, MetadataKeys.SoftDelete.DeletedBy }.Any(key =>
                   string.Equals(table.GetMetadataValue(key)?.Trim(), column.ColumnName, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The columns of <paramref name="data"/> that a column rule judges: all of them, less those an
        /// approved replay carries because a transformer stamped them when the change was queued.
        /// </summary>
        internal static IEnumerable<string> ColumnsSentByCaller(
            Dictionary<string, object?> data, IDictionary<string, object?> userContext)
            => IsApprovedReplay(userContext) && RecordedColumns(userContext, StampedColumnsKey) is { } stamped
                ? data.Keys.Where(key => !stamped.Contains(key))
                : data.Keys;

        // Null for a change that recorded none, or was queued before the queue did.
        private static HashSet<string>? RecordedColumns(IDictionary<string, object?> requesterContext, string key)
            => requesterContext.TryGetValue(key, out var value) && value is object?[] columns
                ? columns.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;

        /// <summary>
        /// True when the before-commit phase DIVERTED this mutation into approval (the hook
        /// enqueued a pending_changes row on the mutation's transaction). Every write path calls
        /// this AFTER the before-commit hooks and BEFORE the target write: when it returns true
        /// the path must SKIP the write, let the transaction commit so the pending row lands, and
        /// then surface <paramref name="message"/> to the caller via <see cref="PendingApprovalError"/>.
        /// </summary>
        public static bool TryGetDivertMessage(MutationObserverContext context, out string message)
        {
            if (context.MutationState.TryGetValue(DivertMessageKey, out var value) && value is string s)
            {
                message = s;
                return true;
            }

            message = string.Empty;
            return false;
        }

        /// <summary>The pending-approval error a write path throws (after committing the enqueue).</summary>
        public static BifrostExecutionError PendingApprovalError(string message)
            => new(message) { ErrorCode = PendingApprovalCode };

        /// <summary>
        /// The gate acts only on a table that opts into <c>approval</c>, so a set-based fast
        /// path may skip it elsewhere. The approved-replay branch below is not a second
        /// applicability: a replay always targets the gated table its pending row names, and
        /// it applies ONE row through the single-row pipeline, never a batch or a filtered
        /// update.
        /// </summary>
        public bool AppliesTo(IDbTable table) => ApprovalConfig.FromTable(table).RequiresApproval;

        public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            var config = ApprovalConfig.FromTable(context.Table);

            // An approved-change replay: do NOT re-divert (that would re-enqueue the approved
            // write into a second pending row, making it un-appliable). Instead stamp the
            // pending row's pending -> approved transition on the replay's OWN transaction, so
            // the state transition and the replayed data write commit atomically, then let the
            // write proceed.
            if (IsApprovedReplay(context.UserContext))
            {
                await StampApprovedTransitionAsync(context);
                context.MutationState[StampedReplayKey] = true;
                return Array.Empty<string>();
            }

            if (!config.RequiresApproval)
                return Array.Empty<string>(); // Ungated: no-op, the write proceeds normally.

            // Fail-closed: the gate can only run in the before-commit phase, where these are
            // populated on every write path. Their absence means the hook was invoked outside
            // that phase — refuse rather than let a gated write slip through un-enqueued.
            if (context.Connection is null || context.Dialect is null || context.Model is null)
                throw new BifrostExecutionError(
                    $"The approval gate for '{Qualify(context.Table)}' was invoked without an open " +
                    "transaction; the change could not be enqueued and the write is refused.");

            var store = PendingChangeStore.Find(context.Model)
                ?? throw new BifrostExecutionError(
                    $"Table '{Qualify(context.Table)}' is approval-gated but the pending-changes store " +
                    $"table '{PendingChangeStore.TableName}' is not present in the model; the write cannot " +
                    "be enqueued and is refused.");

            var pendingRow = BuildPendingRow(context);

            // Write the pending row on the mutation's OWN transaction (see the class remarks):
            // it commits with the transaction the diverting path lets through. BuildInsertInto
            // escapes every column via the dialect, so the reserved words `table` and `state`
            // are quoted — never emitted bare. context.Transaction is null on the TreeSync path
            // (SQL-level transaction), and ExecuteNonQuery then runs on the ambient transaction.
            var tableRef = context.Dialect.TableReference(store.TableSchema, store.DbName);
            var sql = MutationCommandExecutor.BuildInsertInto(
                context.Dialect, store, tableRef, pendingRow.Keys) + ";";
            await MutationCommandExecutor.ExecuteNonQuery(
                context.Connection, context.Transaction, sql, pendingRow);

            // Signal the divert (NOT a veto — that would roll the enqueue back). The path skips
            // the target write, commits, and surfaces this message as a pending-approval error.
            context.MutationState[DivertMessageKey] =
                $"Change to '{Qualify(context.Table)}' requires approval: it was submitted as a pending " +
                $"change (state '{PendingChangeStore.StatePending}') and is pending approval — it is not " +
                "applied until approved.";
            return Array.Empty<string>();
        }

        // Stamps the pending row's pending -> approved transition on the REPLAY's own
        // transaction (context.Connection/Transaction), so it commits atomically with the
        // replayed data write. The WHERE guard `state = 'pending'` is exactly the state
        // machine's pending -> approved legal-transition guard: a row already decided (or
        // removed) matches zero rows, so the UPDATE affects nothing and we throw — which rolls
        // the whole replay back (no applied-but-still-pending, no re-decide of a terminal row).
        private static async ValueTask StampApprovedTransitionAsync(MutationObserverContext context)
        {
            if (context.Connection is null || context.Dialect is null || context.Model is null)
                throw new BifrostExecutionError(
                    "The approval replay was invoked without an open transaction; the pending change " +
                    "could not be transitioned and the approval is refused.");

            if (!context.UserContext.TryGetValue(ReplayPendingIdKey, out var idValue) || idValue is null)
                throw new BifrostExecutionError(
                    "The approval replay is missing the pending-change id; the approval is refused.");

            var store = PendingChangeStore.Find(context.Model)
                ?? throw new BifrostExecutionError(
                    $"The pending-changes store table '{PendingChangeStore.TableName}' is not present in " +
                    "the model; the approval cannot be recorded and is refused.");

            var approver = context.UserContext.TryGetValue(ReplayApproverKey, out var a) ? a?.ToString() : null;
            var affected = await PendingChangeStore.TransitionFromPendingAsync(
                context.Connection, context.Transaction, context.Dialect, store, idValue,
                PendingChangeStore.StateApproved, approver, reason: null);
            if (affected != 1)
                throw new BifrostExecutionError(
                    "The pending change could not be transitioned to approved (it was already decided or " +
                    "removed); the approval is refused and the replayed write is rolled back.");
        }

        // A NaN or infinity is written as the string every other JSON door writes, which the replay reads
        // back (NonFiniteInputDecoder). The default options refuse to write one.
        internal static readonly JsonSerializerOptions PayloadJson = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        // The pending_changes row for this mutation. `id` is an identity column, so it is
        // omitted from the INSERT; approver/decided_at/reason are null until a decision, so
        // they are omitted too (nullable). The remaining columns are keyed by the slice-1
        // store constants — never string literals — so the contract cannot drift.
        private static Dictionary<string, object?> BuildPendingRow(MutationObserverContext context)
        {
            var requester = RequesterContextProjection.Project(context.Model!, context.UserContext);
            // The reason the requester gave for a state transition goes into the audit row the
            // replay writes, so it is kept with the change under the key the replay reads it from.
            if (context.MutationState.TryGetValue(StateTransitionInfo.MutationStateKey, out var parked)
                && parked is StateTransitionInfo { Reason: { } reason })
                requester[StateAudit.TransitionReason.UserContextKey] = reason;

            // The post-transformer, scoped intent (see the ordering note on the class), with the
            // requester's own value wherever running the transformer on its output would go wrong.
            var payload = new Dictionary<string, object?>(context.Data, StringComparer.OrdinalIgnoreCase);
            if (context.MutationState.TryGetValue(RequestedValuesKey, out var kept) && kept is Dictionary<string, object?> requested)
            {
                foreach (var (column, value) in requested)
                    payload[column] = value;
                if (context.Table.GetMetadataValue(MetadataKeys.Concurrency.Token) is { } token && requested.ContainsKey(token.Trim()))
                    requester[TokenAsReadKey] = true;
            }
            if (HistoryErasure.IsErasurePurge(context.UserContext))
                requester[PurgeKey] = true;
            var times = payload.Where(p => p.Value is DateTime).Select(p => p.Key).ToArray();
            if (times.Length > 0)
                requester[TimeColumnsKey] = times;
            var isDelete = LogicalMutationType(context) == MutationType.Delete;
            if ((isDelete || PolicyConfigCollector.FromTable(context.Table).HasPolicy)
                && context.MutationState.TryGetValue(SentColumnsKey, out var noted) && noted is HashSet<string> sent)
            {
                var stamped = payload.Keys.Where(c => !sent.Contains(c) && !DbParameterBinder.IsPrimaryKeyColumn(context.Table, c)).ToArray();
                if (isDelete || stamped.Length > 0)
                    requester[StampedColumnsKey] = stamped;
            }
            return new(StringComparer.OrdinalIgnoreCase)
            {
                [PendingChangeStore.ColTable] = Qualify(context.Table),
                [PendingChangeStore.ColOp] = LogicalMutationType(context).ToString().ToLowerInvariant(),
                [PendingChangeStore.ColPayload] = JsonSerializer.Serialize(payload, PayloadJson),
                // Requester + tenant come from the caller's context so replay (slice 3) runs
                // under the REQUESTER's scope, not the approver's. The requester is the POLICY
                // subject, the same projection ApprovalDecisionService reads the decider through:
                // the four-eyes check compares these two, so they must come from one source. The
                // audit actor (user-audit-key) can name a different claim and is replayed from
                // requester_context instead.
                [PendingChangeStore.ColRequester] = PolicyIdentity.FromUserContext(context.UserContext).Id,
                [PendingChangeStore.ColTenant] = TenantFilterTransformer.ReadTenantValue(context.Model!, context.UserContext),
                // A PROJECTION of the caller's context, never the context itself: a live context
                // carries the raw ClaimsPrincipal (an object cycle) and other opaque entries.
                // See RequesterContextProjection for what replay consumes and why.
                [PendingChangeStore.ColRequesterContext] =
                    JsonSerializer.Serialize(requester),
                [PendingChangeStore.ColState] = PendingChangeStore.StatePending,
            };
        }

        private static string Qualify(IDbTable table) => $"{table.TableSchema}.{table.DbName}";
    }
}
