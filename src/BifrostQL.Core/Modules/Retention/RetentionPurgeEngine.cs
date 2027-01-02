using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Utils;
using GraphQL;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Retention
{
    /// <summary>
    /// Metadata-driven data-retention purge ENGINE. Runs the <c>retain</c> (hard-purge of
    /// already-soft-deleted rows), <c>ttl</c> (expire live rows) and <c>clear-after</c> (empty the
    /// <c>clear-columns</c> of rows that stay) windows parsed by
    /// <see cref="RetentionConfig"/> on a cadence, deleting or clearing expired rows STRICTLY through the
    /// mutation pipeline so the purge can neither bypass a transformer nor cross a tenant
    /// boundary.
    ///
    /// <para><b>Cross-tenant purge is impossible BY CONSTRUCTION, not by remembering to
    /// filter.</b> A background purge carries no caller identity, so for a tenant-scoped table
    /// the engine synthesizes a PER-TENANT system <c>UserContext</c> and runs every delete under
    /// it: <see cref="TenantMutationTransformer"/>
    /// narrows the write to that tenant, so an out-of-scope primary key matches ZERO rows — the
    /// pipeline enforces isolation, the engine never builds a WHERE clause of its own. The one
    /// legitimate cross-tenant read is <see cref="EnumerateTenantsAsync"/>, which reads ONLY the
    /// set of distinct tenant identifiers (never row data) so the engine can fan out one scoped
    /// sweep per tenant.</para>
    ///
    /// <para><b>Reads are scoped too.</b> The bounded expired-primary-key SELECT runs through
    /// <see cref="IQueryIntentExecutor"/> under the same per-tenant system context, so it only
    /// ever sees that tenant's expired rows; the cutoff predicate is expressed as a
    /// <see cref="GqlObjectQuery"/> filter (parameterized, dialect-rendered) rather than
    /// hand-built SQL. The <c>retain</c> read additionally sets the soft-delete module's
    /// <c>only_deleted</c> flag so it targets ALREADY-soft-deleted rows (a default read hides
    /// them).</para>
    ///
    /// <para><b>Delete routing.</b> <c>ttl</c> routes a plain Delete intent and lets the
    /// pipeline decide hard-vs-soft (a soft-delete table expires to a soft delete; others hard
    /// delete) — the engine never special-cases soft-delete. <c>retain</c> routes the pipeline's
    /// DECLARED hard-delete route (the <c>hard_delete</c> module argument, role-gated by the
    /// table's <c>soft-delete-hard-role</c>) so an already-soft-deleted row — which a soft-delete
    /// UPDATE could never touch — is physically removed. Because <c>retain</c> is anchored on the
    /// soft-delete column, it can never select a live row.</para>
    ///
    /// <para><b>Clear routing.</b> <c>clear-after</c> routes an Update intent that carries a
    /// <see cref="FieldClear"/>. It takes live and soft-deleted rows whose anchor is past the window and
    /// of which something is left: a value in one of the columns, or, in a row someone emptied by hand, a
    /// value of one in its history or its undo records (<see cref="KeptValues"/>). No state is stored about
    /// what was cleared. The two are separate sweeps with a row limit and a resume position each, so the
    /// rows that hold a value never wait behind the empty ones that have to be looked up.</para>
    ///
    /// <para><b>No caller to judge.</b> The configuration orders the purge and the clear, so each mode's key
    /// read and write hold a <see cref="CallerRuleExemption"/>, and the rules about who may read, change or
    /// delete a row are not asked. What a write sets off holds none. <see cref="ApprovalDecisionService"/>
    /// gives it to the delete of an approved purge too.</para>
    ///
    /// <para><b>Bounded, throttled, resumable.</b> Each pass reads at most
    /// <see cref="DefaultBatchSize"/> expired keys per (table, tenant, mode); each delete or clear commits
    /// in its OWN pipeline transaction, so there is no long-running transaction and no partial
    /// batch. A crash mid-sweep leaves every already-committed write in place; the next pass
    /// re-reads the shrunken expired set and continues — progress is monotonic and never
    /// re-scans from zero.</para>
    ///
    /// <para><b>Swept per physical table, across every endpoint.</b> One host can serve several
    /// endpoints over the same database, each with its own visibility and permissions, so
    /// <c>visibility: hidden</c> describes an endpoint's view of a table, not the table. A pass
    /// therefore walks every registered endpoint and every table each endpoint's model holds —
    /// exposed (<see cref="IDbModel.Tables"/>) and hidden (<see cref="IDbModel.HiddenTables"/>)
    /// alike — and groups the views by physical table (the database the connection reports, plus
    /// schema and table name). Each physical table is swept at most ONCE per pass. The rule when
    /// endpoints disagree: an endpoint that declares none of the keys has no opinion; every endpoint
    /// that does declare one must declare the SAME retention — the same <c>retain</c>/<c>ttl</c>/<c>clear-after</c>
    /// windows and anchors, cleared columns, tenant column, soft-delete column and hard-delete role. When they
    /// differ, or any endpoint's config for the table is invalid, the table is skipped this pass
    /// and an error logged (fail-closed): neither the shorter nor the longer window wins, because
    /// either choice purges against what one endpoint declared. An agreed table is swept through
    /// the first declaring endpoint in ordinal path order. Hidden tables are reached through the
    /// executors with <see cref="HiddenTableAccess"/>, which no wire caller can hold, so hiding
    /// stays intact on every exposed surface.</para>
    ///
    /// <para>Ownership split mirrors <see cref="Cdc.OutboxDispatcher"/> / <c>IProtocolAdapter</c>:
    /// this engine lives in Core with no hosting dependency; the host wraps
    /// <see cref="RunAsync"/> in an <c>IHostedService</c>.</para>
    /// </summary>
    public sealed class RetentionPurgeEngine
    {
        /// <summary>Max expired rows one read returns. A pass reads batch after batch until a read
        /// comes back short or <see cref="DefaultMaxRowsPerPass"/> is reached.</summary>
        public const int DefaultBatchSize = 100;

        /// <summary>Max expired rows one pass visits per (table, tenant, mode), so one table's
        /// backlog cannot hold the pass away from the others.</summary>
        public const int DefaultMaxRowsPerPass = 10_000;

        // Retention runs on a slow cadence (unlike CDC drain): expired-row windows are measured
        // in hours/days, so a frequent poll would only burn cycles finding nothing.
        private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromHours(1);

        // Distinguishes "this call is a delete" DELETE args from module arg presence checks.
        private static readonly IReadOnlyDictionary<string, object?> HardDeleteArguments =
            new Dictionary<string, object?> { [SoftDeleteModuleApi.HardDeleteKey] = true };

        private readonly IQueryIntentExecutor _reader;
        private readonly IMutationIntentExecutor _writer;
        private readonly PathCache<Inputs>? _pathCache;
        private readonly Func<DateTime> _clock;
        private readonly ILogger? _logger;
        private readonly TimeSpan _pollInterval;
        private readonly int _batchSize;
        private readonly int _maxRowsPerPass;

        // The last key of each sweep that stopped at _maxRowsPerPass. The next pass starts after it, so
        // rows the database refuses on every pass cannot keep the rows behind them from ever being read.
        // Kept in memory only: a restarted host starts at the lowest key again.
        private readonly ConcurrentDictionary<SweepKey, IReadOnlyList<object?>> _resumeAfter = new();

        /// <param name="reader">Scoped read seam; the expired-key SELECT runs through it so tenant/
        /// soft-delete/policy transformers apply.</param>
        /// <param name="writer">Scoped write seam; every purge delete routes through it (→ the full
        /// <c>TableMutationPipeline</c>).</param>
        /// <param name="pathCache">The endpoint cache <see cref="RunAsync"/> and
        /// <see cref="PurgeEndpointsOnceAsync"/> walk each pass to reach every endpoint's
        /// model/connection. Optional: tests drive <see cref="PurgeOnceAsync"/> with an explicit
        /// model/connection.</param>
        /// <param name="clock">Injected wall clock (UTC) for deterministic cutoffs under test;
        /// defaults to <see cref="DateTime.UtcNow"/>.</param>
        /// <param name="pollInterval">Cadence between passes; defaults to one hour.</param>
        /// <param name="batchSize">Rows one expired-row read returns; bounds memory per read.</param>
        /// <param name="maxRowsPerPass">Rows one pass visits per (table, tenant, mode); bounds the
        /// pass. Defaults to <see cref="DefaultMaxRowsPerPass"/>.</param>
        public RetentionPurgeEngine(
            IQueryIntentExecutor reader,
            IMutationIntentExecutor writer,
            PathCache<Inputs>? pathCache = null,
            Func<DateTime>? clock = null,
            ILogger? logger = null,
            TimeSpan? pollInterval = null,
            int batchSize = DefaultBatchSize,
            int maxRowsPerPass = DefaultMaxRowsPerPass)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _pathCache = pathCache;
            _clock = clock ?? (() => DateTime.UtcNow);
            _logger = logger;
            _pollInterval = pollInterval is { } p && p > TimeSpan.Zero ? p : DefaultPollInterval;
            _batchSize = batchSize < 1 ? DefaultBatchSize : batchSize;
            _maxRowsPerPass = maxRowsPerPass < 1 ? DefaultMaxRowsPerPass : maxRowsPerPass;
        }

        /// <summary>
        /// The polling loop. Resolves every endpoint's model/connection lazily each pass, idles
        /// (without database access) while no endpoint opts any table into retention, so a reload
        /// that adds a retention key is picked up on the next pass, and runs one bounded
        /// purge pass per interval. Runs until <paramref name="cancellationToken"/> is signalled;
        /// never throws to the caller.
        /// </summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (_pathCache is { Count: > 0 })
                    {
                        var plan = PlanPhysicalTables(await LoadEndpointsAsync(_pathCache));
                        if (!plan.Any(p => p.DeclaresRetention))
                        {
                            // No endpoint opts any table into retention on the CURRENT models: idle
                            // this pass without touching the database, but keep the loop alive. A
                            // schema or metadata reload can add retention later, and the next pass
                            // must see it; a non-retention host pays one cached model lookup per
                            // poll interval.
                            _logger?.LogDebug("Retention purge idle: no table declares 'retain', 'ttl' or 'clear-after'.");
                        }
                        else
                        {
                            LogPassSummary(await SweepAsync(plan, cancellationToken, dryRun: false));
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ConnectionNotConfiguredException)
                {
                    // A host started without a connection (the desktop UI before the user
                    // connects): idle until one is configured, not a failed pass (UI-029).
                    _logger?.LogDebug("Retention purge idle: no database connection configured yet.");
                }
                catch (Exception ex)
                {
                    // Fail-safe: a resolution/purge error must not kill the hosted service.
                    _logger?.LogError(ex, "Retention purge pass failed; retrying after the interval.");
                }

                try
                {
                    await Task.Delay(_pollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        // The background loop has no caller to hand the outcome to, so each pass reports it on
        // the log: Information normally, Warning when a row or a sweep failed this pass.
        private void LogPassSummary(RetentionPurgeOutcome outcome)
        {
            if (_logger is null)
                return;
            var level = outcome.RowsFailed > 0 || outcome.SweepsFailed > 0 ? LogLevel.Warning : LogLevel.Information;
            _logger.Log(level,
                "Retention purge pass finished: {TablesSwept} tables swept, {RowsPurged} rows purged, " +
                "{TablesSkipped} tables skipped, {RowsFailed} rows failed, {SweepsFailed} sweeps failed, {RowsCleared} rows cleared.",
                outcome.TablesSwept, outcome.RowsPurged, outcome.TablesSkipped, outcome.RowsFailed, outcome.SweepsFailed, outcome.RowsCleared);
        }

        /// <summary>
        /// One purge pass over every retention-tracked table of ONE endpoint's model, hidden tables
        /// included. Per table the config read is fail-closed (an invalid config skips ONLY that
        /// table — never aborts the sweep, never widens a purge), tenants are enumerated for scoped
        /// fan-out, and each (table, tenant) is swept for each of <c>retain</c>, <c>ttl</c> and <c>clear-after</c> it declares. A host
        /// with several endpoints uses <see cref="PurgeEndpointsOnceAsync"/>, which sweeps each
        /// physical table once across all of them.
        /// </summary>
        /// <param name="dryRun">
        /// When true, ENUMERATES the rows the pass would purge or clear — via the SAME scoped
        /// selection read a live pass uses (<see cref="ReadExpiredKeysAsync"/>) — and reports
        /// them in <see cref="RetentionPurgeOutcome.Candidates"/> WITHOUT routing a single
        /// write intent, so no row changes. Because the candidate set is produced by the
        /// identical read a live pass then writes from, an operator can trust the dry-run report
        /// as the exact set the next live pass will take.
        /// </param>
        public Task<RetentionPurgeOutcome> PurgeOnceAsync(
            IDbModel model, IDbConnFactory connFactory, string? endpoint, CancellationToken cancellationToken,
            bool dryRun = false)
        {
            if (model is null) throw new ArgumentNullException(nameof(model));
            if (connFactory is null) throw new ArgumentNullException(nameof(connFactory));

            var plan = PlanPhysicalTables(new[] { new EndpointModel(endpoint, model, connFactory) });
            return SweepAsync(plan, cancellationToken, dryRun);
        }

        /// <summary>
        /// One purge pass over every endpoint registered in the engine's
        /// <see cref="PathCache{T}"/>: each physical table that any endpoint opts into retention is
        /// swept at most once, under the agreement rule in the class remarks. This is the pass
        /// <see cref="RunAsync"/> runs. <paramref name="dryRun"/> as in <see cref="PurgeOnceAsync"/>.
        /// </summary>
        public async Task<RetentionPurgeOutcome> PurgeEndpointsOnceAsync(
            CancellationToken cancellationToken, bool dryRun = false)
        {
            if (_pathCache is null)
                throw new InvalidOperationException(
                    "PurgeEndpointsOnceAsync needs the endpoint PathCache; construct the engine with one.");

            var plan = PlanPhysicalTables(await LoadEndpointsAsync(_pathCache));
            return await SweepAsync(plan, cancellationToken, dryRun);
        }

        private async Task<RetentionPurgeOutcome> SweepAsync(
            IReadOnlyList<PhysicalTablePlan> plan, CancellationToken cancellationToken, bool dryRun)
        {
            var now = _clock();
            int tablesSwept = 0, rowsPurged = 0, tablesSkipped = 0;
            var candidates = dryRun ? new List<RetentionCandidate>() : null;
            var tally = new PassTally();

            foreach (var physical in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (physical.Target is not { } target)
                {
                    tablesSkipped++;
                    continue;
                }

                tablesSwept++;

                var table = target.Table;
                var tenantColumn = NormalizeTenantColumn(table);
                IReadOnlyList<object?> tenants;
                try
                {
                    tenants = tenantColumn is null
                        ? new object?[] { null }                               // no tenant boundary: one global sweep
                        : await EnumerateTenantsAsync(table, tenantColumn, target.ConnFactory, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One table that cannot be read must not stop the tables after it.
                    _logger?.LogError(ex, "Retention purge could not enumerate the tenants of '{Schema}.{Table}'; skipping it this pass.",
                        table.TableSchema, table.DbName);
                    tally.SweepsFailed++;
                    continue;
                }

                IReadOnlySet<string> waiting;
                try
                {
                    waiting = await PendingChangeStore.ReadPendingPurgesAsync(
                        target.Model, table, target.ConnFactory, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Without them the pass would queue the same deletes again.
                    _logger?.LogError(ex, "Retention purge could not read which deletes of '{Schema}.{Table}' wait for approval; skipping it this pass.",
                        table.TableSchema, table.DbName);
                    tally.SweepsFailed++;
                    continue;
                }

                var kept = KeptValues.Of(target.Model, table, target.Config, target.ConnFactory);
                foreach (var tenant in tenants)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        rowsPurged += await SweepTableForTenantAsync(
                            target.Model, table, target.Config, tenantColumn, tenant, target.Endpoint, now, cancellationToken,
                            dryRun, candidates, tally, waiting, kept);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A failed expired-row read skips this (table, tenant) only: later tenants and
                        // tables still purge. Row-level failures never reach here.
                        ReportFailedSweep(ex, table, tally);
                    }
                }
            }

            return new RetentionPurgeOutcome(
                tablesSwept, rowsPurged, tablesSkipped,
                (IReadOnlyList<RetentionCandidate>?)candidates ?? Array.Empty<RetentionCandidate>())
            {
                RowsFailed = tally.RowsFailed,
                SweepsFailed = tally.SweepsFailed,
                RowsCleared = tally.RowsCleared,
            };
        }

        private void ReportFailedSweep(Exception ex, IDbTable table, PassTally tally)
        {
            _logger?.LogError(ex, "Retention purge of '{Schema}.{Table}' failed for one tenant; continuing with the rest.",
                table.TableSchema, table.DbName);
            tally.SweepsFailed++;
        }

        /// <summary>
        /// Groups every endpoint's view of every table (exposed and hidden) by physical table and
        /// decides, per physical table, which single view this pass sweeps — or that it is skipped
        /// fail-closed. Order is deterministic: endpoints as given (ordinal path order from
        /// <see cref="PathCache{T}.Paths"/>), tables in model order.
        /// </summary>
        private IReadOnlyList<PhysicalTablePlan> PlanPhysicalTables(IReadOnlyList<EndpointModel> endpoints)
        {
            var views = new Dictionary<PhysicalTableKey, List<EndpointTableView>>();
            var order = new List<PhysicalTableKey>();

            foreach (var endpoint in endpoints)
            {
                var database = DatabaseIdentity(endpoint.ConnFactory);
                foreach (var table in endpoint.Model.Tables.Concat(endpoint.Model.HiddenTables))
                {
                    RetentionConfig? config;
                    try
                    {
                        config = RetentionConfig.FromTable(table);
                    }
                    catch (Exception ex)
                    {
                        // FAIL-CLOSED: a per-table config error (e.g. an oversized window) skips THIS
                        // physical table only. Never abort the whole sweep, never fall through to an
                        // unscoped purge, never fall back to another endpoint's config.
                        _logger?.LogWarning(ex,
                            "Retention config for '{Schema}.{Table}' on endpoint '{Endpoint}' is invalid; skipping it this pass.",
                            table.TableSchema, table.DbName, endpoint.Path);
                        config = null;
                    }

                    // An endpoint that declares no retention has no opinion about this table.
                    if (config is { HasRetention: false })
                        continue;

                    var key = new PhysicalTableKey(
                        database, StringNormalizer.Normalize(table.TableSchema), StringNormalizer.Normalize(table.DbName));
                    if (!views.TryGetValue(key, out var list))
                    {
                        views[key] = list = new List<EndpointTableView>();
                        order.Add(key);
                    }
                    list.Add(new EndpointTableView(endpoint, table, config));
                }
            }

            var plan = new List<PhysicalTablePlan>(order.Count);
            foreach (var key in order)
                plan.Add(Decide(views[key]));
            return plan;
        }

        // The agreement rule (see the class remarks): every declaring view must be valid and
        // describe the same retention, or the physical table is skipped this pass.
        private PhysicalTablePlan Decide(List<EndpointTableView> views)
        {
            var declares = views.Any(v => v.Config is not null);
            if (views.Any(v => v.Config is null))
                return new PhysicalTablePlan(null, declares);

            var first = views[0];
            var shape = RetentionShape.Of(first.Table, first.Config!);
            var disagreeing = views.FirstOrDefault(v => RetentionShape.Of(v.Table, v.Config!) != shape);
            if (disagreeing is not null)
            {
                _logger?.LogError(
                    "Endpoints '{Endpoint}' and '{OtherEndpoint}' declare different retention for '{Schema}.{Table}'; " +
                    "skipping it until every endpoint that declares retention for the table declares the same.",
                    first.Endpoint.Path, disagreeing.Endpoint.Path, first.Table.TableSchema, first.Table.DbName);
                return new PhysicalTablePlan(null, declares);
            }

            return new PhysicalTablePlan(
                new SweepTarget(first.Endpoint.Path, first.Endpoint.Model, first.Endpoint.ConnFactory, first.Table, first.Config!),
                declares);
        }

        private static async Task<IReadOnlyList<EndpointModel>> LoadEndpointsAsync(PathCache<Inputs> pathCache)
        {
            var endpoints = new List<EndpointModel>();
            foreach (var path in pathCache.Paths)
            {
                // A failed load fails the whole pass (retried after the interval): sweeping without
                // that endpoint could miss its disagreement over a shared table.
                var inputs = await pathCache.GetValueAsync(path);
                endpoints.Add(new EndpointModel(
                    path,
                    IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", path),
                    IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", path)));
            }
            return endpoints;
        }

        // The physical database an endpoint's connection reaches, as the connection reports it
        // (provider, data source, database). Read from an UNOPENED connection, so it costs no I/O.
        // Two endpoints that reach one database under different host spellings are not merged; a
        // shared table they disagree about is then swept twice rather than skipped.
        private static string DatabaseIdentity(IDbConnFactory connFactory)
        {
            using var conn = connFactory.GetConnection();
            return $"{conn.GetType().FullName}|{conn.DataSource}|{conn.Database}";
        }

        /// <summary>
        /// Sweeps one (table, tenant) for every retention mode it declares under a synthesized per-tenant system
        /// context. Internal so a test can prove tenant isolation is STRUCTURAL: running this under
        /// tenant A's synthesized context leaves tenant B's expired rows untouched because the
        /// pipeline narrows every write to tenant A — not because the engine filtered. Returns the
        /// purged rows; cleared and failed ones go into <paramref name="tally"/>.
        /// Rows in <paramref name="waiting"/> are passed over: their purge already waits for approval.
        /// </summary>
        internal async Task<int> SweepTableForTenantAsync(
            IDbModel model, IDbTable table, RetentionConfig config, string? tenantColumn,
            object? tenantValue, string? endpoint, DateTime now, CancellationToken cancellationToken,
            bool dryRun = false, List<RetentionCandidate>? candidates = null, PassTally? tally = null,
            IReadOnlySet<string>? waiting = null, KeptValues? kept = null)
        {
            var purged = 0;
            tally ??= new PassTally();

            var sweep = new TableSweep(model, table, config, tenantColumn, tenantValue, endpoint, now);

            try
            {
                if (config.PurgesSoftDeleted)
                    purged += await SweepExpiredAsync(sweep, RetainMode(sweep), dryRun, candidates, tally, cancellationToken);

                if (config.ExpiresLiveRows)
                    purged += await SweepExpiredAsync(sweep, TtlMode(sweep, waiting), dryRun, candidates, tally, cancellationToken);
            }
            catch (Exception ex) when (config.ClearsFields && ex is not OperationCanceledException)
            {
                // The clear is a rule of its own: a purge that cannot be read does not take it down.
                ReportFailedSweep(ex, table, tally);
            }

            // After the purges, which take the row with its values where they apply.
            if (config.ClearsFields)
                tally.RowsCleared += await SweepExpiredAsync(sweep, ClearMode(sweep, kept), dryRun, candidates, tally, cancellationToken);

            if (config.ClearsFields && kept is not null)
                tally.RowsCleared += await SweepExpiredAsync(sweep, ClearEmptiedMode(sweep, kept), dryRun, candidates, tally, cancellationToken);

            return purged;
        }

        // retain: hard-purge rows already soft-deleted before the cutoff. The scoped read targets
        // ONLY-deleted rows (default reads hide them); the delete uses the pipeline's declared
        // hard-delete route so it reaches a row a soft-delete UPDATE could never match.
        private static ModeSweep RetainMode(TableSweep sweep)
        {
            var readContext = sweep.TenantContext();
            // Flip the soft-delete read filter to IS NOT NULL so the scoped read returns the
            // already-soft-deleted rows retain exists to purge.
            readContext[SoftDeleteModuleApi.OnlyDeletedKey] = true;

            var hardRole = sweep.Table.GetMetadataValue(MetadataKeys.SoftDelete.HardDeleteRole);

            return new ModeSweep(
                RetentionMode.Retain,
                new ExpiredRowRead(sweep.Config.RetainAnchorColumn!, sweep.Now - sweep.Config.RetainWindow!.Value, readContext),
                row =>
                {
                    var deleteContext = sweep.TenantContext();
                    // Grant EXACTLY the table's declared hard-delete role (nothing broader) so the
                    // pipeline's role gate authorizes the system purge. A table with no declared role
                    // refuses every hard delete, so model load requires the role on a retain table.
                    if (!string.IsNullOrWhiteSpace(hardRole))
                        deleteContext["roles"] = new[] { hardRole };
                    // Mark this delete an erasure so the change-history writer tombstones the trail
                    // instead of re-persisting the before-image of the PII being purged.
                    deleteContext[HistoryErasure.ContextKey] = HistoryErasure.Marker;

                    return new MutationIntent
                    {
                        Table = QualifiedName(sweep.Table),
                        Action = MutationIntentAction.Delete,
                        Data = row.StillExpired,
                        PrimaryKey = row.PrimaryKey,
                        ModuleArguments = HardDeleteArguments,
                        UserContext = deleteContext,
                        Endpoint = sweep.Endpoint,
                        HiddenTableAccess = HiddenTableAccess.Granted,
                        CallerRuleExemption = CallerRuleExemption.Granted,
                    };
                });
        }

        // ttl: expire live rows anchored on the explicit ttl column. Route a PLAIN Delete intent and
        // let the pipeline decide hard-vs-soft — the engine never special-cases soft-delete. Rows in
        // waiting already have a purge queued for approval.
        private static ModeSweep TtlMode(TableSweep sweep, IReadOnlySet<string>? waiting) => new(
            RetentionMode.Ttl,
            // Default read context: the soft-delete filter (if any) hides already-deleted rows, which
            // is correct — ttl targets LIVE rows.
            new ExpiredRowRead(sweep.Config.TtlAnchorColumn!, sweep.Now - sweep.Config.TtlWindow!.Value, sweep.TenantContext()),
            row =>
            {
                var deleteContext = sweep.TenantContext();
                // Mark this delete an erasure. When the pipeline hard-deletes (a ttl table with
                // no soft-delete), the history writer tombstones the trail; when it SOFT-deletes
                // (ttl on a soft-delete table), the writer records normally — the erasure branch
                // is gated on a physical delete, so the marker is harmless there.
                deleteContext[HistoryErasure.ContextKey] = HistoryErasure.Marker;

                return new MutationIntent
                {
                    Table = QualifiedName(sweep.Table),
                    Action = MutationIntentAction.Delete,
                    Data = row.StillExpired,
                    PrimaryKey = row.PrimaryKey,
                    UserContext = deleteContext,
                    Endpoint = sweep.Endpoint,
                    HiddenTableAccess = HiddenTableAccess.Granted,
                    CallerRuleExemption = CallerRuleExemption.Granted,
                };
            },
            waiting);

        // clear-after: empty the clear-columns of live and soft-deleted rows alike.
        private static ModeSweep ClearMode(TableSweep sweep, KeptValues? kept, bool emptied = false)
        {
            var (table, config) = (sweep.Table, sweep.Config);
            var readContext = sweep.TenantContext();
            readContext[SoftDeleteModuleApi.IncludeDeletedKey] = true;
            // The update sends the version it read, as any writer of the table has to.
            var token = table.GetMetadataValue(MetadataKeys.Concurrency.Token)?.Trim() is { Length: > 0 } name
                ? table.ColumnLookup[name].ColumnName
                : null;

            // Any column that holds a value, or all empty. The write asks again, so of two hosts in one pass
            // the second leaves the row that the first has cleared.
            TableFilter Due() => emptied
                ? Compare(table, config, FilterType.And, FilterOperators.Eq)
                : Compare(table, config, FilterType.Or, FilterOperators.Neq);

            return new ModeSweep(
                RetentionMode.Clear,
                new ExpiredRowRead(config.ClearAnchorColumn!, sweep.Now - config.ClearWindow!.Value, readContext)
                {
                    Due = Due(),
                    AlsoRead = new[] { token, HistoryConfig.ResolveTenantScopeColumn(table) }.OfType<string>().ToList(),
                },
                row =>
                {
                    kept?.Forget(row.PrimaryKey);
                    var clear = new FieldClear(
                        table, config.ClearColumns,
                        TableFilter.CombineAnd(
                            TableFilterFactory.Equals(table, config.ClearAnchorColumn!, row.StillExpired[config.ClearAnchorColumn!]), Due()));
                    var data = new Dictionary<string, object?>(clear.Values, StringComparer.OrdinalIgnoreCase);
                    if (token is not null)
                        data[token] = row.AlsoRead[token];

                    return new MutationIntent
                    {
                        Table = QualifiedName(table),
                        Action = MutationIntentAction.Update,
                        Data = data,
                        PrimaryKey = row.PrimaryKey,
                        UserContext = sweep.TenantContext(),
                        Endpoint = sweep.Endpoint,
                        HiddenTableAccess = HiddenTableAccess.Granted,
                        Clear = clear,
                        CallerRuleExemption = CallerRuleExemption.Granted,
                    };
                });
        }

        // The same clear for the rows ClearMode does not read: every column holds its cleared value, and
        // the row is due only when its history or undo records still hold another.
        private static ModeSweep ClearEmptiedMode(TableSweep sweep, KeptValues kept)
        {
            var tenantColumn = HistoryConfig.ResolveTenantScopeColumn(sweep.Table);
            return ClearMode(sweep, kept, emptied: true) with
            {
                Pick = async (rows, cancellationToken) =>
                {
                    var held = await kept.HeldForAsync(
                        rows.Select(row => (row.PrimaryKey, tenantColumn is null ? null : row.AlsoRead[tenantColumn])).ToList(), cancellationToken);
                    return rows.Where((_, i) => held[i]).ToList();
                },
            };
        }

        // The columns against their cleared values: any that differs, or all that equal. The engine names
        // the columns, not a caller, so the guards on what a caller may filter by (an encrypted column)
        // pass it over.
        private static TableFilter Compare(IDbTable table, RetentionConfig config, FilterType join, string relation)
        {
            var terms = FieldClear.ValuesOf(table, config.ClearColumns).Select(column => new TableFilter
            {
                Table = table,
                ColumnName = column.Key,
                FilterType = FilterType.Join,
                ServerDerived = true,
                Next = new TableFilter { RelationName = relation, Value = column.Value is null ? null : TableFilter.EmptyText.Instance, FilterType = FilterType.Relation },
            }).ToList();
            return join == FilterType.Or
                ? new TableFilter { FilterType = join, Or = terms }
                : new TableFilter { FilterType = join, And = terms };
        }

        // The one read-then-write loop every mode shares. Reads expired rows in key order, a batch
        // at a time, each read starting after the last key the previous one returned, until a read
        // comes back short or the pass has visited _maxRowsPerPass rows. Each write commits on its
        // own; one that throws (a row an FK or trigger refuses to let go) is logged, counted and
        // passed over, and the key cursor moves past it, so one poison row neither stops the pass
        // nor pins every later batch behind it. A pass that used up its rows leaves its last key in
        // _resumeAfter; the next one starts there, and at the lowest key again once the end is reached.
        // Dry-run walks the identical reads and reports them, and leaves _resumeAfter as it is.
        private async Task<int> SweepExpiredAsync(
            TableSweep target, ModeSweep mode, bool dryRun, List<RetentionCandidate>? candidates,
            PassTally tally, CancellationToken cancellationToken)
        {
            var (table, waiting) = (target.Table, mode.Waiting);
            var written = 0;
            var visited = 0;
            var sweep = new SweepKey(target.Endpoint, table.TableSchema, table.DbName, mode.Mode, mode.Pick is not null, target.TenantValue?.ToString());
            var after = _resumeAfter.GetValueOrDefault(sweep);
            var resumed = after is not null;
            while (visited < _maxRowsPerPass)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A row whose purge waits for approval is passed over and not counted, or a table with
                // _maxRowsPerPass of them would never reach the rows behind. The read stays a whole
                // batch then, so a small remainder does not walk past them one by one.
                var remaining = _maxRowsPerPass - visited;
                var limit = waiting is { Count: > 0 } ? _batchSize : Math.Min(_batchSize, remaining);
                var read = await ReadExpiredKeysAsync(_reader, table, mode.Read, target.Endpoint, after, limit, cancellationToken);
                var rows = waiting is { Count: > 0 }
                    ? read.Where(row => !waiting.Contains(PendingChangeStore.RowKey(row.PrimaryKey))).Take(remaining).ToList()
                    : read;
                visited += rows.Count;
                // Looked up means visited, due or not: the lookup is the work the limit bounds.
                var due = mode.Pick is null || rows.Count == 0 ? rows : await mode.Pick(rows, cancellationToken);

                // Dry-run reports the SAME candidate set the reads produce and routes NO write —
                // see PurgeOnceAsync(dryRun).
                if (dryRun)
                    written += ReportCandidates(candidates!, table, mode.Mode, target.TenantValue, due);
                else
                    foreach (var row in due)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            written += (await _writer.ExecuteAsync(mode.Write(row), cancellationToken)).AffectedRows ?? 0;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // The key stays out of the log: it can be a personal identifier.
                            _logger?.LogWarning(ex, "Retention {Mode} purge could not {Write} a row of '{Schema}.{Table}'; skipping it this pass.",
                                mode.Mode, mode.Mode == RetentionMode.Clear ? "clear" : "delete", table.TableSchema, table.DbName);
                            tally.RowsFailed++;
                        }
                    }

                // The last visited row, not the last read one: a read can hold more than the pass may visit.
                if (visited >= _maxRowsPerPass)
                {
                    if (!dryRun)
                        _resumeAfter[sweep] = rows[^1].PrimaryKey;
                    break;
                }
                if (read.Count < limit)
                {
                    if (!dryRun)
                        _resumeAfter.TryRemove(sweep, out _);
                    if (!resumed || visited > 0)
                        break;
                    // Nothing was left behind the remembered key: use this pass from the start.
                    resumed = false;
                    after = null;
                    continue;
                }
                after = read[^1].PrimaryKey;
            }
            return written;
        }

        // One sweep's identity across passes: what _resumeAfter keeps a key for.
        private readonly record struct SweepKey(string? Endpoint, string Schema, string Table, RetentionMode Mode, bool LooksUp, string? Tenant);

        // Records the read's candidate keys into the dry-run report and returns their count.
        // The keys come straight from ReadExpiredKeysAsync — the SAME selection a live pass
        // writes from — so the reported set equals what the next live pass takes.
        private static int ReportCandidates(
            List<RetentionCandidate> candidates, IDbTable table, RetentionMode mode,
            object? tenantValue, IReadOnlyList<ExpiredRow> rows)
        {
            foreach (var row in rows)
                candidates.Add(new RetentionCandidate(table.DbName, mode, tenantValue, row.PrimaryKey));
            return rows.Count;
        }

        /// <summary>
        /// Whether a <c>ttl</c> sweep at <paramref name="now"/> would purge the row with this key, by the
        /// table's current rule and the sweep's own read. Returns the sweep's delete condition, or null when
        /// the table has no <c>ttl</c> or the row is not expired, not there, or in another tenant.
        /// </summary>
        internal static async Task<IReadOnlyDictionary<string, object?>?> FindExpiredByTtlAsync(
            IQueryIntentExecutor reader, IDbModel model, IDbTable table, IReadOnlyList<object?> key,
            object? tenantValue, string? endpoint, DateTime now, CancellationToken cancellationToken)
        {
            var config = RetentionConfig.FromTable(table);
            if (!config.ExpiresLiveRows)
                return null;
            var rows = await ReadExpiredKeysAsync(
                reader, table,
                new ExpiredRowRead(config.TtlAnchorColumn!, now - config.TtlWindow!.Value,
                    BuildTenantContext(model, NormalizeTenantColumn(table), tenantValue)),
                endpoint, afterKey: null, limit: 1, cancellationToken, onlyKey: key);
            return rows.Count == 0 ? null : rows[0].StillExpired;
        }

        // Reads up to _batchSize expired rows through the scoped read seam. The tenant/
        // soft-delete/policy transformers apply from the read's context; the engine adds ONLY the cutoff
        // predicate (anchor < cutoff) as a parameterized GqlObjectQuery filter — no hand-built SQL.
        // Each row carries the anchor value the read saw: the delete runs later, in its own
        // transaction, and matches the row only while that anchor is unchanged (see ExpiredRow).
        private static async Task<List<ExpiredRow>> ReadExpiredKeysAsync(
            IQueryIntentExecutor reader, IDbTable table, ExpiredRowRead read, string? endpoint,
            IReadOnlyList<object?>? afterKey, int limit,
            CancellationToken cancellationToken, IReadOnlyList<object?>? onlyKey = null)
        {
            var anchorColumn = read.AnchorColumn;
            var keyColumns = table.KeyColumns.ToList();
            if (keyColumns.Count == 0)
                throw new BifrostExecutionError(
                    $"Table '{table.TableSchema}.{table.DbName}' has no primary key; a retention purge cannot address its rows.");

            var filter = new Dictionary<string, object?>
            {
                [anchorColumn] = new Dictionary<string, object?> { ["_lt"] = read.Cutoff },
            };
            if (afterKey is not null)
                filter = new Dictionary<string, object?>
                {
                    ["and"] = new List<object?> { filter, KeysAfter(keyColumns, afterKey) },
                };

            if (onlyKey is not null)
                filter = new Dictionary<string, object?>
                {
                    ["and"] = keyColumns
                        .Select((column, i) => (object?)new Dictionary<string, object?>
                        {
                            [column.GraphQlName] = new Dictionary<string, object?> { ["_eq"] = onlyKey[i] },
                        })
                        .Prepend(filter).ToList(),
                };

            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
                Limit = limit,
                Filter = read.Due is null
                    ? TableFilter.FromObject(filter, table)
                    : TableFilter.CombineAnd(TableFilter.FromObject(filter, table), read.Due),
            };
            // Select and order by the key columns so the bounded batch is deterministic and the
            // key cursor (KeysAfter) continues where the previous read stopped.
            foreach (var keyColumn in keyColumns)
            {
                query.ScalarColumns.Add(new GqlObjectColumn(keyColumn.ColumnName));
                query.Sort.Add($"{keyColumn.ColumnName}_asc");
            }
            foreach (var column in read.AlsoRead.Prepend(anchorColumn))
                if (!query.ScalarColumns.Any(c => string.Equals(c.DbDbName, column, StringComparison.OrdinalIgnoreCase)))
                    query.ScalarColumns.Add(new GqlObjectColumn(column));

            var result = await reader.ExecuteAsync(new QueryIntent
            {
                Query = query,
                UserContext = read.Context,
                Endpoint = endpoint,
                HiddenTableAccess = HiddenTableAccess.Granted,
                CallerRuleExemption = CallerRuleExemption.Granted,
            }, cancellationToken);

            var keys = new List<ExpiredRow>(result.Rows.Count);
            foreach (var row in result.Rows)
            {
                var lookup = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase);
                var pk = new object?[keyColumns.Count];
                for (var i = 0; i < keyColumns.Count; i++)
                {
                    if (!lookup.TryGetValue(keyColumns[i].ColumnName, out var value))
                        throw new BifrostExecutionError(
                            $"Retention read for '{table.TableSchema}.{table.DbName}' did not return key column '{keyColumns[i].ColumnName}'.");
                    pk[i] = value;
                }
                if (!lookup.TryGetValue(anchorColumn, out var anchor))
                    throw new BifrostExecutionError(
                        $"Retention read for '{table.TableSchema}.{table.DbName}' did not return anchor column '{anchorColumn}'.");
                var also = read.AlsoRead.ToDictionary(
                    column => column,
                    column => lookup.TryGetValue(column, out var value)
                        ? value
                        : throw new BifrostExecutionError($"Retention read for '{table.TableSchema}.{table.DbName}' did not return column '{column}'."),
                    StringComparer.OrdinalIgnoreCase);
                keys.Add(new ExpiredRow(pk, new Dictionary<string, object?> { [anchorColumn] = anchor }, also));
            }
            return keys;
        }

        // The keyset predicate "key > afterKey" in key order: for (k1, k2) it is
        // k1 > a1 OR (k1 = a1 AND k2 > a2), built as a filter object so values stay parameters.
        private static Dictionary<string, object?> KeysAfter(IReadOnlyList<ColumnDto> keyColumns, IReadOnlyList<object?> afterKey)
        {
            var alternatives = new List<object?>(keyColumns.Count);
            for (var i = 0; i < keyColumns.Count; i++)
            {
                var terms = new List<object?>(i + 1);
                for (var j = 0; j < i; j++)
                    terms.Add(new Dictionary<string, object?> { [keyColumns[j].GraphQlName] = new Dictionary<string, object?> { ["_eq"] = afterKey[j] } });
                terms.Add(new Dictionary<string, object?> { [keyColumns[i].GraphQlName] = new Dictionary<string, object?> { ["_gt"] = afterKey[i] } });
                alternatives.Add(terms.Count == 1 ? terms[0] : new Dictionary<string, object?> { ["and"] = terms });
            }
            return alternatives.Count == 1
                ? (Dictionary<string, object?>)alternatives[0]!
                : new Dictionary<string, object?> { ["or"] = alternatives };
        }

        /// <summary>
        /// The ONE legitimate cross-tenant read: SELECT DISTINCT of the tenant column so the sweep
        /// can fan out one scoped purge per tenant. It returns ONLY tenant identifiers — never row
        /// data — and every actual purge that follows is tenant-scoped by the pipeline. Emitted via
        /// <see cref="ISqlDialect"/> (no dialect literal in the engine).
        /// </summary>
        private static async Task<IReadOnlyList<object?>> EnumerateTenantsAsync(
            IDbTable table, string tenantColumn, IDbConnFactory connFactory, CancellationToken cancellationToken)
        {
            var dialect = connFactory.Dialect;
            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);
            var sql = BuildTenantEnumerationSql(dialect, tableRef, tenantColumn);

            await using var conn = connFactory.GetConnection();
            await conn.OpenAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;

            var tenants = new List<object?>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                tenants.Add(await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetValue(0));
            return tenants;
        }

        /// <summary>
        /// The DISTINCT-tenant enumeration SELECT, emitted entirely through
        /// <see cref="ISqlDialect"/> (no dialect literal), so it renders valid on every
        /// supported dialect. Reads ONLY the set of non-null tenant identifiers — never row
        /// data — so the sweep can fan out one tenant-scoped purge per tenant.
        /// </summary>
        internal static string BuildTenantEnumerationSql(ISqlDialect dialect, string tableRef, string tenantColumn)
        {
            var column = dialect.EscapeIdentifier(tenantColumn);
            return $"SELECT DISTINCT {column} FROM {tableRef} WHERE {column} IS NOT NULL;";
        }

        // Synthesizes the per-tenant system context. For a tenant-scoped table it carries only the
        // tenant claim under the model's resolved context key, so TenantMutationTransformer narrows
        // every read and write to that tenant. For a non-tenant table it is empty (no tenant
        // boundary exists to scope).
        private static IDictionary<string, object?> BuildTenantContext(
            IDbModel model, string? tenantColumn, object? tenantValue)
        {
            var context = new Dictionary<string, object?>();
            if (tenantColumn is not null)
                context[TenantFilterTransformer.ResolveTenantContextKey(model)] = tenantValue;
            return context;
        }

        private static string? NormalizeTenantColumn(IDbTable table)
        {
            var tenantColumn = table.GetMetadataValue(MetadataKeys.Security.TenantFilter);
            return string.IsNullOrWhiteSpace(tenantColumn) ? null : tenantColumn.Trim();
        }

        // Schema-qualified, so the purge names exactly the table it read — never another schema's
        // table of the same name, exposed or hidden.
        private static string QualifiedName(IDbTable table) => $"{table.TableSchema}.{table.DbName}";

        // One expired row as the read saw it. StillExpired is the delete's Data: the pipeline turns
        // a delete's client columns into WHERE terms (TableMutationPipeline.SelectPredicateColumns),
        // so the delete matches only while the anchor still holds the value the read judged
        // expired. A session touched after the read, or a soft-deleted row restored after it,
        // no longer matches and is left alone; the next pass re-reads it. A clear sets the same
        // condition as its FieldClear.StillDue.
        private sealed record ExpiredRow(
            IReadOnlyList<object?> PrimaryKey, IReadOnlyDictionary<string, object?> StillExpired,
            IReadOnlyDictionary<string, object?> AlsoRead);

        // One (table, tenant) of one pass: what every mode's sweep of it shares.
        private sealed record TableSweep(
            IDbModel Model, IDbTable Table, RetentionConfig Config, string? TenantColumn, object? TenantValue,
            string? Endpoint, DateTime Now)
        {
            public IDictionary<string, object?> TenantContext() => BuildTenantContext(Model, TenantColumn, TenantValue);
        }

        // Which rows one mode finds expired, and the system context it reads them under.
        // Due narrows them further; AlsoRead are columns each row brings along for its write.
        private sealed record ExpiredRowRead(string AnchorColumn, DateTime Cutoff, IDictionary<string, object?> Context)
        {
            public TableFilter? Due { get; init; }
            public IReadOnlyList<string> AlsoRead { get; init; } = Array.Empty<string>();
        }

        // What sets one mode apart in SweepExpiredAsync: its read, the write one expired row gets, and
        // the rows (PendingChangeStore.RowKey) it passes over because that write waits for approval. Pick
        // takes from the rows of one read those that are due, where the read alone cannot tell.
        private sealed record ModeSweep(
            RetentionMode Mode, ExpiredRowRead Read, Func<ExpiredRow, MutationIntent> Write, IReadOnlySet<string>? Waiting = null)
        {
            public Func<List<ExpiredRow>, CancellationToken, Task<List<ExpiredRow>>>? Pick { get; init; }
        }

        private sealed record EndpointModel(string? Path, IDbModel Model, IDbConnFactory ConnFactory);

        // What one pass counts besides the purged rows: cleared rows, and the failures it contained
        // instead of aborting on (rows whose write threw, (table, tenant) sweeps whose read threw).
        internal sealed class PassTally
        {
            public int RowsCleared;
            public int RowsFailed;
            public int SweepsFailed;
        }

        // One endpoint's view of one table. Config is null when that endpoint's config is invalid.
        private sealed record EndpointTableView(EndpointModel Endpoint, IDbTable Table, RetentionConfig? Config);

        private readonly record struct PhysicalTableKey(string Database, string Schema, string Table);

        // The view a pass sweeps, or null when the physical table is skipped. DeclaresRetention keeps
        // the loop alive for a table some endpoint validly opts in, even while it is skipped.
        private sealed record PhysicalTablePlan(SweepTarget? Target, bool DeclaresRetention);

        private sealed record SweepTarget(
            string? Endpoint, IDbModel Model, IDbConnFactory ConnFactory, IDbTable Table, RetentionConfig Config);

        // Everything that decides what retention does to a table. Two endpoints agree on a physical
        // table only when these are equal.
        private readonly record struct RetentionShape(
            TimeSpan? RetainWindow, string RetainAnchor, TimeSpan? TtlWindow, string TtlAnchor,
            TimeSpan? ClearWindow, string ClearAnchor, string ClearColumns,
            string TenantColumn, string SoftDeleteColumn, string HardDeleteRole)
        {
            public static RetentionShape Of(IDbTable table, RetentionConfig config) => new(
                config.RetainWindow, StringNormalizer.Normalize(config.RetainAnchorColumn),
                config.TtlWindow, StringNormalizer.Normalize(config.TtlAnchorColumn),
                config.ClearWindow, StringNormalizer.Normalize(config.ClearAnchorColumn),
                string.Join(",", config.ClearColumns.Select(c => StringNormalizer.Normalize(c)).Order(StringComparer.Ordinal)),
                StringNormalizer.Normalize(NormalizeTenantColumn(table)),
                StringNormalizer.Normalize(table.GetMetadataValue(MetadataKeys.SoftDelete.Column)),
                table.GetMetadataValue(MetadataKeys.SoftDelete.HardDeleteRole)?.Trim() ?? "");
        }
    }

    /// <summary>
    /// The result of one <see cref="RetentionPurgeEngine.PurgeOnceAsync"/> pass:
    /// <see cref="TablesSwept"/> tables had retention applied, <see cref="RowsPurged"/> rows were
    /// actually deleted (scoped-away no-ops do not count), and <see cref="TablesSkipped"/> tables
    /// were skipped fail-closed on an invalid config. <see cref="Candidates"/> is populated ONLY
    /// on a dry-run pass — the rows the pass WOULD purge or clear, read via the same selection path a live
    /// pass writes from — and is empty for a live pass.
    /// </summary>
    public readonly record struct RetentionPurgeOutcome(
        int TablesSwept, int RowsPurged, int TablesSkipped, IReadOnlyList<RetentionCandidate> Candidates)
    {
        /// <summary>Rows that stay and had their <c>clear-columns</c> cleared.</summary>
        public int RowsCleared { get; init; }

        /// <summary>Rows whose delete or clear threw; each was logged and passed over. The next pass retries them.</summary>
        public int RowsFailed { get; init; }

        /// <summary>(table, tenant) sweeps whose read threw; each was logged and the pass went on.</summary>
        public int SweepsFailed { get; init; }
    }

    /// <summary>Which retention window selected a candidate row.</summary>
    public enum RetentionMode
    {
        /// <summary>Live-row expiry (<c>ttl</c>).</summary>
        Ttl,

        /// <summary>Hard-purge of an already-soft-deleted row (<c>retain</c>).</summary>
        Retain,

        /// <summary>Clearing the <c>clear-columns</c> of a row that stays (<c>clear-after</c>).</summary>
        Clear,
    }

    /// <summary>
    /// One row a dry-run pass reports it WOULD purge or clear: the <see cref="Table"/> DB name, the
    /// <see cref="Mode"/> that selected it, the <see cref="Tenant"/> the sweep scoped to (null
    /// for a non-tenant table), and its positional <see cref="PrimaryKey"/>. Produced by the
    /// same scoped read a live pass writes from, so a live pass then takes exactly this set.
    /// </summary>
    public readonly record struct RetentionCandidate(
        string Table, RetentionMode Mode, object? Tenant, IReadOnlyList<object?> PrimaryKey);
}
