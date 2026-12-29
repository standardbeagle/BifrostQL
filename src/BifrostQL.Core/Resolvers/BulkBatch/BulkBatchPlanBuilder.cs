using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.StateAudit;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static BifrostQL.Core.Resolvers.DbParameterBinder;

namespace BifrostQL.Core.Resolvers.BulkBatch
{
    /// <summary>
    /// Decides whether a batch may take the dialect's set-based fast path and, when it may,
    /// runs the FULL per-row mutation transformer chain and flattens the results into a
    /// <see cref="BulkBatchPlan"/>. Every condition the set-based statements cannot honor —
    /// an in-transaction hook that APPLIES TO THE TABLE (approval/CDC need per-row
    /// before-images and identities; the built-ins are registered in every host and no-op per
    /// table, so applicability is the question, never registration), upserts (per-row existence probe), a
    /// transformer whose reads must see the rows written before it in the batch
    /// (<see cref="IMutationTransformer.RequiresWriteTransaction"/> without
    /// <see cref="IMutationTransformer.ChecksBatchBeforeWriting"/>), heterogeneous transformer filters
    /// on a table whose runs share one plan — returns null so the caller keeps the
    /// per-row pipeline: falling back is normal operation, never an error.
    /// </summary>
    internal static class BulkBatchPlanBuilder
    {
        internal const int DefaultBulkThreshold = 50;
        internal const int MaxOpGroups = 8;

        /// <summary>
        /// The most stretches of updates and deletes a batch with inserts applies set-based. Each run stages
        /// its rows in tables of its own, whose locks PostgreSQL holds until the transaction ends.
        /// </summary>
        internal const int MaxStretches = 8;

        /// <summary>The observer-facing shadow of one staged action, indexed by staging seq.</summary>
        internal sealed record PendingOutcome(
            int Seq, MutationType MutationType, IDictionary<string, object?> Data, StateTransitionInfo? Transition);

        /// <param name="PriorScopes">
        /// By group id, the scope every transformer before the write scope put on the group's rows; null
        /// where there is none, or no write scope that reads them.
        /// </param>
        /// <param name="SelfDenyRules">By group id, the <c>policy-self-deny</c> rule its rows were judged by; null where none was.</param>
        /// <param name="States">The stored rows the updates of a state-machine table were judged by; null where there are none.</param>
        internal sealed record BuiltBulkBatch(
            BulkBatchPlan Plan, IReadOnlyList<PendingOutcome> Outcomes, IReadOnlyList<TableFilter?> PriorScopes,
            IReadOnlyList<SelfDenyRule?> SelfDenyRules, StateRunGuard? States);

