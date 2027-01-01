using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static BifrostQL.Core.Resolvers.DbParameterBinder;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// The shared multi-action batch mutation seam: ALL actions of a batch execute on
    /// one connection inside ONE transaction — transformer chain, before-commit and
    /// after-write in-transaction hooks per action — and commit or roll back as a
    /// unit; a veto anywhere writes nothing. Extracted from
    /// <see cref="DbTableBatchResolver"/> so the GraphQL batch field and the
    /// protocol-adapter batch-intent path (<see cref="MutationIntentExecutor"/>) run
    /// ONE pipeline, mirroring how <see cref="TableMutationPipeline"/> is shared for
    /// single-row writes — transformer application lives inside these methods, so no
    /// caller has an API surface that reaches SQL without it.
    /// </summary>
    internal static class BatchMutationPipeline
    {
        internal const int DefaultMaxBatchSize = 100;

        /// <summary>
        /// One parsed batch action: the verb plus its data dictionary. <paramref name="Index"/> is
        /// the action's 0-based position in the list the caller sent, which an error raised
        /// while running it reports as <see cref="BifrostExecutionError.ActionIndex"/>; -1 until
        /// <see cref="ExecuteBatchAsync"/> stamps it from the list order.
        /// </summary>
        internal readonly record struct BatchAction(MutationAction Action, Dictionary<string, object?> Data, int Index = -1);

        internal sealed record BatchActionOutcome(
            int Affected,
            MutationType MutationType,
            IDictionary<string, object?> Data,
            StateTransitionInfo? Transition,
            // Set when the approval gate diverted this action into a pending change: it
            // applied nothing (Affected 0) and no observer should fire for it; the batch
            // surfaces the pending-approval message after it commits the pending rows.
            string? PendingApproval = null);

        /// <summary>
        /// The table's maximum batch size (<see cref="MetadataKeys.Batch.MaxSize"/>,
        /// default 100), enforced on every batch entry point. ModelConfigValidator
        /// rejects a malformed value at model load; this backstop covers models built
        /// without validation, surfacing a wire-safe <see cref="BifrostExecutionError"/>
        /// instead of a raw <see cref="InvalidOperationException"/>.
        /// </summary>
        internal static int GetMaxBatchSize(IDbTable table)
        {
            try
            {
                return Utils.MetadataNumber.PositiveInt(
                    table.GetMetadataValue(MetadataKeys.Batch.MaxSize), DefaultMaxBatchSize, MetadataKeys.Batch.MaxSize);
            }
            catch (InvalidOperationException ex)
            {
                throw new BifrostExecutionError(ex.Message, ex);
            }
        }

        /// <summary>
        /// Executes the batch inside one transaction and returns the total affected
        /// row count. Post-commit observers fire only after the commit, so audit and
        /// state-transition notifications never describe rolled-back work. With a
        /// <see cref="MutationPipelineContext.WriteScope"/> (a batch that records an operation
        /// id, or an operation's delta) the actions run on the scope's transaction, and the
        /// observers wait for the scope's commit.
        /// </summary>
        public static async Task<int> ExecuteBatchAsync(
            IDbTable table, IReadOnlyList<BatchAction> actions, MutationPipelineContext ctx)
        {
            TableMutationPipeline.GuardNotHistoryTarget(
                table, ctx.Model, actions.All(a => a.Action == MutationAction.Insert) ? MutationType.Insert : MutationType.Update);

            if (actions.Count == 0)
                return 0;

            // The cap bounds a client's request. An operation's set (DeltaAsync) is the host's
            // own, as its whole-set read is, so the cap does not apply to it.
            var maxBatchSize = GetMaxBatchSize(table);
            if (ctx.Operation is null && actions.Count > maxBatchSize)
                throw new BifrostExecutionError(
                    $"Batch size {actions.Count} exceeds maximum allowed size of {maxBatchSize}.");

            // Duplicate keys resolve HERE — deterministically, before any SQL, identically for
            // the set-based and per-row paths (batch-duplicate-policy: collapse to the
            // sequential net effect, or reject). The database never sees two actions for one
            // row, so engine join semantics never decide a duplicate's outcome.
            // Each action keeps the position the caller sent it at, through the normalizer's
            // collapsing, so an error raised while running it names that position.
            actions = actions.Select((action, i) => action.Index >= 0 ? action : action with { Index = i }).ToList();
            actions = BatchDuplicateNormalizer.Normalize(ctx.ConnFactory.Dialect, table, actions);

            var ct = ctx.CancellationToken;
            var transformContext = new MutationTransformContext
            {
                Model = ctx.Model,
                UserContext = ctx.UserContext,
                Services = ctx.Services,
                RecordsOperationId = ctx.RecordsOperationId,
                Operation = ctx.Operation,
                CancellationToken = ct,
            };

            // Set-based fast path: on a provider with a bulk executor, an eligible batch is
            // transformed per row up front, staged, and applied by set-based DML inside one
            // inline SQL transaction. A null plan (or a staging-phase failure, which cannot
            // have written anything) falls through to the per-row loop below. The plan is
            // built before any write transaction exists, so its chain runs on the
            // connection-less context above. A table whose transformers read through the
            // write's transaction gets its plan built inside that transaction instead
            // (RunActionsAsync). Inside a scope (a host operation's DeltaAsync, a batch that
            // records an operation id) the executor joins the scope's connection and
            // transaction instead of committing its own.
            var bulkExecutor = ctx.PerRowOnly ? null : ctx.ConnFactory.BulkBatchExecutor;
            var planInTransaction = bulkExecutor is not null && BulkBatch.BulkBatchPlanBuilder.PlansInTransaction(table, ctx);
            if (bulkExecutor is not null && !planInTransaction)
            {
                BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch? built = null;
                var planContext = transformContext.WithStoredRowTracking();
                try
                {
                    built = await BulkBatch.BulkBatchPlanBuilder.TryBuildAsync(table, actions, ctx, planContext);
                }
                catch (Exception ex) when (IsAnswerToAStoredRowRead(ex, planContext))
                {
                    // Its transformer looked for a connection that is not open yet: the per-row
                    // loop below asks it again, inside the transaction.
                }
                if (built is not null)
                {
                    int? bulkTotal;
                    try
                    {
                        bulkTotal = await TryExecuteBulkAsync(table, ctx, bulkExecutor, built);
                    }
                    catch (BifrostExecutionError ex) when (ctx.WriteScope is null && IsRowRefusal(ex, ctx.Model))
                    {
                        // A set-based statement cannot say which row broke the constraint (or
                        // which row a trigger refused). The bulk path ran in its own
                        // transaction, which rolled back, so nothing was written: replay the
                        // batch on the per-row path, which fails at the action that breaks it
                        // and names it (extensions.actionIndex).
                        bulkTotal = null;
                    }
                    catch (BifrostExecutionError ex) when (ctx.WriteScope is not null && ctx.Operation is null && IsRowRefusal(ex, ctx.Model))
                    {
                        // The same refusal inside a scope whose only write is this batch: the
                        // scope's transaction is spent, so its owner rolls it back and runs the
                        // batch again per row in a fresh one (ExecuteRecordedBatchAsync).
                        throw new FastPathRefusal(ex);
                    }
                    if (bulkTotal is not null)
                        return bulkTotal.Value;
                }
            }

            var outcomes = new List<BatchActionOutcome>();
            int? bulkTotalInTransaction = null;
            if (ctx.WriteScope is { } scope)
            {
                await scope.JoinAsync((conn, transaction) => RunActionsAsync(conn, transaction, scope.TransactionState));
            }
            else
            {
                // The one transaction primitive: a client abort rolls back without the request
                // token (a rollback on a cancelled token never runs, leaving the transaction to
                // the pool) and propagates as cancellation, not as a database fault. One
                // per-transaction bag for the whole batch; each action gets its own per-action
                // bag when its hook context is built.
                try
                {
                    await RunInOwnTransactionAsync();
                }
                catch (FastPathRefusal)
                {
                    // The database refused a row of the set-based statements and the transaction
                    // rolled back: the per-row run names the action.
                    planInTransaction = false;
                    outcomes.Clear();
                    await RunInOwnTransactionAsync();
                }

                Task RunInOwnTransactionAsync() => MutationCommandExecutor.RunInTransactionAsync(
                    ctx.ConnFactory,
                    (conn, transaction) => RunActionsAsync(conn, transaction, MutationObserverContext.NewMutationState()),
                    ct);
            }

            // The approval gate diverted at least one action into a pending change (enqueued on
            // the batch's transaction, now committed). Surface pending-approval AFTER the commit
            // — a batch on a gated table applied nothing and enqueued one pending row per action.
            // Thrown here, outside the try, so it is not caught and wrapped as a database error.
            // Never inside an operation scope, whose rollback would drop the pending rows: model
            // load refuses approval on a table that records operation ids, and a batch writes
            // only its own table.
            var pending = outcomes.FirstOrDefault(o => o.PendingApproval is not null);
            if (pending is not null)
                throw ApprovalInterceptMutationHook.PendingApprovalError(pending.PendingApproval!);

            // Observers fire only after commit so audit/state-transition
            // notifications never describe rolled-back work. Failures inside
            // observers are swallowed by MutationObservers/StateTransitionObservers.
            if (ctx.WriteScope is { } committing)
                committing.AfterCommit(async () => await NotifyObserversAsync(ctx.Services, ctx.Model, table, outcomes, ctx.UserContext));
            else
                await NotifyObserversAsync(ctx.Services, ctx.Model, table, outcomes, ctx.UserContext);

            if (bulkTotalInTransaction is { } databaseTotal)
                return databaseTotal;
            var totalAffected = 0;
            foreach (var outcome in outcomes) totalAffected += outcome.Affected;
            return totalAffected;

            // Every action of the batch, in order, on one connection and transaction. All
            // per-action executors share the same table/dialect/model, connection + transaction,
            // and captured contexts; bundle them once so the executors take only their
            // per-action data. Every per-row chain run of the batch sees the batch's connection
            // and transaction, so a guard reads (and locks) state that commits with it. A run of
            // consecutive inserts shares one statement when no per-row in-transaction hook needs
            // to run between them; the set-aware hooks run once, after the last action.
            async Task RunActionsAsync(DbConnection conn, DbTransaction transaction, IDictionary<string, object?> transactionState)
            {
                var dialect = ctx.ConnFactory.Dialect;
                if (planInTransaction
                    && await TryRunSetBasedAsync(conn, transaction, bulkExecutor!, transactionState, actions) is { } setBased)
                {
                    bulkTotalInTransaction = setBased.Total;
                    outcomes.AddRange(setBased.Outcomes);
                    return;
                }
                var execContext = new BatchExecutionContext(
                    table, ctx.Transformers, ctx.Model, dialect, conn, transaction,
                    ctx.UserContext, transformContext.With(write: (conn, transaction, dialect, ct)),
                    ctx.ModuleArguments, ct, ctx.ConnFactory, transactionState, new List<MutationSetRow>());
                var recordsHistory = MutationNotifier.RecordsHistory(ctx.Services, table);
                // Nothing runs between an insert run's checks and its statement, so a parent row
                // accepted for one row is accepted for the next, and asked about once more after it.
                var checksRunFirst = !MutationNotifier.AnyBeforeCommitHookAppliesBesideHistory(ctx.Services, table);
                var checksParents = ctx.Transformers.Any(t => t.RequiresWriteTransaction(table));
                // A run is undone, and written row by row, when a trigger changed what its history,
                // its write scope or its parent checks rest on. A before-commit hook runs once per row, so where one
                // applies a run cannot be undone and these rows are written one by one.
                var runsAreUndoable = recordsHistory || Auth.WriteScope.AppliesTo(table) || checksParents;
                var appliesRunByRun = BulkBatch.BulkBatchPlanBuilder.AppliesRunByRun(ctx.Services, table);
                var insertsShareAStatement = MutationCommandExecutor.CanInsertCheckedRun(dialect, table)
                    && !MutationNotifier.AnyPerRowInTransactionHookAppliesToInsertRun(ctx.Services, ctx.Model, table)
                    // One statement takes a child before its parent. Undo goes back row by row, last first,
                    // and could not remove that parent.
                    && !(ReferencesItself(table) && MutationNotifier.RecordsUndoOfRuns(ctx.Services, table))
                    // A check that may read what an earlier row wrote runs right before its own row.
                    && !ctx.Transformers.Any(t => t.RequiresWriteTransaction(table) && !t.ChecksBatchBeforeWriting(table))
                    && (!runsAreUndoable || (checksRunFirst && transaction.SupportsSavepoints))
                    // A recorded run needs row versions. A threshold of 0 keeps a table with history, a
                    // write scope or a state machine per row.
                    && (!recordsHistory || dialect.StoredRowVersionExpression is not null)
                    && (!appliesRunByRun || BulkBatch.BulkBatchPlanBuilder.GetBulkThreshold(table) > 0);
                // The per-row loop writes the inserts of these tables, so a batch with inserts takes the
                // fast path one stretch of updates and deletes at a time, each planned in its turn. A batch
                // of updates and deletes alone had its attempt above, and its rows go one by one here.
                var stretchesShareStatements = planInTransaction && appliesRunByRun
                    && actions.Any(a => a.Action is not (MutationAction.Update or MutationAction.Delete));
                var stretchesLeft = BulkBatch.BulkBatchPlanBuilder.MaxStretches;
                for (var i = 0; i < actions.Count;)
                {
                    if (stretchesShareStatements)
                    {
                        var stretch = actions.Skip(i).TakeWhile(a => a.Action is MutationAction.Update or MutationAction.Delete).ToList();
                        if (stretch.Count > 0)
                        {
                            var isLongEnough = stretch.Count >= BulkBatch.BulkBatchPlanBuilder.GetBulkThreshold(table);
                            if (isLongEnough && stretchesLeft-- > 0
                                && await TryRunSetBasedAsync(conn, transaction, bulkExecutor!, transactionState, stretch) is { } shared)
                                outcomes.AddRange(shared.Outcomes);
                            else
                            {
                                foreach (var action in stretch)
                                {
                                    if (await AtAction(action.Index, () => ExecuteAction(WithFreshMutationState(execContext), action)) is { } outcome)
                                        outcomes.Add(outcome);
                                }
                            }
                            i += stretch.Count;
                            continue;
                        }
                    }
                    var run = 1;
                    while (insertsShareAStatement && actions[i].Action == MutationAction.Insert
                        && i + run < actions.Count && actions[i + run].Action == MutationAction.Insert)
                        run++;
                    if (run > 1)
                    {
                        var rows = actions.Skip(i).Take(run).ToList();
                        var runContext = checksRunFirst
                            ? execContext with { TransformContext = execContext.TransformContext.WithVerifiedReferences() }
                            : execContext with { TransformContext = execContext.TransformContext.WithStoredRowTracking() };
                        var runOutcomes = runsAreUndoable
                            ? await ExecuteUndoableInsertRun(execContext, runContext, rows, recordsHistory)
                            : await ExecuteInsertRun(runContext, rows, recordsHistory: false) ?? throw ParentMoved();
                        outcomes.AddRange(runOutcomes);
                        // A run ends before the first row judged by what the database stores. That
                        // row and the ones after it are judged and written one by one.
                        run = runOutcomes.Count;
                        insertsShareAStatement &= !runContext.TransformContext.StoredRowRead;
                    }
                    else
                    {
                        var action = actions[i];
                        var outcome = await AtAction(action.Index, () => ExecuteAction(WithFreshMutationState(execContext), action));
                        if (outcome is not null)
                            outcomes.Add(outcome);
                    }
                    i += run;
                }
                await MutationNotifier.RunSetAwareInTransactionHooksAsync(ctx.Services, SetContext(execContext, execContext.SetRows));
            }

            // The fast path for a table whose transformers read through the write's transaction, for the
            // whole batch or for a stretch of it whose turn has come: every row's chain runs first, on the transaction and before anything is written, then
            // the rows are applied set-based on it. Null leaves the transaction clean for the
            // per-row loop: an ineligible batch, a staging failure (rolled back to its savepoint),
            // a row judged by what the table stores, or a row the chain refused, which the per-row
            // loop judges again in document order (an earlier row's trigger may have made it valid)
            // and names.
            async Task<(int Total, List<BatchActionOutcome> Outcomes)?> TryRunSetBasedAsync(
                DbConnection conn, DbTransaction transaction, BulkBatch.IBulkBatchExecutor executor,
                IDictionary<string, object?> transactionState, IReadOnlyList<BatchAction> rows)
            {
                BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch? built;
                var writeScope = new WriteScopeGuard.WriteRunScope();
                var checks = transformContext.With(write: (conn, transaction, ctx.ConnFactory.Dialect, ct))
                    .WithVerifiedReferences().WithWriteRunScope(writeScope);
                // Such a table is undone and written per row for a caller its write scope exempts too, so a
                // refusal inside a host operation still names its action. Its plan reads the rows, and a
                // key the database refuses there is undone with the rest.
                if (BulkBatch.BulkBatchPlanBuilder.AppliesRunByRun(ctx.Services, table)
                    && BulkBatch.BulkBatchPlanBuilder.IsEligible(table, rows, ctx, out _))
                {
                    // Such a run must be undoable. A host's wrapped connection may offer no savepoints.
                    if (!transaction.SupportsSavepoints)
                        return null;
                    BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch? planned = null;
                    var whole = await UndoableAsync(transaction, WriteRunSavepoint, transactionState, ct, async () =>
                    {
                        planned = await BulkBatch.BulkBatchPlanBuilder.TryBuildAsync(table, rows, ctx, checks);
                        if (planned is null || checks.StoredRowRead)
                            return null;
                        var applied = await ApplyRunsAsync(
                            ctx, executor, planned, MutationNotifier.RecordsHistory(ctx.Services, table), writeScope, new MutationSetContext
                            {
                                Table = table,
                                Rows = Array.Empty<MutationSetRow>(),
                                UserContext = ctx.UserContext,
                                Connection = conn,
                                Transaction = transaction,
                                Model = ctx.Model,
                                Dialect = ctx.ConnFactory.Dialect,
                                ConnFactory = ctx.ConnFactory,
                                TransactionState = transactionState,
                                CancellationToken = ct,
                            });
                        return applied is not null && await TenantForeignKeyMutationTransformer.AcceptedReferencesHoldAsync(checks)
                            ? applied
                            : null;
                    });
                    if (whole is not null)
                        return (whole.TotalAffected, OutcomesOf(planned!, whole));
                    ctx.Services?.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.BulkBatch").LogDebug(
                        "Bulk batch of {Rows} rows for {Table} left the fast path; its rows are written one by one", rows.Count, table.DbName);
                    return null;
                }
                try
                {
                    built = await BulkBatch.BulkBatchPlanBuilder.TryBuildAsync(table, rows, ctx, checks);
                }
                catch (Exception ex) when (ex is BifrostExecutionError && !CausedByDatabase(ex) || IsAnswerToAStoredRowRead(ex, checks))
                {
                    return null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ctx.Operation is null && !IsOfTheMoment(ex))
                {
                    // The database refused a value a check read by, which SQL Server reports with no
                    // SQLSTATE to tell it by. Nothing is written yet: the per-row run names the action.
                    throw new FastPathRefusal(AsBifrostError(ex));
                }
                // A row judged by a stored row of this table: an earlier row of the batch, or its
                // trigger, may write that row before this one applies.
                if (built is null || checks.StoredRowRead)
                    return null;
                try
                {
                    var result = await JoinBulkAsync(table, ctx, executor, built, conn, transaction);
                    if (result is null)
                        return null;
                    // A trigger of this table moved a parent to another tenant: a row after it may
                    // name a parent that is no longer the caller's, which the per-row run decides.
                    // A host operation has no second run, so there the batch is refused.
                    if (!await TenantForeignKeyMutationTransformer.AcceptedReferencesHoldAsync(checks))
                    {
                        if (ctx.Operation is null)
                            throw new FastPathRefusal(ParentMoved());
                        throw ParentMoved();
                    }
                    return (result.TotalAffected, OutcomesOf(built, result));
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not FastPathRefusal && ctx.Operation is null)
                {
                    var error = AsBifrostError(ex);
                    if (IsRowRefusal(error, ctx.Model))
                        throw new FastPathRefusal(error);
                    throw;
                }
            }
        }

        /// <summary>
        /// Runs <paramref name="attempt"/>, a whole operation scope around one batch, and runs it
        /// once more with <see cref="MutationPipelineContext.PerRowOnly"/> when the database
        /// refused a row of the set-based fast path. The first scope has rolled back whole, the
        /// operation id's claim included, so nothing was written; the second claims the id again,
        /// so a concurrent request that recorded it meanwhile is answered from its record. The
        /// per-row run fails at, and names, the action that breaks the rule.
        /// </summary>
        /// <param name="attempt">Runs the scope; its argument is the per-row flag to pass on.</param>
        public static async Task<object?> ExecuteRecordedBatchAsync(Func<bool, Task<object?>> attempt)
        {
            try
            {
                return await attempt(false);
            }
            catch (FastPathRefusal)
            {
                return await attempt(true);
            }
        }

        /// <summary>A row refusal of the set-based fast path inside a scope that is to be run again per row.</summary>
        private sealed class FastPathRefusal(BifrostExecutionError refusal) : BifrostExecutionError(refusal.Message, refusal);

        /// <summary>
        /// Runs the built plan through the provider's set-based executor and fans the result
        /// out to the same post-commit observers the per-row path notifies. Returns null ONLY
        /// for a staging-phase failure (<see cref="BulkBatch.BulkBatchStagingException"/> —
        /// nothing written, the per-row path may safely run the batch instead); any failure
        /// inside the inline transaction propagates as the batch's error.
        /// </summary>
        private static async Task<int?> TryExecuteBulkAsync(
            IDbTable table, MutationPipelineContext ctx,
            BulkBatch.IBulkBatchExecutor executor, BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built)
        {
            var ct = ctx.CancellationToken;
            var logger = ctx.Services?.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.BulkBatch");
            BulkBatch.BulkBatchResult result;
            if (ctx.WriteScope is { } scope)
            {
                BulkBatch.BulkBatchResult? joined = null;
                // JoinAsync marks the scope faulted on any failure that reaches it. A staging
                // failure never does (JoinBulkAsync).
                await scope.JoinAsync(async (conn, transaction) =>
                    joined = await JoinBulkAsync(table, ctx, executor, built, conn, transaction));
                if (joined is null)
                    return null;
                result = joined;
            }
            else
            {
                try
                {
                    // Proved alive first: a staging failure runs the whole chain again per row.
                    await using var conn = await WriteConnection.OpenAsync(ctx.ConnFactory, ct);
                    using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
                    result = await executor.ExecuteAsync(built.Plan, conn, ct);
                }
                catch (BulkBatch.BulkBatchStagingException ex)
                {
                    LogStagingFallback(logger, table, built, ex);
                    return null;
                }
                catch (BifrostExecutionError)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw BifrostExecutionError.FromDatabaseException(ex);
                }
            }

            // A joined run logged its load in JoinBulkAsync.
            if (ctx.WriteScope is null)
                LogStagingLoad(logger, table, built, result);

            var outcomes = OutcomesOf(built, result);
            if (ctx.WriteScope is { } committing)
                committing.AfterCommit(async () => await NotifyObserversAsync(ctx.Services, ctx.Model, table, outcomes, ctx.UserContext));
            else
                await NotifyObserversAsync(ctx.Services, ctx.Model, table, outcomes, ctx.UserContext);
            return result.TotalAffected;
        }

        /// <summary>A staging failure is a warning; two spellings of one key are the caller's data, and an index that ignores duplicates the table's.</summary>
        private static void LogStagingFallback(
            ILogger? logger, IDbTable table, BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built, BulkBatch.BulkBatchStagingException ex)
        {
            if (ex is BulkBatch.BulkBatchKeyCollisionException)
                logger?.LogDebug("Bulk batch fast path skipped for {Table}: two actions have keys the database compares as equal", table.DbName);
            else if (ex is BulkBatch.BulkBatchDropsRowsException)
                logger?.LogDebug("Bulk batch fast path skipped for {Table}: a unique index ignores duplicate rows", table.DbName);
            else
                logger?.LogWarning(ex,
                    "Bulk batch staging failed for {Table}; running the {Rows}-row batch on the per-row path instead",
                    table.DbName, built.Plan.Rows.Count);
        }

        /// <summary>
        /// Runs the plan on an open transaction (a scope's, or the batch's own). Null when the
        /// executor cannot join it or its staging failed: the executor rolled back to its
        /// savepoint, so the transaction is clean and the per-row path runs the batch on it.
        /// </summary>
        private static async Task<BulkBatch.BulkBatchResult?> JoinBulkAsync(
            IDbTable table, MutationPipelineContext ctx, BulkBatch.IBulkBatchExecutor executor,
            BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built, DbConnection conn, DbTransaction transaction)
        {
            var logger = ctx.Services?.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.BulkBatch");
            try
            {
                using var sqlTime = Observers.EngineWriteMeasurement.TimeSql();
                var result = await executor.TryExecuteInTransactionAsync(built.Plan, conn, transaction, ctx.CancellationToken);
                if (result is not null)
                    LogStagingLoad(logger, table, built, result);
                return result;
            }
            catch (BulkBatch.BulkBatchStagingException ex)
            {
                LogStagingFallback(logger, table, built, ex);
                return null;
            }
        }

        /// <summary>
        /// Applies the plan of a table with change history, a write scope, a state machine or <c>policy-self-deny</c>, one run at a time: the run's rows are read and locked, written by one statement, checked, read
        /// back and recorded together, before the next run starts, so a run sees what the runs before it
        /// did. Null when only the per-row order can give the answer or the trail; the caller then
        /// undoes everything this wrote.
        /// </summary>
        private static async Task<BulkBatch.BulkBatchResult?> ApplyRunsAsync(
            MutationPipelineContext ctx, BulkBatch.IBulkBatchExecutor executor,
            BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built, bool records,
            WriteScopeGuard.WriteRunScope scope, MutationSetContext set)
        {
            var total = 0;
            var affected = new List<int>();
            var load = BulkBatch.BulkStagingLoad.Stream;
            foreach (var group in built.Plan.Groups)
            {
                var rows = built.Plan.Rows.Where(r => r.Group == group.Id).ToList();
                // One row's delete can cascade to, or be refused for, a later row of the run. The
                // statement deletes them together and shows neither.
                if (group.Op == BulkBatch.BulkOpCode.Delete && rows.Count > 1 && ReferencesItself(set.Table))
                    return null;
                // A foreign key that follows an updated column writes other rows with it: a later row of
                // the run, or a membership its scope reads.
                if (group.Op == BulkBatch.BulkOpCode.Update && rows.Count > 1 && IsFollowed(set.Table, group.SetColumns))
                    return null;
                // A statement checks a foreign key of the table to itself when it ends, a row's undo at
                // once: only an order that single writes can take can be undone.
                if (group.Op == BulkBatch.BulkOpCode.Update && rows.Count > 1 && SetsAReferenceToItself(set.Table, group.SetColumns)
                    && MutationNotifier.RecordsUndoOfRuns(ctx.Services, set.Table))
                    return null;
                // A soft delete is staged as the update it is, and recorded as one.
                var operation = group.Op == BulkBatch.BulkOpCode.Delete ? MutationType.Delete : MutationType.Update;
                var keys = rows.Select(r => r.Values).ToList();
                var scoped = scope.Binds
                    ? await scope.BeginAsync(operation == MutationType.Delete, group.SetColumns, keys, built.PriorScopes[group.Id])
                    : null;
                if (scope.Binds && scoped is null)
                    return null;
                // The rows were judged by what they held before the batch wrote anything. That goes for a run
                // that leaves the state alone too: a host's transformer may judge it by CurrentRow. A soft
                // delete is staged as an update and is judged by no state, here as in a single write.
                var judged = group.Op == BulkBatch.BulkOpCode.Update && built.States is { } loaded
                    ? keys.Where(loaded.Judged).ToList()
                    : new List<IReadOnlyDictionary<string, object?>>();
                var states = judged.Count > 0 ? built.States : null;
                if (states is not null && group.Id > 0 && !await states.StillAsJudgedAsync(judged))
                    return null;
                var captured = records
                    ? await Modules.History.HistoryMutationHook.CaptureWriteRunAsync(set, keys)
                    : null;
                var run = built with { Plan = built.Plan with { Rows = rows, Groups = new[] { group with { ReturnsRowVersion = records } } } };
                if (await JoinBulkAsync(set.Table, ctx, executor, run, set.Connection, set.Transaction!) is not { } result)
                    return null;

                // Every row of the run is written exactly once, or the order matters: two spellings of
                // one stored key reach one row, which the statement writes once, and a trigger may
                // have made a row match after the statement passed it by. Under a write scope, a row
                // that was not written may also be one to refuse.
                if (result.AffectedSeqs.Count != rows.Count || result.AffectedSeqs.Distinct().Count() != rows.Count)
                    return null;
                // The write scope judges the rows as written, before anything records them.
                if (scoped is not null && !await scoped.StillHoldsAsync())
                    return null;
                if (states is not null && rows.Count > 1 && !await states.StoredAsWrittenAsync(group.SetColumns, judged))
                    return null;
                if (built.SelfDenyRules[group.Id] is { } selfDeny && rows.Count > 1 && !await SelfDenyGuard.RunIsNotOwnAsync(set, selfDeny, keys))
                    return null;
                if (captured is not null)
                {
                    if (result.RowVersions is not { } versions)
                        return null;
                    var changed = result.AffectedSeqs.Zip(versions, (seq, version) => (Seq: seq, Version: version)).OrderBy(r => r.Seq).ToList();
                    var values = rows.ToDictionary(r => r.Seq, r => r.Values);
                    var written = set with
                    {
                        Rows = changed.Select(r => new MutationSetRow(
                            operation, built.Outcomes[r.Seq].Data, Key: null, MutationObserverContext.NewMutationState())).ToList(),
                    };
                    var images = await Modules.History.HistoryMutationHook.TryRecordWriteRunAsync(
                        written, operation, captured, changed.Select(r => values[r.Seq]).ToList(), changed.Select(r => r.Version).ToList());
                    if (images is null)
                        return null;
                    if (MutationNotifier.RecordsUndoOfRuns(ctx.Services, set.Table))
                        await Modules.Deferred.DeferredDeltaMutationHook.RecordRunAsync(
                            written, images, set.Dialect!.OrderedInsertReturningParameterLimit!.Value);
                }

                total += result.TotalAffected;
                affected.AddRange(result.AffectedSeqs);
                load = result.StagingLoad;
            }
            return new BulkBatch.BulkBatchResult(total, affected, load);
        }

        private static bool ReferencesItself(IDbTable table)
            => table.SingleLinks.Values.Any(link => DbTable.MayHoldTheSameRows(link.ParentTable, table));

        /// <summary>Whether the run sets a column at either end of a foreign key of the table to itself, or one computed there.</summary>
        private static bool SetsAReferenceToItself(IDbTable table, IReadOnlyList<string> setColumns)
            => table.SingleLinks.Values
                .Where(link => DbTable.MayHoldTheSameRows(link.ParentTable, table))
                .SelectMany(link => link.ChildIds.Concat(link.ParentIds))
                .Any(c => c.IsComputed || setColumns.Contains(c.ColumnName, StringComparer.OrdinalIgnoreCase));

        /// <summary>Whether a foreign key follows a column the run sets, or one the database computes from others.</summary>
        private static bool IsFollowed(IDbTable table, IReadOnlyList<string> setColumns)
            => table is DbTable { FollowedOnUpdate.Count: > 0 } followed
               && followed.FollowedOnUpdate.Any(c => setColumns.Contains(c, StringComparer.OrdinalIgnoreCase)
                   || (table.ColumnLookup.TryGetValue(c, out var column) && column.IsComputed));

        private static void LogStagingLoad(
            ILogger? logger, IDbTable table, BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built, BulkBatch.BulkBatchResult result)
        {
            if (result.StagingLoad.Streamed)
                logger?.LogDebug("Bulk batch for {Table} streamed {Rows} rows into staging", table.DbName, built.Plan.Rows.Count);
            else
                logger?.LogWarning(
                    "Bulk batch for {Table} loaded {Rows} rows with the chunked INSERT, not the streaming load: {Reason}",
                    table.DbName, built.Plan.Rows.Count, result.StagingLoad.ChunkedReason);
        }

        /// <summary>What each staged action did, for the post-commit observers.</summary>
        private static List<BatchActionOutcome> OutcomesOf(
            BulkBatch.BulkBatchPlanBuilder.BuiltBulkBatch built, BulkBatch.BulkBatchResult result)
        {
            // Inserts always land exactly one row (a failure aborted the transaction);
            // updates/deletes report per-row via the executor's affected seq entries — one per
            // affected target row — so a scoped-away row notifies observers with Affected 0
            // and a multi-row match reports its true count, matching the per-row path.
            var affectedBySeq = result.AffectedSeqs
                .GroupBy(s => s)
                .ToDictionary(g => g.Key, g => g.Count());
            return built.Outcomes
                .Select(o => new BatchActionOutcome(
                    o.MutationType == MutationType.Insert ? 1 : affectedBySeq.GetValueOrDefault(o.Seq),
                    o.MutationType, o.Data, o.Transition))
                .ToList();
        }

        private static async ValueTask NotifyObserversAsync(
            IServiceProvider? services,
            IDbModel model,
            IDbTable table,
            IReadOnlyList<BatchActionOutcome> outcomes,
            IDictionary<string, object?> userContext)
        {
            if (services is null || outcomes.Count == 0) return;

            var mutationObservers = MutationNotifier.ObserversAfterCommit<MutationObservers>(services);
            var transitionObservers = MutationNotifier.ObserversAfterCommit<StateTransitionObservers>(services);
            var triggersSuppressed = MutationNotifier.IsWorkflowTriggerSuppressed(userContext);

            foreach (var outcome in outcomes)
            {
                // A scoped-away action changed no row: no observer, workflow or transition
                // hears about it (the single-row pipeline applies the same gate).
                if (outcome.Affected <= 0)
                    continue;
                if (mutationObservers is not null && !triggersSuppressed)
                {
                    await mutationObservers.NotifyAsync(new MutationObserverContext
                    {
                        Model = model,
                        Table = table,
                        MutationType = outcome.MutationType,
                        Data = outcome.Data,
                        Result = outcome.Affected,
                        AffectedRows = outcome.Affected,
                        UserContext = userContext,
                        // Post-commit: no hook phase pairs with this notification, so the
                        // bag is fresh and empty (see MutationNotifier.NotifyMutationAsync).
                        MutationState = MutationObserverContext.NewMutationState(),
                    });
                }
                if (outcome.Transition is not null && transitionObservers is not null)
                {
                    await transitionObservers.NotifyAsync(outcome.Transition, userContext);
                }
            }
        }

        /// <summary>
        /// The invariant-per-batch collaborators every per-action executor needs:
        /// the target table/dialect/model, the shared connection + transaction all
        /// actions commit through, the captured user/transform contexts, the batch-wide
        /// module arguments, and the cancellation token. Bundled so the executors take
        /// only their per-action data dictionary.
        /// </summary>
        private sealed record BatchExecutionContext(
            IDbTable Table,
            IMutationTransformers MutationTransformers,
            IDbModel Model,
            ISqlDialect Dialect,
            DbConnection Conn,
            DbTransaction Transaction,
            IDictionary<string, object?> UserContext,
            MutationTransformContext TransformContext,
            IReadOnlyDictionary<string, object?> ModuleArguments,
            CancellationToken Ct,
            IDbConnFactory ConnFactory,
            // Per-TRANSACTION state, shared by every action of the batch (the deferred held
            // change set). Per-ACTION state is TransformContext.MutationState, fresh per action.
            IDictionary<string, object?> TransactionState,
            // Every row the batch changed so far, in action order, for the set-aware hooks.
            List<MutationSetRow> SetRows);

        /// <summary>
        /// Per-ACTION state: one bag the action's chain and both hook phases share, fresh for
        /// every row so one action's state is never read as the next's.
        /// </summary>
        private static BatchExecutionContext WithFreshMutationState(BatchExecutionContext ctx) => ctx with
        {
            TransformContext = ctx.TransformContext.With(mutationState: MutationObserverContext.NewMutationState()),
        };

        /// <summary>
        /// A run of consecutive inserts as one write: each row runs the transformer chain and the
        /// before-commit hooks with its own state bag (a refusal of any row refuses the batch
        /// before anything is written), a row the approval gate diverts is held, and the rest are
        /// written by one multi-row <c>INSERT … RETURNING</c> per distinct column set, their keys
        /// joining the set the set-aware hooks receive. Only taken when no per-row in-transaction
        /// hook applies (each would need its call before the next row's statement), the
        /// change-history writer aside: with <paramref name="recordsHistory"/> it records the whole
        /// run after it is written, and only adjacent rows of one column set share a statement.
        /// A table with a write scope is checked as a run (<see cref="WriteScopeGuard.InsertRunCheck"/>).
        /// Null when it cannot be recorded (a trigger changed a row), when its scope is not plain, or
        /// when a trigger moved a parent a row was accepted for: the run is then the caller's to undo.
        /// The run ends before the first row whose transformer read what the database stores
        /// (<see cref="MutationTransformContext.StoredRowRead"/>), which this run has yet to write: it
        /// answers with one outcome for each row before that one, and the rest are the caller's to write.
        /// </summary>
        private static async Task<List<BatchActionOutcome>?> ExecuteInsertRun(
            BatchExecutionContext ctx, IReadOnlyList<BatchAction> rows, bool recordsHistory)
        {
            var outcomes = new List<BatchActionOutcome>(rows.Count);
            var written = new List<(Dictionary<string, object?> Data, IDictionary<string, object?> State, StateTransitionInfo? Transition, int Index)>();
            var scopeChecks = new List<(IReadOnlyDictionary<string, object?> Data, WriteScopeGuard.InsertedRowCheck? Check)>();
            foreach (var row in rows)
            {
                var judged = await AtAction(row.Index, async () =>
                {
                    var rowContext = WithFreshMutationState(ctx);
                    MutationTransformResult transformResult;
                    try
                    {
                        transformResult = await ctx.MutationTransformers.TransformAsync(
                            ctx.Table, MutationType.Insert, row.Data, rowContext.TransformContext);
                    }
                    catch (Exception ex) when (IsAnswerToAStoredRowRead(ex, ctx.TransformContext))
                    {
                        return false;
                    }
                    if (ctx.TransformContext.StoredRowRead)
                        return false;
                    transformResult.ThrowIfDenied();
                    var hookContext = HookContext(rowContext, MutationType.Insert, transformResult.Data);
                    await MutationNotifier.RunBeforeCommitHooksAsync(ctx.TransformContext.Services, hookContext);
                    if (ApprovalInterceptMutationHook.TryGetDivertMessage(hookContext, out var divertMessage))
                        outcomes.Add(new BatchActionOutcome(0, MutationType.Insert, transformResult.Data, null, divertMessage));
                    else
                    {
                        written.Add((transformResult.Data, rowContext.TransformContext.MutationState, transformResult.StateTransition, row.Index));
                        scopeChecks.Add((transformResult.Data, transformResult.InsertedRowCheck));
                    }
                    return true;
                });
                if (!judged)
                    break;
            }
            if (written.Count == 0)
                return outcomes;

            // One check stands for the run only when every row carries it.
            if (scopeChecks.Any(c => c.Check is null) && scopeChecks.Any(c => c.Check is not null))
                return null;
            var scope = WriteScopeGuard.InsertedRowCheck.ForRun(scopeChecks, ctx.Dialect.OrderedInsertReturningParameterLimit!.Value);
            if (scope is not null && !await scope.ProposedInScopeAsync())
                return null;

            var keepsUndoRecords = recordsHistory && MutationNotifier.RecordsUndoOfRuns(ctx.TransformContext.Services, ctx.Table);
            var imageColumns = recordsHistory
                ? Modules.History.HistoryMutationHook.InsertRunColumns(ctx.Table, keepsUndoRecords)
                : Array.Empty<string>();
            var keys = new object?[written.Count];
            var images = new IReadOnlyDictionary<string, object?>[imageColumns.Count == 0 ? 0 : written.Count];
            // A run of such a table is written in document order, so a generated key and an insert trigger
            // answer as they do row by row: only neighbours share a statement there.
            var keepsOrder = BulkBatch.BulkBatchPlanBuilder.AppliesRunByRun(ctx.TransformContext.Services, ctx.Table);
            var stretch = 0;
            var lastColumns = "";
            (string Columns, int Stretch) GroupOf(int i)
            {
                var columns = MutationCommandExecutor.ColumnSetKey(written[i].Data);
                if (keepsOrder && columns != lastColumns)
                    stretch++;
                lastColumns = columns;
                return (columns, stretch);
            }
            foreach (var group in Enumerable.Range(0, written.Count).GroupBy(GroupOf))
            {
                var indices = group.ToList();
                var (groupKeys, groupImages) = await InsertGroupAsync(
                    ctx, indices.Select(i => (written[i].Data, written[i].Index)).ToList(), imageColumns);
                for (var g = 0; g < indices.Count; g++)
                {
                    keys[indices[g]] = groupKeys[g];
                    if (images.Length > 0)
                        images[indices[g]] = groupImages[g];
                }
            }
            // The write scope judges the rows as written, before anything records them.
            if (scope is not null && !await scope.StoredInScopeAsync(keys))
                return null;
            if (!await TenantForeignKeyMutationTransformer.AcceptedReferencesHoldAsync(ctx.TransformContext))
                return null;
            var setRows = written
                .Select((w, i) => new MutationSetRow(MutationType.Insert, w.Data, keys[i], w.State))
                .ToList();
            if (images.Length > 0)
            {
                var set = SetContext(ctx, setRows);
                var parameterLimit = ctx.Dialect.OrderedInsertReturningParameterLimit!.Value;
                if (await Modules.History.HistoryMutationHook.TryRecordInsertRunAsync(set, images, parameterLimit) is not { } stored)
                    return null;
                if (keepsUndoRecords)
                    await Modules.Deferred.DeferredDeltaMutationHook.RecordRunAsync(set, stored, parameterLimit);
            }
            ctx.SetRows.AddRange(setRows);
            for (var i = 0; i < written.Count; i++)
            {
                outcomes.Add(new BatchActionOutcome(1, MutationType.Insert, written[i].Data, written[i].Transition));
            }
            return outcomes;
        }

        private const string InsertRunSavepoint = "bifrost_insert_run";

        /// <summary>
        /// <see cref="ExecuteInsertRun"/> under a savepoint, for a table that records change history,
        /// has a write scope, or whose rows' parents are checked. When the run does not stand whole, or anything refuses it,
        /// it is undone and its rows are written, judged and recorded one by one: the images, the outcome and the action a
        /// refusal names are then those of the per-row order. A cancellation, a deadlock or a
        /// timeout is no row's refusal and propagates.
        /// </summary>
        private static async Task<List<BatchActionOutcome>> ExecuteUndoableInsertRun(
            BatchExecutionContext ctx, BatchExecutionContext runContext, IReadOnlyList<BatchAction> rows, bool recordsHistory)
        {
            if (await UndoableAsync(ctx.Transaction, InsertRunSavepoint, ctx.TransactionState, ctx.Ct,
                    () => ExecuteInsertRun(runContext, rows, recordsHistory)) is { } recorded)
                return recorded;

            var outcomes = new List<BatchActionOutcome>(rows.Count);
            foreach (var row in rows)
            {
                if (await AtAction(row.Index, () => ExecuteAction(WithFreshMutationState(ctx), row)) is { } outcome)
                    outcomes.Add(outcome);
            }
            return outcomes;
        }

        private const string WriteRunSavepoint = "bifrost_write_run";

        /// <summary>
        /// Runs <paramref name="run"/> under a savepoint and keeps what it wrote when it answers. When
        /// it answers null or anything refuses it, all it wrote is undone and the answer is null: the
        /// caller writes the rows one by one, which names a refused one. A deadlock or a timeout is
        /// the batch's error, as is a cancelled request. What the run put into
        /// <paramref name="transactionState"/> speaks of undone rows (a change set it opened), so the bag
        /// goes back with them.
        /// </summary>
        private static async Task<T?> UndoableAsync<T>(
            DbTransaction transaction, string savepoint, IDictionary<string, object?> transactionState,
            CancellationToken ct, Func<Task<T?>> run) where T : class
        {
            var stateBefore = transactionState.ToList();
            await transaction.SaveAsync(savepoint, ct);
            Exception? refusal = null;
            try
            {
                if (await run() is { } answer)
                {
                    await transaction.ReleaseAsync(savepoint, ct);
                    return answer;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsOfTheMoment(ex))
            {
                refusal = ex;
            }

            try
            {
                await transaction.RollbackAsync(savepoint, ct);
            }
            catch (Exception ex) when (refusal is not null && ex is not OperationCanceledException)
            {
                // The connection is gone, and the first error says why.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
            }
            transactionState.Clear();
            foreach (var (key, value) in stateBefore)
                transactionState[key] = value;
            return null;
        }

        /// <summary>A deadlock, a statement timeout or a lock-wait timeout: about the moment, not about any row.</summary>
        private static bool IsOfTheMoment(Exception ex)
            => IsLockWaitTimeout(ex) || (ex as BifrostExecutionError ?? BifrostExecutionError.FromDatabaseException(ex)).ErrorCode
                is BifrostExecutionError.SaveConflictCode or BifrostExecutionError.StatementTimeoutCode;

        /// <summary>
        /// True when the database gave up waiting for a lock, so asking again would wait again:
        /// PostgreSQL SQLSTATE 55P03, MySQL error 1205, SQL Server error 1222. Read where
        /// <see cref="BifrostExecutionError.IsDeadlockVictim"/> reads the driver's code.
        /// </summary>
        internal static bool IsLockWaitTimeout(Exception? ex)
        {
            for (; ex is not null; ex = ex.InnerException)
            {
                if (ex is DbException db
                    && (db.SqlState == "55P03" || db.Data["Server Error Code"] is 1205 || db.Data["HelpLink.EvtID"] is "1222"))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True when a set-based statement's failure is a refusal of some row rather than of the
        /// batch: a classified constraint violation, a value the column cannot hold
        /// (<c>INVALID_VALUE</c>, such as a label an enum lacks), a stale concurrency token
        /// (<c>CONFLICT</c>), or a trigger's own refusal: a driver error the model declares in
        /// <c>db-refusal</c>, or whose code it lists in <c>db-error-passthrough</c>, which the
        /// GraphQL answer words as <c>VALIDATION_FAILED</c>. The per-row replay names the refused action.
        /// An error of a trigger that cannot take several rows counts too: single writes may pass it.
        /// </summary>
        private static bool IsRowRefusal(BifrostExecutionError error, IDbModel model)
            => error.ConstraintViolation is not null
               || error.ErrorCode is BifrostExecutionError.InvalidValueCode or BifrostExecutionError.ConflictCode
               || IsRowErrorState(error)
               || IsSharedStatementError(error)
               || DeclaredRefusals.FromPrefix(error, model) is not null
               || BifrostExecutionError.FromListedDatabaseError(error, DatabaseErrorMapping.PassthroughCodes(model)) is not null;

        /// <summary>The refusal of a batch whose trigger moved a parent out of the caller's tenant, where no per-row run can name the row.</summary>
        private static BifrostExecutionError ParentMoved()
            => new(TenantForeignKeyMutationTransformer.RefusalMessage) { ErrorCode = BifrostExecutionError.AccessDeniedCode };

        private static BifrostExecutionError AsBifrostError(Exception ex)
            => ex as BifrostExecutionError ?? BifrostExecutionError.FromDatabaseException(ex);

        /// <summary>
        /// True when a transformer that read what the database stores refused a row by throwing, in a
        /// phase that has written none of the batch's rows. Not for a statement the database refused,
        /// which may have ended the transaction.
        /// </summary>
        private static bool IsAnswerToAStoredRowRead(Exception ex, MutationTransformContext context)
            => context.StoredRowRead && ex is not OperationCanceledException && !CausedByDatabase(ex);

        /// <summary>True when a driver error lies behind <paramref name="error"/>, so a transaction it ran in may be aborted.</summary>
        private static bool CausedByDatabase(Exception? error)
        {
            for (; error is not null; error = error.InnerException)
            {
                if (error is DbException)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A SQLSTATE that speaks of a value or a row whatever the model lists: a data exception
        /// (class 22), an integrity violation (class 23, NOT NULL among them) or a routine's own
        /// raise (PostgreSQL P0001, MySQL 45000). SQL Server reports no SQLSTATE.
        /// </summary>
        private static bool IsRowErrorState(Exception? error)
        {
            for (; error is not null; error = error.InnerException)
            {
                if (error is DbException { SqlState: { } state })
                    return state is "P0001" or "45000"
                        || state.StartsWith("22", StringComparison.Ordinal)
                        || state.StartsWith("23", StringComparison.Ordinal);
            }
            return false;
        }

        /// <summary>
        /// The database's error for a trigger that meets several rows of one statement where it can take
        /// one: PostgreSQL 27000 (it changed a row the statement was still to write), 21000 (a subquery
        /// gave several rows) and P0003 (<c>INTO STRICT</c> met several), and SQL Server's 512 (a subquery
        /// over <c>inserted</c> gave several) and numbers from 50000 up, a trigger's own <c>THROW</c> or
        /// <c>RAISERROR</c>, which may refuse several rows as such. Listed by code, because the batch is then run again: an error
        /// that may come after the commit, such as a lost connection, must never be.
        /// </summary>
        private static bool IsSharedStatementError(Exception? error)
        {
            for (; error is not null; error = error.InnerException)
            {
                if (error is DbException db)
                    return db.SqlState is "27000" or "21000" or "P0003"
                        || (int.TryParse(db.Data["HelpLink.EvtID"] as string, out var number) && number is 512 or >= 50000);
            }
            return false;
        }

        /// <summary>
        /// Runs one action's work and stamps any error it raises with the action's position
        /// (<see cref="BifrostExecutionError.ActionIndex"/>). A driver exception is classified
        /// here, by the same <see cref="BifrostExecutionError.FromDatabaseException"/> the
        /// enclosing transaction would apply, so the classified error carries the index too.
        /// Cancellation propagates untouched.
        /// </summary>
        private static async Task<T> AtAction<T>(int index, Func<Task<T>> work)
        {
            try
            {
                return await work();
            }
            catch (BifrostExecutionError ex)
            {
                if (index >= 0)
                    ex.ActionIndex ??= index;
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var error = BifrostExecutionError.FromDatabaseException(ex);
                if (index >= 0)
                    error.ActionIndex = index;
                throw error;
            }
        }

        private const string InsertGroupSavepoint = "bifrost_insert_group";

        /// <summary>
        /// Writes one column-set group of an insert run as one multi-row statement. A single row
        /// is its own action, so its failure carries that action's index. Several rows share the
        /// statement, and a database refusal of it cannot say which row broke the rule: on a
        /// transaction with savepoints the group runs under one, and a refusal rolls back to it
        /// and replays the rows one by one, so the error is raised by, and names, the first row
        /// the database refuses. A transaction without savepoints leaves the refusal without
        /// an index.
        /// </summary>
        private static async Task<(object?[] Keys, IReadOnlyDictionary<string, object?>[] Images)> InsertGroupAsync(
            BatchExecutionContext ctx, IReadOnlyList<(Dictionary<string, object?> Data, int Index)> rows,
            IReadOnlyCollection<string> imageColumns)
        {
            async Task<(object?[] Keys, IReadOnlyDictionary<string, object?>[] Images)> Insert(
                IReadOnlyList<(Dictionary<string, object?> Data, int Index)> group)
                => await MutationCommandExecutor.ExecuteInsertManyReturning(
                    ctx.Conn, ctx.Transaction, ctx.Dialect, ctx.Table, group[0].Data.Keys.ToList(),
                    group.Select(r => (IReadOnlyDictionary<string, object?>)r.Data).ToList(), imageColumns, ctx.Ct,
                    scopeIsChecked: true);

            if (rows.Count == 1)
                return await AtAction(rows[0].Index, () => Insert(rows));
            // Only PostgreSQL shares insert statements today (CanInsertMany), and Npgsql takes
            // savepoints. A provider whose DbTransaction has none throws NotSupportedException:
            // its shared statement's refusal then carries no index.
            try
            {
                await ctx.Transaction.SaveAsync(InsertGroupSavepoint, ctx.Ct);
            }
            catch (NotSupportedException)
            {
                return await Insert(rows);
            }
            Exception shared;
            try
            {
                var keys = await Insert(rows);
                await ctx.Transaction.ReleaseAsync(InsertGroupSavepoint, ctx.Ct);
                return keys;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not BifrostExecutionError
                                       && !IsOfTheMoment(ex))
            {
                // A deadlock or a timeout is not any row's refusal: it propagates, and the batch rolls back.
                shared = ex;
            }

            await ctx.Transaction.RollbackAsync(InsertGroupSavepoint, ctx.Ct);
            foreach (var row in rows)
                await AtAction(row.Index, () => Insert(new[] { row }));
            // Every row went in alone: the shared statement's refusal did not come from one
            // row (or the state moved under it). Raise it unattributed; the batch rolls back.
            throw BifrostExecutionError.FromDatabaseException(shared);
        }

        private static MutationSetContext SetContext(BatchExecutionContext ctx, IReadOnlyList<MutationSetRow> rows) => new()
        {
            Table = ctx.Table,
            Rows = rows,
            UserContext = ctx.UserContext,
            Connection = ctx.Conn,
            Transaction = ctx.Transaction,
            Model = ctx.Model,
            Dialect = ctx.Dialect,
            ConnFactory = ctx.ConnFactory,
            TransactionState = ctx.TransactionState,
            CancellationToken = ctx.Ct,
        };

        private static MutationObserverContext HookContext(BatchExecutionContext ctx, MutationType type, IDictionary<string, object?> data) => new()
        {
            Table = ctx.Table,
            MutationType = type,
            Data = data,
            Result = null,
            UserContext = ctx.UserContext,
            Connection = ctx.Conn,
            Transaction = ctx.Transaction,
            Model = ctx.Model,
            Dialect = ctx.Dialect,
            ConnFactory = ctx.ConnFactory,
            CancellationToken = ctx.Ct,
            // Per-ACTION scratchpad, shared with this action's transformer chain and fresh
            // for every row, so one action's before-image, divert signal, or logical verb can
            // never be read as the next action's.
            MutationState = ctx.TransformContext.MutationState,
            TransactionState = ctx.TransactionState,
        };

        private static async Task<BatchActionOutcome?> ExecuteAction(BatchExecutionContext ctx, BatchAction action)
        {
            return action.Action switch
            {
                MutationAction.Insert => await ExecuteInsert(ctx, action.Data),
                MutationAction.Update => await ExecuteUpdate(ctx, action.Data),
                MutationAction.Delete => await ExecuteDelete(ctx, action.Data),
                MutationAction.Upsert => await ExecuteUpsert(ctx, action.Data),
                _ => null,
            };
        }

        /// <summary>
        /// The one hook choreography every batch write runs: before-commit hooks fire
        /// immediately before the write, the write executes, and the after-write
        /// in-transaction hooks (the CDC outbox writer, the history recorder) fire with its
        /// result — all on the batch's shared connection + transaction, the same seam the
        /// single-row pipeline offers, so a hook sees EVERY row of a batch and what it
        /// writes commits or rolls back with the whole batch. A veto (returned errors or a
        /// throw from either phase or the write itself) raises out of the enclosing
        /// transaction, so the whole batch rolls back: a batch is one transaction, and a
        /// row that must not be written cannot be written "except for the other rows
        /// around it". The context — including the state scratchpad that pairs a
        /// before-image with the write it preceded — is scoped per action, never per
        /// batch, so one row's before-image, approval divert signal, or logical verb can
        /// never be read as the next row's. Only the per-transaction bag (the deferred
        /// held change set) spans the batch.
        /// <paramref name="write"/> returns what the hooks get as the result, the generated
        /// identity for an insert (so the event can name the row) or the row count for an
        /// update/delete, and the rows the statement changed (so a zero-row no-op records nothing).
        /// </summary>
        private static async Task<(int Affected, string? PendingApproval)> RunHookedWriteAsync(
            BatchExecutionContext ctx, MutationType type, IDictionary<string, object?> data,
            Func<Task<(object? Result, int AffectedRows)>> write, MutationType? logicalType = null)
        {
            var hookContext = HookContext(ctx, type, data);
            if (logicalType is not null)
                ApprovalInterceptMutationHook.SetLogicalMutationType(hookContext, logicalType.Value);
            await MutationNotifier.RunBeforeCommitHooksAsync(ctx.TransformContext.Services, hookContext);
            // Approval gate: the action was enqueued as a pending change on the batch's shared
            // transaction. Skip its write (and the after-write hooks) so nothing applies; the
            // batch commits the pending row with the rest and surfaces pending-approval.
            if (ApprovalInterceptMutationHook.TryGetDivertMessage(hookContext, out var divertMessage))
                return (0, divertMessage);
            var (result, affected) = await write();
            // Per-row hooks run now, before the next row's statement; set-aware hooks get this
            // row with the rest once the batch is written.
            await MutationNotifier.RunPerRowInTransactionHooksAsync(ctx.TransformContext.Services, hookContext, result, affected);
            if (affected > 0)
                ctx.SetRows.Add(new MutationSetRow(
                    type, data, type == MutationType.Insert ? result : MutationCommandExecutor.KeyOf(ctx.Table, data), hookContext.MutationState));
            return (affected, null);
        }

        private static async Task<BatchActionOutcome?> ExecuteInsert(BatchExecutionContext ctx, Dictionary<string, object?> data)
        {
            // An insert with no columns is a real insert (every column from its default), as
            // on the single-row path, not a skipped action.
            var table = ctx.Table;
            var dialect = ctx.Dialect;

            // Mutation transformers (e.g. the authorization policy engine) gate
            // the insert before any SQL is built; non-empty Errors abort it.
            var transformResult = await ctx.MutationTransformers.TransformAsync(table, MutationType.Insert, data, ctx.TransformContext);
            transformResult.ThrowIfDenied();

            // Adopt the (possibly rewritten) data so transformer output — e.g.
            // enum-name → DB-value mapping — reaches the SQL. It is already keyed by
            // database column name: the chain rekeys once on the way in.
            data = transformResult.Data;

            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            var insertInto = MutationCommandExecutor.BuildInsertInto(dialect, table, tableRef, data.Keys);
            var returning = dialect.ReturningIdentityClauseFor(table.KeyColumns.Select(k => k.ColumnName).ToList());
            var (inserted, insertPending) = await RunHookedWriteAsync(ctx, MutationType.Insert, data, async () =>
            {
                var (identity, rows) = await MutationCommandExecutor.ExecuteInsert(
                    ctx.Conn, ctx.Transaction, dialect, insertInto, returning, data, ctx.Ct);
                // policy-write-scope judges the row as written, before the per-row hooks run.
                await transformResult.EnsureInsertedRowInScopeAsync(data, identity, rows);
                return (identity, rows);
            });
            if (insertPending is not null)
                return new BatchActionOutcome(0, MutationType.Insert, data, null, insertPending);
            return new BatchActionOutcome(inserted, MutationType.Insert, data, transformResult.StateTransition);
        }

        private static async Task<BatchActionOutcome?> ExecuteUpdate(BatchExecutionContext ctx, Dictionary<string, object?> data)
        {
            var table = ctx.Table;
            var dialect = ctx.Dialect;

            var caseData = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
            // keyData is DB-name space (drives WHERE + current-row load); the client's
            // key columns may arrive under their GraphQL field names, so map them.
            // standardData only gates the "is there anything to SET?" check; the real
            // SET list is re-derived from the chain's (DB-named) output below.
            var (keyData, standardData) = MutationArgumentBinder.SplitKeyAndSet(table, caseData);

            // Same rule as the single-row update (TableMutationPipeline): no key, a partial
            // composite key (it widens the WHERE, and the state-machine load reads by the same
            // predicate) or nothing to SET is answered by the chain first, then by its shape.
            if (!TableMutationPipeline.IsWritableUpdateShape(table, keyData, standardData))
            {
                await TableMutationPipeline.AnswerUnwritableUpdateShapeAsync(
                    ctx.MutationTransformers, table, caseData, keyData, standardData, ctx.TransformContext);
                return null;
            }

            // Scoped by the same chain-derived row scope the UPDATE below carries, so the
            // state gate cannot read a row this caller could not write (see
            // MutationCommandExecutor.LoadCurrentStateMachineRow). ctx.TransformContext
            // carries no CurrentRow, which is exactly what the scope probe needs.
            var currentRow = await MutationCommandExecutor.LoadCurrentStateMachineRow(
                ctx.Conn, ctx.Transaction, dialect, table, keyData,
                ctx.MutationTransformers, ctx.TransformContext, ctx.Ct);
            var updateTransformContext = currentRow is null
                ? ctx.TransformContext
                : ctx.TransformContext.With(currentRow: currentRow, moduleArguments: TransitionReason.ArgumentsOf(ctx.ModuleArguments));

            // Mutation transformers (e.g. the authorization policy engine) gate
            // the update before any SQL is built; non-empty Errors abort it.
            var transformResult = await ctx.MutationTransformers.TransformAsync(table, MutationType.Update, caseData, updateTransformContext);
            transformResult.ThrowIfDenied();

            // The transformer's AdditionalFilter (e.g. policy row-scope, soft-delete
            // IS NULL) is ANDed onto the WHERE clause so it narrows — never
            // replaces — the primary-key predicate.
            var additionalFilter = MutationCommandExecutor.RenderAdditionalFilter(transformResult.AdditionalFilter, dialect);

            // Adopt the (possibly rewritten) data so transformer output — e.g.
            // enum-name → DB-value mapping — reaches the SQL. It is database-named on
            // the way out of the chain. The non-key SET split is recomputed against the
            // (unchanged) primary-key set; enum columns are non-key.
            var updatedData = transformResult.Data;
            standardData = updatedData
                .Where(d => !keyData.ContainsKey(d.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            var sql = MutationCommandExecutor.BuildUpdateSql(dialect, table, tableRef, standardData.Keys, keyData, additionalFilter.WhereSuffix);
            var (affected, updatePending) = await RunHookedWriteAsync(ctx, MutationType.Update, updatedData, async () =>
            {
                await using var cmd = ctx.Conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Transaction = ctx.Transaction;
                AddParameters(cmd, updatedData);
                AddExtraParameters(cmd, additionalFilter.Parameters);
                var rows = await cmd.ExecuteCountedWriteAsync(dialect, ctx.Ct);

                // A zero-row update under a concurrency-token guard is a lost update, not a
                // silent no-op — see DbTableMutateResolver.UpdateObject. Throwing rolls back
                // the whole batch transaction, so a stale row aborts the batch. Raised
                // before the after-write hooks so no event records a rejected write.
                MutationCommandExecutor.EnsureAffectedRows(
                    rows, transformResult.ConflictOnNoRows, inferredTarget: false,
                    $"{table.TableSchema}.{table.DbName}");

                return (rows, rows);
            });
            if (updatePending is not null)
                return new BatchActionOutcome(0, MutationType.Update, updatedData, null, updatePending);
            return new BatchActionOutcome(affected, MutationType.Update, updatedData, transformResult.StateTransition);
        }

        private static async Task<BatchActionOutcome?> ExecuteDelete(BatchExecutionContext ctx, Dictionary<string, object?> data)
        {
            var table = ctx.Table;
            var dialect = ctx.Dialect;

            // Snapshot the columns the caller actually supplied (in DB-name space), captured
            // BEFORE the pipeline runs — the same contract as the single-row delete
            // (TableMutationPipeline.ExecuteDelete). These are the intended WHERE-predicate
            // columns. Columns a transformer stamps afterwards (audit updated_at/deleted_at,
            // soft-delete deleted_at/deleted_by) are NOT in this set and must never
            // contaminate the delete predicate: a stamped "now" timestamp can never match the
            // stored row, so the WHERE would silently affect zero rows while the batch commits.
            var clientColumns = new HashSet<string>(
                data.Keys.Select(k => DbParameterBinder.ToDbColumnName(table, k)),
                StringComparer.OrdinalIgnoreCase);

            // Thread the captured module arguments (e.g. _hardDelete) so the
            // soft-delete transformer can read HardDeleteKey and skip the
            // DELETE→UPDATE rewrite, mirroring the single-row resolver.
            var deleteTransformContext = ctx.ModuleArguments.Count == 0
                ? ctx.TransformContext
                : ctx.TransformContext.With(moduleArguments: ctx.ModuleArguments);

            var transformResult = await ctx.MutationTransformers.TransformAsync(table, MutationType.Delete, data, deleteTransformContext);
            transformResult.ThrowIfDenied();

            // An empty delete deletes nothing, answered only after the chain (single-row rule).
            if (data.Count == 0) return null;

            await TableMutationPipeline.AssertDeletePredicateAllowedAsync(
                table, clientColumns, ctx.Model, ctx.UserContext, ctx.TransformContext.Services, ctx.Ct);

            // The transformer's AdditionalFilter (e.g. policy row-scope, soft-delete
            // IS NULL) is ANDed onto the WHERE clause so it narrows — never
            // replaces — the primary-key predicate.
            var additionalFilter = MutationCommandExecutor.RenderAdditionalFilter(transformResult.AdditionalFilter, dialect);

            // Database-named on the way out of the chain, so the predicate split (via
            // ColumnLookup) and the emitted WHERE/SET share one name space even for
            // sanitized columns.
            var dbData = transformResult.Data;
            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);

            // Shared predicate-column contract with the single-row path
            // (TableMutationPipeline.SelectPredicateColumns): WHERE carries the
            // client-supplied predicate columns (plus primary key) with their transformed
            // values, so enum-name → DB-value mapping on a predicate column still reaches
            // the WHERE; transformer-stamped columns land only in SET, never the predicate.
            var predicateData = TableMutationPipeline.SelectPredicateColumns(dbData, clientColumns, table);

            if (transformResult.MutationType == MutationType.Update)
            {
                // Soft-delete rewrite: predicate columns scope the WHERE, everything
                // else (the transformer-stamped deleted_at/deleted_by) is written in SET.
                if (predicateData.Count == 0)
                    throw new BifrostExecutionError(
                        "A soft delete requires a primary key or at least one predicate column to scope the affected rows.");
                var setData = dbData.Where(d => !predicateData.ContainsKey(d.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var sql = MutationCommandExecutor.BuildUpdateSql(dialect, table, tableRef, setData.Keys, predicateData, additionalFilter.WhereSuffix);
                var (softAffected, softPending) = await RunHookedWriteAsync(ctx, MutationType.Update, dbData, async () =>
                {
                    await using var cmd = ctx.Conn.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.Transaction = ctx.Transaction;
                    AddParameters(cmd, dbData);
                    AddExtraParameters(cmd, additionalFilter.Parameters);
                    var rows = await cmd.ExecuteCountedWriteAsync(dialect, ctx.Ct);
                    return (rows, rows);
                }, MutationType.Delete);
                if (softPending is not null)
                    return new BatchActionOutcome(0, MutationType.Update, dbData, null, softPending);
                return new BatchActionOutcome(softAffected, MutationType.Update, dbData, transformResult.StateTransition);
            }

            // Standard hard DELETE: the WHERE is built from the predicate columns only, and
            // only their parameters are bound. A zero-row-affecting WHERE is a caller bug,
            // not a silent no-op to report as success.
            if (predicateData.Count == 0)
                throw new BifrostExecutionError(
                    "A delete requires a primary key or at least one predicate column to scope the affected rows.");
            var deleteSql = MutationCommandExecutor.BuildDeleteSql(dialect, table, tableRef, predicateData, additionalFilter.WhereSuffix);
            var (deleteAffected, deletePending) = await RunHookedWriteAsync(ctx, MutationType.Delete, predicateData, async () =>
            {
                await using var deleteCmd = ctx.Conn.CreateCommand();
                deleteCmd.CommandText = deleteSql;
                deleteCmd.Transaction = ctx.Transaction;
                AddParameters(deleteCmd, predicateData);
                AddExtraParameters(deleteCmd, additionalFilter.Parameters);
                var rows = await deleteCmd.ExecuteCountedWriteAsync(dialect, ctx.Ct);
                return (rows, rows);
            });
            if (deletePending is not null)
                return new BatchActionOutcome(0, MutationType.Delete, predicateData, null, deletePending);
            return new BatchActionOutcome(deleteAffected, MutationType.Delete, predicateData, transformResult.StateTransition);
        }

        private static async Task<BatchActionOutcome?> ExecuteUpsert(BatchExecutionContext ctx, Dictionary<string, object?> data)
        {
            var table = ctx.Table;

            // A true upsert is routed through the real Insert-or-Update decision
            // rather than a native single-statement UpsertSql — the same decision
            // DbTableMutateResolver.UpsertObject records: a single statement
            // (ON CONFLICT / MERGE) cannot express a transformer's AdditionalFilter
            // — tenant/policy row-scope, soft-delete IS NULL — as a guard on its
            // INSERT branch, so a caller could take over a row in another tenant or
            // resurrect a soft-deleted one. It would also run the pipeline as
            // Update with no CurrentRow, skipping state-machine current-state
            // validation and insert-required checks. Probing existence by primary
            // key and dispatching to ExecuteInsert / ExecuteUpdate applies every
            // one of those enforcements exactly as for a plain insert/update.
            //
            // The probe runs inside the batch transaction; the database's
            // primary-key / unique constraint remains the real arbiter under a
            // concurrent writer (a lost insert race fails the INSERT, a lost
            // update race affects 0 rows).
            var caseData = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
            var (keyData, setData) = MutationArgumentBinder.SplitKeyAndSet(table, caseData);

            // An upsert's identity IS a primary key, so it must be whole before it is
            // used to decide insert-or-update: a partial key probes — and then updates
            // — rows it does not identify. Checked before the probe, so a partial key
            // never reaches the database at all. An empty upsert is a no-op. Both answer
            // only after the chain, so a refused caller gets the refusal (single-row rule,
            // DbTableMutateResolver.UpsertObject).
            if (data.Count == 0 || !MutationArgumentBinder.IsCompleteOrAbsentKey(table, keyData.Keys))
            {
                (await ctx.MutationTransformers.TransformAsync(table, MutationType.Update, caseData, ctx.TransformContext)).ThrowIfDenied();
                if (data.Count == 0) return null;
                MutationArgumentBinder.RequireCompleteKey(table, keyData.Keys, "Upsert");
            }

            // A key-only upsert of an existing row is insert-or-nothing: there is
            // nothing to SET, so it skips the update (which would refuse it), but not the
            // chain the update would have run. Columns only the server sets count as nothing.
            if (keyData.Count > 0 && await RowExistsAsync(ctx, keyData))
            {
                if (setData.Count > 0 && !AuditMutationTransformer.SetsOnlyServerColumns(table, setData.Keys))
                    return await ExecuteUpdate(ctx, data);
                TableMutationPipeline.ThrowIfNoOpDenied(
                    await ctx.MutationTransformers.TransformAsync(table, MutationType.Update, caseData, ctx.TransformContext));
                return null;
            }

            return await ExecuteInsert(ctx, data);
        }

        // Probes whether a row keyed by the given primary-key values already exists,
        // inside the batch's own transaction, so the upsert path can dispatch to the
        // safe Insert or Update executor (see ExecuteUpsert).
        private static async Task<bool> RowExistsAsync(BatchExecutionContext ctx, Dictionary<string, object?> keyData)
        {
            var tableRef = ctx.Dialect.TableReference(ctx.Table.TableSchema, ctx.Table.DbName);
            var sql = MutationCommandExecutor.BuildExistsSql(ctx.Dialect, ctx.Table, tableRef, keyData);
            await using var cmd = ctx.Conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = ctx.Transaction;
            AddParameters(cmd, keyData);
            var result = await cmd.ExecuteScalarAsync(ctx.Ct);
            return result != null && result != DBNull.Value;
        }
    }
}