        /// <summary>
        /// The table's bulk fast-path threshold (<see cref="MetadataKeys.Batch.BulkThreshold"/>,
        /// default 50). Unlike batch-max-size, zero or a negative value is legal and DISABLES
        /// the fast path for the table; a non-integer still fails fast.
        /// </summary>
        internal static int GetBulkThreshold(IDbTable table)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Batch.BulkThreshold);
            if (string.IsNullOrWhiteSpace(raw))
                return DefaultBulkThreshold;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            // Backstop for models built without ModelConfigValidator (which rejects a
            // malformed threshold at load): fail the request with a wire-safe error.
            throw new BifrostExecutionError(
                $"Metadata '{MetadataKeys.Batch.BulkThreshold}' must be an integer, but was '{raw}'.");
        }

        /// <summary>
        /// Runs the transformer chain per row and builds the set-based plan, or returns null
        /// (with the reason logged at debug) when any gating condition fails. Transformers are
        /// pure over their inputs, so a null here is safe: the per-row path re-transforms the
        /// original action data.
        /// </summary>
        public static async Task<BuiltBulkBatch?> TryBuildAsync(
            IDbTable table,
            IReadOnlyList<BatchMutationPipeline.BatchAction> actions,
            MutationPipelineContext ctx,
            MutationTransformContext transformContext)
        {
            var logger = ctx.Services?.GetService<ILoggerFactory>()?.CreateLogger("BifrostQL.BulkBatch");

            if (!IsEligible(table, actions, ctx, out var reason))
            {
                logger?.LogDebug("Bulk batch fast path skipped for {Table}: {Reason}", table.DbName, reason);
                return null;
            }

            var dialect = ctx.ConnFactory.Dialect;
            var rows = new List<BulkStagedAction>(actions.Count);
            var outcomes = new List<PendingOutcome>(actions.Count);
            // A group is a RUN: adjacent rows sharing a verb and column signature. Statements
            // apply in group order, so a row can only ever share a statement with its neighbours
            // and the batch applies in document order, as the per-row path does.
            var groups = new List<BulkOpGroup>();
            var priorScopes = new List<TableFilter?>();
            var selfDenyRules = new List<SelfDenyRule?>();
            string? runSignature = null;
            // Rendered transformer filters all carry the same @p0.. parameter names, so every
            // statement of the batch must share ONE rendered filter (or none): the first
            // non-empty rendering is canonical and any later mismatch aborts the fast path. A recorded or
            // write-scoped table's runs are applied one plan at a time, so there a new filter starts a new run.
            (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters)? canonicalFilter = null;
            // One target row addressed twice (a grid edit touching the same row again, an
            // update+delete pair) is ORDER-DEPENDENT: the per-row path applies actions in
            // sequence (last wins), while set-based joins hit the row once, engine-arbitrarily.
            // Any repeated update/delete key tuple falls back to the per-row path.
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var seq = 0;
            // A row of such a table is read around its statement by its full primary key.
            var readsRows = AppliesRunByRun(ctx.Services, table);
            var requiredKey = readsRows
                ? table.KeyColumns.Select(k => k.ColumnName).ToList()
                : new List<string>();
            if (readsRows && requiredKey.Count == 0)
            {
                logger?.LogDebug("Bulk batch fast path skipped for {Table}: its rows are read around their statement and have no primary key to read them by", table.DbName);
                return null;
            }

            StateRunGuard? states = null;
            if (StateMachineConfigCollector.FromTable(table) is { } definition && actions.Any(a => a.Action == MutationAction.Update))
            {
                states = await LoadStatesAsync(table, definition, actions, ctx, transformContext, dialect);
                if (states is null)
                {
                    logger?.LogDebug("Bulk batch fast path skipped for {Table}: a row's stored state cannot be read together with the others'", table.DbName);
                    return null;
                }
            }

            foreach (var action in actions)
            {
                StagedRowParts? staged;
                try
                {
                    staged = action.Action switch
                    {
                        MutationAction.Insert => await StageInsert(table, action.Data, ctx, transformContext),
                        MutationAction.Update => await StageUpdate(table, action.Data, ctx, transformContext, dialect, states),
                        MutationAction.Delete => await StageDelete(table, action.Data, ctx, transformContext, dialect),
                        _ => throw new InvalidOperationException($"Unexpected bulk action '{action.Action}'."),
                    };
                }
                catch (BifrostExecutionError ex) when (action.Index >= 0)
                {
                    // A refusal of one row names the action that carried it, as on the per-row path.
                    ex.ActionIndex ??= action.Index;
                    throw;
                }
                catch (DbException ex) when (action.Index >= 0)
                {
                    // A check of this row that the database refused.
                    var error = BifrostExecutionError.FromDatabaseException(ex);
                    error.ActionIndex = action.Index;
                    throw error;
                }
                if (transformContext.StoredRowRead)
                {
                    logger?.LogDebug("Bulk batch fast path skipped for {Table}: a row was judged by what the database stores, which an earlier row may change", table.DbName);
                    return null;
                }
                if (ReferenceEquals(staged, StagedRowParts.Unshareable))
                {
                    logger?.LogDebug("Bulk batch fast path skipped for {Table}: a transformer rewrote a row's concurrency token", table.DbName);
                    return null;
                }
                if (staged is null)
                {
                    // The chain left nothing to write, but the per-row path still answers for the row: it
                    // judges a write scope and the caller's own row, and refuses an update of a state-machine table.
                    if (transformContext.WriteRunScope?.Binds == true || states is not null
                        || PolicyConfigCollector.FromTable(table).SelfDenyColumns.Count > 0)
                    {
                        logger?.LogDebug("Bulk batch fast path skipped for {Table}: a row that is judged by itself has nothing to write", table.DbName);
                        return null;
                    }
                    continue; // the per-row path skips these rows too (empty data, missing key)
                }

                var (op, setColumns, keyColumns, values, filter, conflict, mutationType, observerData, transition, selfDeny) = staged;

                if (requiredKey.Any(k => !keyColumns.Contains(k, StringComparer.OrdinalIgnoreCase)
                                         || !values.TryGetValue(k, out var part) || part is null))
                {
                    logger?.LogDebug("Bulk batch fast path skipped for {Table}: a row that is read around its statement is not named by its full primary key", table.DbName);
                    return null;
                }

                if (keyColumns.Count > 0)
                {
                    var keySignature = string.Join("|", keyColumns
                        .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                        .Select(c => $"{c}={BatchDuplicateNormalizer.KeyIdentity(dialect, table, c, values.TryGetValue(c, out var v) ? v : null)}"));
                    if (!seenKeys.Add(keySignature))
                    {
                        logger?.LogDebug("Bulk batch fast path skipped for {Table}: duplicate update/delete key in one batch", table.DbName);
                        return null;
                    }
                }

                if (filter.WhereSuffix.Length > 0 && !readsRows)
                {
                    if (canonicalFilter is null)
                        canonicalFilter = filter;
                    else if (!FiltersMatch(canonicalFilter.Value, filter))
                    {
                        logger?.LogDebug("Bulk batch fast path skipped for {Table}: heterogeneous transformer filters", table.DbName);
                        return null;
                    }
                }

                var signature = $"{op}|{string.Join(",", setColumns)}|{string.Join(",", keyColumns)}|{filter.WhereSuffix}";
                if (signature != runSignature || !FiltersMatch((groups[^1].FilterSql, groups[^1].FilterParameters), filter))
                {
                    if (groups.Count == MaxOpGroups)
                    {
                        logger?.LogDebug("Bulk batch fast path skipped for {Table}: more than {Max} runs of one verb and column signature", table.DbName, MaxOpGroups);
                        return null;
                    }
                    groups.Add(new BulkOpGroup(op, groups.Count, setColumns, keyColumns, filter.WhereSuffix, filter.Parameters));
                    priorScopes.Add(transformContext.WriteRunScope?.PriorScope);
                    // The rule is part of the filter, so the rows of a run share it.
                    selfDenyRules.Add(selfDeny);
                    runSignature = signature;
                }

                rows.Add(new BulkStagedAction(seq, op, groups.Count - 1, conflict, values));
                outcomes.Add(new PendingOutcome(seq, mutationType, observerData, transition));
                seq++;
            }

            if (rows.Count == 0)
                return null;

            var stagingColumns = rows
                .SelectMany(r => r.Values.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var plan = new BulkBatchPlan(
                table.TableSchema, table.DbName, stagingColumns, rows, groups)
            {
                StagingColumnTypes = stagingColumns
                    .Select(c => table.ColumnLookup.TryGetValue(c, out var column) ? column.ParameterDataType : null)
                    .ToList(),
            };
            return new BuiltBulkBatch(plan, outcomes, priorScopes, selfDenyRules, states);
        }

        /// <summary>
        /// Reads and locks the rows of the batch's updates, under the scope the chain gives a payload of
        /// the key alone, as the per-row path does (<see cref="MutationCommandExecutor.LoadCurrentStateMachineRow"/>).
        /// Null when a row must be read on its own: it is not named by its full key, its scope is not the
        /// others', or it is not there for this caller.
        /// </summary>
        private static async Task<StateRunGuard?> LoadStatesAsync(
            IDbTable table, StateMachineDefinition definition, IReadOnlyList<BatchMutationPipeline.BatchAction> actions,
            MutationPipelineContext ctx, MutationTransformContext transformContext, ISqlDialect dialect)
        {
            var keys = new List<IReadOnlyDictionary<string, object?>>();
            TableFilter? scope = null;
            (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters)? rendered = null;
            foreach (var action in actions.Where(a => a.Action == MutationAction.Update))
            {
                var (key, _) = MutationArgumentBinder.SplitKeyAndSet(
                    table, new Dictionary<string, object?>(action.Data, StringComparer.OrdinalIgnoreCase));
                if (table.KeyColumns.Any(k => !key.TryGetValue(k.ColumnName, out var part) || part is null))
                    return null;
                keys.Add(key);
                var probe = await ctx.Transformers.TransformAsync(
                    table, MutationType.Update, new Dictionary<string, object?>(key, StringComparer.OrdinalIgnoreCase), transformContext);
                if (transformContext.StoredRowRead)
                    return null;
                // The write scope's own condition is asked of the run (WriteScopeGuard.WriteRunScope).
                var rowScope = transformContext.WriteRunScope is { Binds: true } run ? run.PriorScope : probe.AdditionalFilter;
                var renderedRow = MutationCommandExecutor.RenderAdditionalFilter(rowScope, dialect);
                if (rendered is null)
                    (scope, rendered) = (rowScope, renderedRow);
                else if (!FiltersMatch(rendered.Value, renderedRow))
                    return null;
            }
            return await StateRunGuard.TryLoadAsync(table, definition, transformContext, keys, scope);
        }

        /// <summary>
        /// Whether the batch's updates and deletes are applied one run at a time, with their rows read
        /// around each statement: the table has change history, a write scope, a state machine or
        /// <c>policy-self-deny</c>.
        /// </summary>
        internal static bool AppliesRunByRun(IServiceProvider? services, IDbTable table)
            => MutationNotifier.RecordsHistory(services, table)
               || Auth.WriteScope.AppliesTo(table)
               || StateMachineConfigCollector.FromTable(table) is not null
               || PolicyConfigCollector.FromTable(table).SelfDenyColumns.Count > 0;

        /// <summary>
        /// Whether the plan must be built inside the write's transaction, because a transformer
        /// reads (and locks) through it on <paramref name="table"/>, or the table's change history,
        /// write scope, state machine or <c>policy-self-deny</c> does.
        /// </summary>
        internal static bool PlansInTransaction(IDbTable table, MutationPipelineContext ctx)
            => ctx.Transformers.Any(t => t.RequiresWriteTransaction(table))
               || AppliesRunByRun(ctx.Services, table);

        internal static bool IsEligible(
            IDbTable table,
            IReadOnlyList<BatchMutationPipeline.BatchAction> actions,
            MutationPipelineContext ctx,
            out string reason)
        {
            var threshold = GetBulkThreshold(table);
            if (threshold <= 0)
            {
                reason = "bulk-batch-threshold disables the fast path";
                return false;
            }
            if (actions.Count < threshold)
            {
                reason = $"batch of {actions.Count} is below bulk-batch-threshold {threshold}";
                return false;
            }
            if (actions.Any(a => a.Action == MutationAction.Upsert))
            {
                reason = "batch contains an upsert (needs the per-row existence probe)";
                return false;
            }
            if (actions.Any(a => a.Action == MutationAction.Insert && a.Data.Count == 0))
            {
                reason = "batch contains an insert with no columns (a default-values insert has no staging row)";
                return false;
            }
            // The updates of a state-machine table are judged by rows read together (StateRunGuard), one run
            // at a time. The per-row loop writes its inserts, which share their statements there.
            if (StateMachineConfigCollector.FromTable(table) is not null
                && (actions.Any(a => a.Action == MutationAction.Insert)
                    || !WriteScopeGuard.WriteRunScope.TakesWriteRuns(ctx.ConnFactory.Dialect)))
            {
                reason = "the table's state machine is checked in the per-row loop for this batch";
                return false;
            }
            // Per-TABLE applicability, never mere registration: every host registers the
            // history, approval, deferred and CDC hooks unconditionally, so asking "is any
            // hook registered?" disabled this path in every host that ever shipped (H5).
            // The change-history writer takes a run of updates or deletes whole where the dialect can
            // tell that no trigger wrote a row twice (HistoryMutationHook.TakesWriteRuns). A run of
            // inserts is recorded by the per-row loop, which shares its statements.
            var recorded = MutationNotifier.RecordsHistory(ctx.Services, table);
            if (recorded && actions.Any(a => a.Action == MutationAction.Insert))
            {
                reason = "the change-history hooks record inserts in the per-row loop";
                return false;
            }
            if (recorded && !Modules.History.HistoryMutationHook.TakesWriteRuns(ctx.Model, table, ctx.ConnFactory.Dialect, ctx.UserContext))
            {
                reason = "the change-history hooks record this table row by row";
                return false;
            }
            var before = ctx.Services?.GetService<BeforeCommitMutationHooks>();
            if ((recorded ? before?.AnyAppliesBesideHistory(table) : before?.AnyApplies(table)) == true)
            {
                reason = "before-commit mutation hooks apply to this table";
                return false;
            }
            var after = ctx.Services?.GetService<InTransactionMutationHooks>();
            if ((recorded ? after?.AnyAppliesBesideRunRecorders(table) : after?.AnyApplies(table)) == true)
            {
                reason = "in-transaction mutation hooks apply to this table";
                return false;
            }
            // The plan's chain runs before anything is written. A transformer that reads through
            // the write's connection gets it (PlansInTransaction) only when it declares its answer
            // does not depend on the batch's earlier rows. Asked per TABLE, with the transformer's
            // own predicate — never "is such a transformer registered?", which the built-in
            // registration makes constant.
            // policy-write-scope checks a run of updates or deletes whole (WriteScopeGuard.WriteRunScope).
            // A run of inserts is checked by the per-row loop, which shares its statements.
            if (Auth.WriteScope.AppliesTo(table)
                && (actions.Any(a => a.Action == MutationAction.Insert)
                    || !WriteScopeGuard.WriteRunScope.TakesWriteRuns(ctx.ConnFactory.Dialect)))
            {
                reason = "policy-write-scope is checked in the per-row loop for this batch";
                return false;
            }
            // policy-write-when refuses a stored row that fails its condition through a locked read
            // of it in the write's transaction (WriteWhenGuard).
            if (Auth.WriteWhen.AppliesTo(table))
            {
                reason = "policy-write-when reads the stored row through the write transaction on this table";
                return false;
            }
            // policy-self-deny refuses the caller's own row. A run is checked around its statement
            // (SelfDenyGuard.RunIsNotOwnAsync); an insert is judged as stored, in the per-row loop.
            if (Auth.PolicyConfigCollector.FromTable(table).SelfDenyColumns.Count > 0
                && (actions.Any(a => a.Action == MutationAction.Insert)
                    || !WriteScopeGuard.WriteRunScope.TakesWriteRuns(ctx.ConnFactory.Dialect)))
            {
                reason = "policy-self-deny is checked in the per-row loop for this batch";
                return false;
            }
            // An update that sends a file column back unchanged is checked against the stored row
            // in the write's transaction (FilePointerGuard).
            if (actions.Any(a => a.Action == MutationAction.Update
                && Storage.FilePointerGuard.TakeCallerPointers(table, MutationType.Update, DbParameterBinder.ToDbColumnKeys(table, a.Data)) is not null))
            {
                reason = "an update carries a file column's value, which is checked against the stored row";
                return false;
            }
            if (ctx.Transformers.Any(t => t.RequiresWriteTransaction(table) && !t.ChecksBatchBeforeWriting(table)))
            {
                reason = "a mutation transformer reads what the batch's earlier rows wrote on this table";
                return false;
            }
            reason = "";
            return true;
        }

        private static bool FiltersMatch(
            (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters) canonical,
            (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters) candidate)
        {
            if (!string.Equals(canonical.WhereSuffix, candidate.WhereSuffix, StringComparison.Ordinal))
                return false;
            if (canonical.Parameters.Count != candidate.Parameters.Count)
                return false;
            for (var i = 0; i < canonical.Parameters.Count; i++)
            {
                if (!canonical.Parameters[i].Equals(candidate.Parameters[i]))
                    return false;
            }
            return true;
        }

        private sealed record StagedRowParts(
            BulkOpCode Op,
            IReadOnlyList<string> SetColumns,
            IReadOnlyList<string> KeyColumns,
            IReadOnlyDictionary<string, object?> Values,
            (string WhereSuffix, IReadOnlyList<SqlParameterInfo> Parameters) Filter,
            bool ConflictOnNoRows,
            MutationType MutationType,
            IDictionary<string, object?> ObserverData,
            StateTransitionInfo? Transition = null,
            SelfDenyRule? SelfDeny = null)
        {
            /// <summary>The row can only be written by its own statement, so the batch goes per row.</summary>
            public static readonly StagedRowParts Unshareable = new(
                BulkOpCode.Update, Array.Empty<string>(), Array.Empty<string>(), new Dictionary<string, object?>(),
                ("", Array.Empty<SqlParameterInfo>()), false, MutationType.Update, new Dictionary<string, object?>());
        }

        private static async Task<StagedRowParts?> StageInsert(
            IDbTable table, Dictionary<string, object?> data,
            MutationPipelineContext ctx, MutationTransformContext transformContext)
        {
            // IsEligible keeps a no-column insert on the per-row path, which inserts it.
            var transformResult = await ctx.Transformers.TransformAsync(table, MutationType.Insert, data, transformContext);
            transformResult.ThrowIfDenied();
            // Database-named on the way out of the chain (see IMutationTransformers).
            var dbData = transformResult.Data;
            var columns = dbData.Keys.ToList();
            return new StagedRowParts(
                BulkOpCode.Insert, columns, Array.Empty<string>(), dbData,
                ("", Array.Empty<SqlParameterInfo>()), ConflictOnNoRows: false,
                MutationType.Insert, dbData);
        }

        private static async Task<StagedRowParts?> StageUpdate(
            IDbTable table, Dictionary<string, object?> data,
            MutationPipelineContext ctx, MutationTransformContext transformContext, ISqlDialect dialect, StateRunGuard? states)
        {
            var caseData = new Dictionary<string, object?>(data, StringComparer.OrdinalIgnoreCase);
            var (keyData, setData) = MutationArgumentBinder.SplitKeyAndSet(table, caseData);

            // Same rule as the per-row pipelines: no key, a partial composite key (it joins
            // the staging table on part of the key, so ONE statement rewrites every row
            // sharing the supplied columns) or nothing to SET is answered by the chain first.
            if (!TableMutationPipeline.IsWritableUpdateShape(table, keyData, setData))
            {
                await TableMutationPipeline.AnswerUnwritableUpdateShapeAsync(
                    ctx.Transformers, table, caseData, keyData, setData, transformContext);
                return null;
            }

            // Only a state-machine table has a CurrentRow, as on the per-row path.
            if (states is not null)
                transformContext = transformContext
                    .With(currentRow: states.StateOf(keyData), moduleArguments: TransitionReason.ArgumentsOf(ctx.ModuleArguments))
                    .WithLockedRow(states.RowOf(keyData));
            var version = new StagedVersionGuard();
            var transformResult = await ctx.Transformers.TransformAsync(
                table, MutationType.Update, caseData, transformContext.WithStagedVersion(version));
            transformResult.ThrowIfDenied();
            var filter = MutationCommandExecutor.RenderAdditionalFilter(transformResult.AdditionalFilter, dialect);

            var updatedData = transformResult.Data;
            if (!version.TryRender(dialect, updatedData, out var versionCheck))
                return StagedRowParts.Unshareable;
            filter.WhereSuffix += versionCheck;
            var setColumns = updatedData.Keys.Where(k => !keyData.ContainsKey(k)).ToList();
            if (setColumns.Count == 0) return null;

            return new StagedRowParts(
                BulkOpCode.Update, setColumns, keyData.Keys.ToList(), updatedData,
                filter, transformResult.ConflictOnNoRows, MutationType.Update, updatedData, transformResult.StateTransition,
                transformResult.SelfDeny);
        }

        private static async Task<StagedRowParts?> StageDelete(
            IDbTable table, Dictionary<string, object?> data,
            MutationPipelineContext ctx, MutationTransformContext transformContext, ISqlDialect dialect)
        {
            // Thread the captured module arguments (e.g. _hardDelete) exactly as the per-row
            // path does, so the soft-delete transformer sees the same rewrite decision.
            var deleteTransformContext = ctx.ModuleArguments.Count == 0
                ? transformContext
                : transformContext.With(moduleArguments: ctx.ModuleArguments);

            var clientColumns = data.Keys
                .Select(k => DbParameterBinder.ToDbColumnName(table, k))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var transformResult = await ctx.Transformers.TransformAsync(table, MutationType.Delete, data, deleteTransformContext);
            transformResult.ThrowIfDenied();
            // An empty delete deletes nothing, answered only after the chain (per-row rule).
            if (data.Count == 0) return null;
            await TableMutationPipeline.AssertDeletePredicateAllowedAsync(
                table, clientColumns, ctx.Model, ctx.UserContext, ctx.Services, ctx.CancellationToken);
            var filter = MutationCommandExecutor.RenderAdditionalFilter(transformResult.AdditionalFilter, dialect);
            var dbData = transformResult.Data;
            if (transformResult.MutationType == MutationType.Update)
            {
                // Soft-delete rewrite: client predicates scope WHERE; stamps become SET.
                var keyData = TableMutationPipeline.SelectPredicateColumns(dbData, clientColumns, table);
                var keyColumns = keyData.Keys.ToList();
                var setColumns = dbData.Keys.Where(k => !keyData.ContainsKey(k)).ToList();
                if (keyColumns.Count == 0 || setColumns.Count == 0) return null;
                return new StagedRowParts(
                    BulkOpCode.Update, setColumns, keyColumns, dbData,
                    filter, transformResult.ConflictOnNoRows, MutationType.Update, transformResult.Data);
            }

            // Hard delete: client predicates and the complete primary key form WHERE.
            var keyDataForDelete = TableMutationPipeline.SelectPredicateColumns(dbData, clientColumns, table);
            return new StagedRowParts(
                BulkOpCode.Delete, Array.Empty<string>(), keyDataForDelete.Keys.ToList(), dbData,
                filter, transformResult.ConflictOnNoRows, MutationType.Delete, dbData);
        }
    }
}
