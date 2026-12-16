using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Drains the transactional outbox (slice 1-3 writer) and delivers each captured
    /// change to a registered <see cref="IEventSink"/> as a CloudEvents 1.0 envelope
    /// (<see cref="CloudEventEnvelope.Build"/>). One monotonic-order polling loop with
    /// jittered exponential backoff on transient sink failure.
    ///
    /// <para>Ownership split mirrors <c>IProtocolAdapter</c>: this engine lives in Core
    /// (no hosting dependency); the host wraps <see cref="RunAsync"/> in an
    /// <see cref="Microsoft.Extensions.Hosting.IHostedService"/> (see
    /// <c>BifrostServiceRegistrar</c>). The sink owns the wire; the dispatcher owns
    /// drain order, <c>dispatched_at</c> stamping, attempt counting, and backoff — a
    /// sink never touches the outbox table.</para>
    ///
    /// <para>Fail-safe: a per-row sink exception is caught, logged server-side, and
    /// converted to a transient failure; the loop never lets an exception escape to the
    /// host, and honours the shutdown <see cref="CancellationToken"/>. A non-CDC host
    /// (no <see cref="MetadataKeys.Cdc.OutboxTable"/> configured) idles: each pass reads
    /// only the cached model, never the database, so a reload that adds an outbox is
    /// drained.</para>
    /// </summary>
    public sealed class OutboxDispatcher
    {
        // Base cadence between drain passes when the queue is empty or fully drained.
        private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);
        // Exponential-backoff floor/ceiling applied after a transient sink failure, unless the
        // host's Cdc:Delivery section sets others (OutboxDeliverySettings).
        private static readonly TimeSpan BaseBackoff = OutboxDeliverySettings.DefaultBaseBackoff;
        private static readonly TimeSpan MaxBackoff = OutboxDeliverySettings.DefaultMaxBackoff;
        // Rows read per pass: bounds memory and keeps a stuck row from starving shutdown.
        private const int BatchSize = 100;
        // Pages one pass reads at most when keys that failed this pass fill whole batches: the
        // pass reads past their pending rows to reach the keys behind them, up to this bound.
        internal const int MaxScanPages = 10;
        // How long a claim on an outbox row (claimed_by / claimed_until) lasts. The pass renews a
        // row's claim just before delivering it, so only a host that stopped (crashed, or stuck
        // longer than this in one delivery) loses it; another host then retries the row. Claims
        // are stamped and compared with the database server's clock (ISqlDialect.UtcNowSql),
        // so hosts need not agree on the time.
        internal static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
        private readonly PathCache<Inputs> _pathCache;
        private readonly IEventSink? _sink;
        private readonly Func<double> _jitter;
        private readonly ILogger? _logger;
        private readonly OutboxDeliverySettings _delivery;
        // True while the endpoint model keeps failing to load, so a failure is logged once per
        // streak rather than every pass.
        private bool _modelLoadFailing;
        // Released by an outbox-wake-channel notification; ends an idle wait early.
        private readonly SemaphoreSlim _wake = new(0, 1);
        // The running wake listen, restarted when the model names another channel or database.
        private (string Channel, IDbNotificationListener Listener, CancellationTokenSource Stop)? _wakeListen;

        /// <summary>The wait between passes when there is nothing to drain (tests shorten it).</summary>
        internal TimeSpan PollInterval { get; init; } = DefaultPollInterval;

        /// <summary>The clock the loop waits on between passes (tests inject a fake one).</summary>
        internal TimeProvider Time { get; init; } = TimeProvider.System;

        /// <param name="pathCache">The endpoint cache the GraphQL middleware populates; its
        /// first value carries the resolved <c>model</c> and <c>connFactory</c>.</param>
        /// <param name="sink">The delivery target. Null when no sink is registered — the
        /// dispatcher then idles rather than busy-looping over undeliverable rows.</param>
        /// <param name="jitter">Injected randomness in [0,1) for deterministic backoff under
        /// test; defaults to <see cref="Random.Shared"/>.</param>
        /// <param name="maxAttempts">An attempt cap: once a row has failed this many times it is
        /// dead-lettered (never re-dispatched, never deleted). Zero or less (the default) keeps the
        /// cap of <paramref name="delivery"/>, which has none unless configured.</param>
        /// <param name="delivery">The retry budget and back-off (the host's <c>Cdc:Delivery</c>
        /// section); <see cref="OutboxDeliverySettings.Default"/> when null: retry for 72 hours.</param>
        public OutboxDispatcher(
            PathCache<Inputs> pathCache,
            IEventSink? sink = null,
            Func<double>? jitter = null,
            ILogger? logger = null,
            int maxAttempts = 0,
            OutboxDeliverySettings? delivery = null)
        {
            _pathCache = pathCache ?? throw new ArgumentNullException(nameof(pathCache));
            _sink = sink;
            _jitter = jitter ?? Random.Shared.NextDouble;
            _logger = logger;
            delivery ??= OutboxDeliverySettings.Default;
            _delivery = maxAttempts > 0
                ? new OutboxDeliverySettings(delivery.RetryFor, maxAttempts, delivery.BaseBackoff, delivery.MaxBackoff, delivery.MaxConcurrency)
                : delivery;
        }

        /// <summary>The retry budget and back-off this dispatcher runs with.</summary>
        public OutboxDeliverySettings Delivery => _delivery;

        /// <summary>
        /// The polling loop. Resolves the model/connection lazily each pass, idles (without
        /// database access) while the current model configures no outbox, so a reload that
        /// adds one is picked up on the next pass. Stops when no sink is registered. Drains one batch per pass in monotonic id order,
        /// and backs off after a transient failure. Runs until <paramref name="cancellationToken"/>
        /// is signalled; never throws to the caller.
        /// </summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var delay = PollInterval;
                var idle = true;
                try
                {
                    var (model, connFactory) = await ResolveAsync();
                    if (model is not null && connFactory is not null)
                    {
                        EnsureWakeListen(model, connFactory, cancellationToken);
                        var outboxName = model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable);
                        if (string.IsNullOrWhiteSpace(outboxName))
                        {
                            // No table opts into CDC on the CURRENT model: idle this pass without
                            // touching the database, but keep the loop alive. A schema or metadata
                            // reload can add an outbox later, and the next pass must see it; a
                            // non-CDC host pays one cached model lookup per poll interval.
                            _logger?.LogDebug("CDC outbox dispatcher idle: no '{Key}' configured.",
                                MetadataKeys.Cdc.OutboxTable);
                        }
                        else if (_sink is null)
                        {
                            _logger?.LogWarning(
                                "CDC outbox is configured ('{Key}') but no IEventSink is registered; " +
                                "the dispatcher is idle. Register a sink to drain events.",
                                MetadataKeys.Cdc.OutboxTable);
                            return;
                        }
                        else
                        {
                            WarnOnceWithoutClaimColumns(model, connFactory.Dialect, outboxName);
                            var outcome = await DrainOnceAsync(model, connFactory, _sink, _logger, BatchSize,
                                _delivery.MaxAttempts, cancellationToken, utcNow: () => Time.GetUtcNow().UtcDateTime,
                                retryFor: _delivery.RetryFor, maxConcurrency: _delivery.MaxConcurrency);
                            delay = NextDelay(outcome, BatchSize, _jitter, PollInterval, _delivery.BaseBackoff, _delivery.MaxBackoff);
                            idle = outcome.FailedAttempts is null;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Fail-safe: a resolution/drain error must not kill the hosted service.
                    _logger?.LogError(ex, "CDC outbox dispatcher drain pass failed; retrying after backoff.");
                }

                try
                {
                    if (idle && _wakeListen is not null)
                        await WaitIdleAsync(delay, cancellationToken);
                    else
                        await Task.Delay(delay, Time, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            _wakeListen?.Stop.Cancel();
            _wakeListen = null;
        }

        // An idle wait that a wake-channel notification ends early. A back-off after a failure
        // never takes this path, so a notification cannot hurry a retry the downstream refused.
        private async Task WaitIdleAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (delay <= TimeSpan.Zero)
                return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sleep = Task.Delay(delay, Time, linked.Token);
            var wake = _wake.WaitAsync(linked.Token);
            await Task.WhenAny(sleep, wake);
            linked.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }

        internal void Wake()
        {
            try
            {
                if (_wake.CurrentCount == 0)
                    _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }

        // Starts, restarts or stops the LISTEN on the model's outbox-wake-channel. A model without
        // the key, or a database without notifications, runs on the poll interval alone.
        private void EnsureWakeListen(IDbModel model, IDbConnFactory connFactory, CancellationToken stopping)
        {
            string? channel;
            try
            {
                channel = OutboxWakeChannel.FromModel(model);
            }
            catch (InvalidOperationException)
            {
                channel = null; // Model load refuses a bad value; a hand-built model just polls.
            }
            var listener = channel is null ? null : connFactory.NotificationListener;
            if (_wakeListen is { } current && current.Channel == channel && Equals(current.Listener, listener))
                return;
            _wakeListen?.Stop.Cancel();
            _wakeListen = null;
            if (channel is null || listener is null)
                return;
            var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _wakeListen = (channel, listener, stop);
            _ = Task.Run(() => WakeListenLoopAsync(channel, listener, stop.Token), CancellationToken.None);
        }

        private async Task WakeListenLoopAsync(string channel, IDbNotificationListener listener, CancellationToken stop)
        {
            var retry = TimeSpan.FromSeconds(1);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    // Once listening, drain: a row committed before LISTEN began sent its
                    // notification to nobody.
                    await listener.ListenAsync(channel, () =>
                    {
                        retry = TimeSpan.FromSeconds(1);
                        Wake();
                        return Task.CompletedTask;
                    }, Wake, TimeSpan.FromMinutes(1), stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(
                        "CDC outbox wake channel '{Channel}' stopped listening ({Error}); reconnecting in {Delay}. " +
                        "Until then rows are drained at the poll interval.",
                        channel, ex.GetType().Name, retry);
                }
                try
                {
                    await Task.Delay(retry, Time, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                retry = retry < TimeSpan.FromMinutes(1) ? retry + retry : TimeSpan.FromMinutes(1);
            }
        }

        /// <summary>
        /// The wait before the next drain pass. A failed delivery backs off; a pass that
        /// delivered a full batch with no failure runs again at once, because more rows are
        /// almost certainly queued (sleeping the poll interval there caps drain at
        /// <c>batchSize</c> per interval while the backlog grows); anything else means the
        /// queue is drained, so the loop waits <paramref name="pollInterval"/> (the dispatcher's
        /// <see cref="PollInterval"/>; the 5 s default when omitted). It returned the default
        /// unconditionally, so a shortened interval held only for passes with no outbox.
        /// </summary>
        internal static TimeSpan NextDelay(DrainOutcome outcome, int batchSize, Func<double> jitter, TimeSpan? pollInterval = null,
            TimeSpan? baseBackoff = null, TimeSpan? maxBackoff = null)
        {
            var ceiling = maxBackoff ?? MaxBackoff;
            if (outcome.FailedAttempts is int attempts)
            {
                var backoff = ComputeBackoff(attempts, jitter(), baseBackoff ?? BaseBackoff, ceiling);
                // A downstream that said when to come back (HTTP 429/503 Retry-After) is not
                // retried sooner, up to the back-off ceiling.
                return outcome.RetryAfter is { } asked && asked > backoff
                    ? (asked < ceiling ? asked : ceiling)
                    : backoff;
            }
            // Rows the subscription routed to nobody were stamped too: they used up batch
            // slots, so a batch full of them still means more rows are queued.
            // Rows dead-lettered on a permanent refusal likewise used up slots.
            var next = outcome.Delivered + outcome.Consumed + outcome.DeadLettered >= batchSize
                ? TimeSpan.Zero
                : pollInterval ?? DefaultPollInterval;
            // A sink holding events back is due again at its own time; come back then if sooner.
            return outcome.Deferred is { } deferred && deferred < next ? deferred : next;
        }

        private bool _warnedMultiEndpoint;
        private bool _warnedNoClaimColumns;

        // An outbox without claim columns can be drained by one dispatcher only: a second host
        // would read and deliver the same rows. Say so once, so a scaled-out deployment that
        // has not added the columns learns why it sees duplicates.
        private void WarnOnceWithoutClaimColumns(IDbModel model, ISqlDialect dialect, string outboxName)
        {
            // A database with no row-level claim lock (SQLite: one writer, typically one host)
            // is not scaled out, so the warning would only be noise there.
            if (_warnedNoClaimColumns || (dialect.SkipLockedClause.Length == 0 && dialect.SkipLockedTableHint.Length == 0))
                return;
            var outbox = ModelTableReference.Find(model, outboxName);
            if (outbox is null || OutboxLeaseColumns.Present(outbox))
                return;
            _warnedNoClaimColumns = true;
            _logger?.LogWarning(
                "CDC outbox '{Outbox}' has no '{ClaimedBy}' and '{ClaimedUntil}' columns, so only one host may run " +
                "the dispatcher against it: a second host would deliver the same events again, and out of order. " +
                "Add both columns to drain it from several hosts.",
                outboxName, OutboxLeaseColumns.ClaimedBy, OutboxLeaseColumns.ClaimedUntil);
        }

        private async Task<(IDbModel? Model, IDbConnFactory? ConnFactory)> ResolveAsync()
        {
            // CDC is single-endpoint: this dispatcher (and the webhook sink's secret
            // resolution beside it) reads the FIRST registered endpoint only. In a
            // multi-database host that means the other endpoints' outboxes are never
            // drained — a silent first-pick is the multi-DB hazard the HTTP and binary
            // transports refuse outright, so at minimum it must be visible to the operator.
            if (!_warnedMultiEndpoint && _pathCache.Count > 1)
            {
                _warnedMultiEndpoint = true;
                _logger?.LogWarning(
                    "CDC outbox dispatcher supports a single endpoint but {Count} are registered; " +
                    "only the first registered endpoint's outbox is drained and only its " +
                    "webhook-secret metadata signs deliveries.",
                    _pathCache.Count);
            }

            Inputs? inputs;
            try
            {
                inputs = await _pathCache.GetFirstValueAsync();
            }
            catch (ConnectionNotConfiguredException)
            {
                // Deferred-connection host (started without a connection string): not an
                // error — keep polling quietly until the user connects and the cache resets.
                _logger?.LogDebug("CDC outbox dispatcher idle: no database connection configured yet.");
                return (null, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The endpoint's model did not load (a database provider not registered, the
                // database down). That is not a drain failure, and this loop runs on every host,
                // CDC or not: name the cause once per failing streak, then retry quietly. The
                // GraphQL endpoint reports the same failure on each request.
                if (!_modelLoadFailing)
                {
                    _modelLoadFailing = true;
                    _logger?.LogError(ex,
                        "CDC outbox dispatcher could not load the endpoint's model; it retries every " +
                        "pass and logs again only after a load succeeds.");
                }
                else
                {
                    _logger?.LogDebug(ex, "CDC outbox dispatcher: the endpoint's model still does not load.");
                }
                return (null, null);
            }
            _modelLoadFailing = false;
            if (inputs is null)
                return (null, null);

            var model = inputs.TryGetValue("model", out var m) ? m as IDbModel : null;
            var factory = inputs.TryGetValue("connFactory", out var f) ? f as IDbConnFactory : null;
            return (model, factory);
        }

        /// <summary>
        /// One drain pass: reads a batch of undelivered, non-dead outbox rows in monotonic
        /// <see cref="MetadataKeys.Cdc.ColId"/> order, groups them by aggregate + primary key
        /// (the CloudEvents <c>subject</c>), and delivers each key's rows in id order. On
        /// success the row is stamped <see cref="MetadataKeys.Cdc.ColDispatchedAt"/>.
        ///
        /// <para><b>Per-key ordering, no global head-of-line stall.</b> When a row's delivery
        /// fails transiently, only THAT key stops for the pass (its later rows stay pending so
        /// same-key events never deliver out of id order) — every OTHER key keeps draining. A
        /// stuck or backing-off key never blocks healthy keys. When a batch comes back full and a
        /// key failed in it, the pass reads the next batch (ids after the last one read), still
        /// skipping the failed keys' rows, up to <see cref="MaxScanPages"/> batches: a stuck key
        /// that queues a whole batch of its own rows would otherwise fill every pass and stall
        /// the keys behind it.</para>
        ///
        /// <para><b>Several hosts.</b> When the outbox has the claim columns
        /// (<see cref="OutboxLeaseColumns"/>), each window is read and claimed in one short
        /// transaction: the pass locks the window's rows that no other transaction is locking
        /// (<see cref="ISqlDialect.SkipLockedTableHint"/> / <see cref="ISqlDialect.SkipLockedClause"/>),
        /// takes those whose claim is free or lapsed, and stamps them with its token and a
        /// <see cref="ClaimLease"/> lease. A row it could not take (another host is claiming it
        /// or holds a live claim) blocks its key, like a failed row, so no host delivers a key's
        /// later event while an earlier one is in another host's hands. Each row's claim is
        /// renewed just before delivery and cleared when it is delivered, dead-lettered or
        /// retried; a stopped key gives back its remaining claims.</para>
        ///
        /// <para><b>Held events.</b> A deferred change set's parked event (state
        /// <c>pending_hold</c>) is read but never delivered while held, and it holds its key the
        /// way a failed row does, so a later event for the same row cannot overtake it. Release
        /// (state <c>pending</c>) delivers the key's events in id order; a discarded hold
        /// (<c>suppressed</c>) is not read and blocks nothing.</para>
        ///
        /// <para><b>Dead-letter.</b> Once a row's budget is spent after a transient failure (its
        /// attempt count reaches <paramref name="maxAttempts"/> when that is above zero, or it is
        /// older than <paramref name="retryFor"/> with at least
        /// <see cref="OutboxDeliverySettings.MinAttemptsBeforeAgeLimit"/> failed attempts), its
        /// <see cref="MetadataKeys.Cdc.ColDead"/> flag is set (and <c>attempts</c> incremented):
        /// it is never re-dispatched (the eligible read excludes dead rows) and never deleted —
        /// it stays operator-inspectable. A dead-letter is logged with aggregate + op + attempts
        /// only; the payload and any secret are never logged.</para>
        ///
        /// <para>A <see cref="EventDeliveryResult.PermanentFailure"/> dead-letters the row at once
        /// (attempts incremented, dead flag set) without feeding the backoff; the key's next row
        /// is tried in the same pass.</para>
        ///
        /// <para>A delivery the sink marks <see cref="EventDelivery.NotAttempted"/> (its endpoint is
        /// backing off as a whole, <see cref="GuardedEventSink"/>) spends no attempt: the row stays
        /// pending with its count unchanged, its key waits, and the pass comes back when the sink
        /// is due.</para>
        ///
        /// <para><b>Concurrency.</b> Up to <paramref name="maxConcurrency"/> keys are delivered at
        /// once (<c>Cdc:Delivery:MaxConcurrency</c>, default 4), so one slow answer does not hold
        /// up the rest of the queue. A key's own rows still go one at a time, in id order.</para>
        ///
        /// <para>A per-row exception from the sink or envelope build is caught, logged, and
        /// treated as a transient failure. No-ops when no outbox is configured.</para>
        /// </summary>
        internal static async Task<DrainOutcome> DrainOnceAsync(
            IDbModel model,
            IDbConnFactory connFactory,
            IEventSink sink,
            ILogger? logger,
            int batchSize,
            int maxAttempts,
            CancellationToken cancellationToken,
            TimeSpan? claimLease = null,
            Func<DateTime>? utcNow = null,
            TimeSpan? retryFor = null,
            int maxConcurrency = 1)
        {
            var budget = new OutboxDeliverySettings(retryFor ?? TimeSpan.Zero, maxAttempts, BaseBackoff, MaxBackoff);
            // Guards the pass's shared state (blocked keys, counts) while keys are delivered at once.
            var sync = new object();
            // One database write at a time on the pass's connection, which is not thread-safe.
            using var dbGate = new SemaphoreSlim(1, 1);
            async Task OnConn(Func<Task> write)
            {
                await dbGate.WaitAsync(cancellationToken);
                try { await write(); }
                finally { dbGate.Release(); }
            }
            async Task<T> OnConnFor<T>(Func<Task<T>> write)
            {
                await dbGate.WaitAsync(cancellationToken);
                try { return await write(); }
                finally { dbGate.Release(); }
            }
            var outboxName = model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable);
            if (string.IsNullOrWhiteSpace(outboxName))
                return DrainOutcome.Idle; // Non-CDC host: read nothing, poll nothing.

            var outbox = ModelTableReference.Find(model, outboxName);
            if (outbox is null)
            {
                logger?.LogError("Configured CDC outbox table '{Outbox}' was not found in the model.", outboxName);
                return DrainOutcome.Idle;
            }

            var dialect = connFactory.Dialect;
            await using var conn = connFactory.GetConnection();
            await conn.OpenAsync(cancellationToken);

            // The host clock stamps dispatched_at only. Claims use the database server's clock,
            // so a host whose clock is skewed neither steals a live claim nor strands a lapsed one.
            var clock = utcNow ?? (() => DateTime.UtcNow);
            var leaseSeconds = Math.Max(1, (int)Math.Ceiling((claimLease ?? ClaimLease).TotalSeconds));
            // This pass's claim token: rows this pass claimed carry it in claimed_by, so a
            // renewal or release touches only them, never another host's (or an older pass's).
            var token = OutboxLeaseColumns.Present(outbox) ? Guid.NewGuid().ToString("N") : null;

            var subscription = CdcSubscription.FromModel(model);
            var consumed = 0;
            var delivered = 0;
            var deadLettered = 0;
            var failedAttemptCounts = new List<int>();
            TimeSpan? longestRetryAfter = null;
            // The soonest a sink that held events back without trying them (NotAttempted) is due.
            TimeSpan? soonestDeferral = null;
            // Keys this pass may not deliver past: a failed head row, a held event, or a row
            // another host holds (claimed, or being claimed right now). Their later rows stay
            // pending (same-key order), and when the batch came back full the pass reads on past
            // them, so a stuck key with a batch or more of queued rows does not stall the rest.
            var blocked = new HashSet<(string Aggregate, string Subject)>();
            object? afterId = null;
            var scanned = 0;
            while (true)
            {
                // Phase 1: read the next window of undelivered rows and decide, in id order, which
                // this pass delivers. With claim columns this runs in one short transaction that
                // locks the window's free rows, skipping rows another host is locking, and stamps
                // the chosen rows with this pass's claim; the lock is released at commit.
                List<Dictionary<string, object?>> rows;
                var claimed = new List<(Dictionary<string, object?> Row, (string Aggregate, string Subject) Key)>();
                DbTransaction? transaction = token is null
                    ? null
                    : await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                try
                {
                    rows = await ReadEligibleAsync(conn, transaction, dialect, outbox, batchSize, afterId, cancellationToken);
                    if (rows.Count == 0)
                    {
                        if (transaction is not null)
                            await transaction.CommitAsync(cancellationToken);
                        break;
                    }
                    afterId = rows[^1][MetadataKeys.Cdc.ColId];
                    scanned += rows.Count;

                    // The rows this pass may take: with claim columns, those it locked whose claim
                    // is free or expired; without them (one dispatcher per outbox), every row.
                    var free = token is null
                        ? null
                        : await LockFreeRowsAsync(conn, transaction!, dialect, outbox,
                            rows[0][MetadataKeys.Cdc.ColId], afterId, cancellationToken);

                    foreach (var row in rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var mine = free is null || free.Contains(IdKey(row[MetadataKeys.Cdc.ColId]));
                        var held = IsHeld(row);

                        // Route through the model-level subscription BEFORE delivery. A host that
                        // declares no subscription-* key gets Unrestricted (Active=false): every
                        // row passes. When Active, a row the subscription does not deliver
                        // (aggregate off the allow-list, or wrong/absent tenant) is routed to
                        // NOBODY: it is stamped dispatched_at so it is CONSUMED and never
                        // recirculates. It blocks no key. A held row is not consumed while held:
                        // release decides its fate. Redaction happens per row at delivery.
                        if (subscription.Active && !held)
                        {
                            var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture) ?? "";
                            var rowTenant = Convert.ToString(row[MetadataKeys.Cdc.ColTenant], CultureInfo.InvariantCulture);
                            if (!subscription.Delivers(aggregate, rowTenant))
                            {
                                if (mine)
                                {
                                    await StampDispatchedAsync(conn, transaction, dialect, outbox, token is not null, clock(),
                                        row[MetadataKeys.Cdc.ColId], cancellationToken);
                                    consumed++;
                                }
                                continue;
                            }
                        }

                        var key = KeyOf(model, row);
                        if (blocked.Contains(key))
                            continue;
                        // A held event keeps its key, as a failed one does: the key's later events
                        // wait until the hold is released (then this row goes first) or discarded.
                        // A row another host holds keeps its key the same way, so this host never
                        // delivers a later event of a key whose earlier one is still in flight.
                        if (held || !mine)
                        {
                            blocked.Add(key);
                            continue;
                        }
                        claimed.Add((row, key));
                    }

                    if (transaction is not null)
                    {
                        if (claimed.Count > 0)
                            await ClaimAsync(conn, transaction, dialect, outbox, claimed.Select(c => c.Row[MetadataKeys.Cdc.ColId]).ToList(),
                                token!, leaseSeconds, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                    }
                }
                catch
                {
                    if (transaction is not null)
                        await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }
                finally
                {
                    if (transaction is not null)
                        await transaction.DisposeAsync();
                }

                // Phase 2: deliver each key's claimed rows in id order. Rows arrive in id order and
                // GroupBy keeps that order within a group. Up to maxConcurrency keys are delivered at
                // once; each key's own rows always go one at a time, so per-key order holds. The
                // sink calls overlap; every database write goes through onConn, one at a time on
                // this pass's connection.
                async Task DeliverKeyAsync(IGrouping<(string Aggregate, string Subject), (Dictionary<string, object?> Row, (string Aggregate, string Subject) Key)> group)
                {
                    var keyRows = group.Select(c => c.Row).ToList();
                    for (var index = 0; index < keyRows.Count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = keyRows[index];
                        var id = row[MetadataKeys.Cdc.ColId];

                        // Renew this row's claim just before delivering it. A claim that expired
                        // while earlier rows were delivered may have been taken by another host:
                        // then this key stops here, and the new owner delivers it in order.
                        if (token is not null
                            && !await OnConnFor(() => RenewClaimAsync(conn, dialect, outbox, id, token, leaseSeconds, cancellationToken)))
                        {
                            lock (sync) blocked.Add(group.Key);
                            await OnConn(() => ReleaseClaimsAsync(conn, dialect, outbox, keyRows.Skip(index + 1), token, cancellationToken));
                            break;
                        }

                        var currentAttempts = ToInt(row[MetadataKeys.Cdc.ColAttempts]);
                        // Whether a transient failure now would spend the row's budget: the sink is
                        // told, so an outcome step runs on the last try.
                        var lastAttempt = budget.IsExhausted(currentAttempts + 1, CreatedAt(row), clock());
                        EventDelivery delivery;
                        try
                        {
                            var subject = ComputeSubject(model, row);
                            // Strip redacted columns from the payload BEFORE the envelope is
                            // built, so redaction happens in routing and never reaches the sink.
                            // Redact preserves key columns, so the subject computed above stays
                            // correct; the outbox 'tenant' column is not a payload column and is
                            // untouched (the CloudEvents tenant extension still emits).
                            if (subscription.Active)
                                RedactPayload(model, subscription, row);
                            var envelope = CloudEventEnvelope.Build(row, subject);
                            // The CloudEvents id is the at-least-once delivery idempotency key.
                            var idempotencyKey = envelope[MetadataKeys.Cdc.ColId]!.ToString();
                            delivery = sink is IOutcomeEventSink outcomeSink
                                ? await outcomeSink.DeliverAsync(envelope, idempotencyKey,
                                    new EventDeliveryContext(model, connFactory, currentAttempts + 1,
                                        maxAttempts > 0 ? maxAttempts : int.MaxValue) { IsLastAttempt = lastAttempt }, cancellationToken)
                                : new EventDelivery(await sink.DeliverAsync(envelope, idempotencyKey, cancellationToken));
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Never leak payload/exception detail onto a wire; log server-side only.
                            logger?.LogError(ex, "CDC event delivery failed for outbox row id {Id}; will retry.", id);
                            delivery = new EventDelivery(EventDeliveryResult.TransientFailure);
                        }
                        var result = delivery.Result;

                        // The sink did not try this event (its endpoint is backing off or paused as a
                        // whole): the row keeps its attempts and its key waits for the sink.
                        if (result == EventDeliveryResult.TransientFailure && delivery.NotAttempted)
                        {
                            var wait = delivery.RetryAfter ?? BaseBackoff;
                            lock (sync)
                            {
                                if (soonestDeferral is null || wait < soonestDeferral)
                                    soonestDeferral = wait;
                                blocked.Add(group.Key);
                            }
                            if (token is not null)
                                await OnConn(() => ReleaseClaimsAsync(conn, dialect, outbox, keyRows.Skip(index), token, cancellationToken));
                            break;
                        }

                        if (delivery.RetryAfter is { } retryAfter && result == EventDeliveryResult.TransientFailure)
                        {
                            lock (sync)
                            {
                                if (longestRetryAfter is null || retryAfter > longestRetryAfter)
                                    longestRetryAfter = retryAfter;
                            }
                        }

                        // An outcome to apply (an HTTP response a SQL function records) commits with
                        // the row's stamp, once the outcome is final. A failing step rolls both back
                        // and the row is retried as a transient failure.
                        var final = result != EventDeliveryResult.TransientFailure || lastAttempt;
                        if (delivery.Complete is not null && final)
                        {
                            var completed = await OnConnFor(() => CompleteAsync(conn, dialect, outbox, token is not null, clock(), id,
                                delivery.Complete, dead: result == EventDeliveryResult.TransientFailure, logger, cancellationToken));
                            if (completed && result != EventDeliveryResult.TransientFailure)
                            {
                                if (result == EventDeliveryResult.Delivered)
                                    Interlocked.Increment(ref delivered);
                                else
                                    Interlocked.Increment(ref consumed);
                                continue;
                            }
                            if (completed)
                            {
                                // Dead-lettered on its last transient attempt, outcome applied.
                                logger?.LogWarning(
                                    "CDC event dead-lettered after {Attempts} attempts: aggregate={Aggregate} op={Op} id={Id}.",
                                    currentAttempts + 1, row[MetadataKeys.Cdc.ColAggregate], row[MetadataKeys.Cdc.ColOp], id);
                                lock (sync)
                                {
                                    failedAttemptCounts.Add(currentAttempts + 1);
                                    blocked.Add(group.Key);
                                }
                                if (token is not null)
                                    await OnConn(() => ReleaseClaimsAsync(conn, dialect, outbox, keyRows.Skip(index + 1), token, cancellationToken));
                                break;
                            }
                            // The step failed: fall through to the transient path below.
                            result = EventDeliveryResult.TransientFailure;
                        }
                        else
                        {
                            if (result == EventDeliveryResult.Delivered)
                            {
                                await OnConn(() => StampDispatchedAsync(conn, null, dialect, outbox, token is not null, clock(), id, cancellationToken));
                                Interlocked.Increment(ref delivered);
                                continue; // Same key may have a later row; deliver it next, still in id order.
                            }

                            if (result == EventDeliveryResult.PermanentFailure)
                            {
                                // The downstream refused this event for good: dead-letter it now rather
                                // than spending the attempt budget and backing the whole loop off. The
                                // dead row no longer holds its key, so the key's next row goes next.
                                await OnConn(() => MarkDeadAsync(conn, dialect, outbox, token is not null, id, cancellationToken));
                                Interlocked.Increment(ref deadLettered);
                                logger?.LogWarning(
                                    "CDC event dead-lettered: the sink refused it permanently: aggregate={Aggregate} op={Op} id={Id}.",
                                    row[MetadataKeys.Cdc.ColAggregate],
                                    row[MetadataKeys.Cdc.ColOp],
                                    id);
                                continue;
                            }

                        }

                        // Transient failure: bump attempts, leave dispatched_at null. Dead-letter
                        // once the budget is exhausted; either way STOP this key (so same-key order
                        // holds) and give back its later claimed rows, but let the pass keep
                        // draining OTHER keys.
                        var newAttempts = currentAttempts + 1;
                        if (lastAttempt)
                        {
                            await OnConn(() => MarkDeadAsync(conn, dialect, outbox, token is not null, id, cancellationToken));
                            // aggregate + op + attempts ONLY — never the payload, never a secret.
                            logger?.LogWarning(
                                "CDC event dead-lettered after {Attempts} attempts: aggregate={Aggregate} op={Op} id={Id}.",
                                newAttempts,
                                row[MetadataKeys.Cdc.ColAggregate],
                                row[MetadataKeys.Cdc.ColOp],
                                id);
                        }
                        else
                        {
                            await OnConn(() => IncrementAttemptsAsync(conn, dialect, outbox, token is not null, id, cancellationToken));
                        }

                        lock (sync)
                        {
                            failedAttemptCounts.Add(newAttempts);
                            blocked.Add(group.Key);
                        }
                        if (token is not null)
                            await OnConn(() => ReleaseClaimsAsync(conn, dialect, outbox, keyRows.Skip(index + 1), token, cancellationToken));
                        break; // Head-of-line for THIS key only; other keys continue.
                    }
                }

                var groups = claimed.GroupBy(c => c.Key).ToList();
                if (maxConcurrency <= 1 || groups.Count <= 1)
                {
                    foreach (var group in groups)
                        await DeliverKeyAsync(group);
                }
                else
                {
                    await Parallel.ForEachAsync(groups,
                        new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
                        async (group, _) => await DeliverKeyAsync(group));
                }


                // A short page means the queue is read to its end. Otherwise read on only while a
                // blocked key is what kept this page from draining, and never past MaxScanPages
                // pages, so a pass stays bounded.
                if (rows.Count < batchSize || blocked.Count == 0 || scanned >= batchSize * MaxScanPages)
                    break;
            }

            // Feed the SOONEST-eligible failing key into the backoff so the loop retries as
            // soon as the least-delayed key is due; null when the pass had no failures.
            var failedAttempts = failedAttemptCounts.Count == 0 ? (int?)null : failedAttemptCounts.Min();
            return new DrainOutcome(delivered, failedAttempts, consumed, deadLettered, longestRetryAfter, soonestDeferral);
        }

        // The (aggregate, subject) grouping key. The __outbox table is SHARED across all tracked
        // source tables, so the subject (PK) alone is not unique: two aggregates that share a PK
        // value (widgets/1 and orders/1 both subject "1") must not collapse into one key. The
        // tuple compares component-wise (ordinal), so there is no "a"+"b" == "ab" ambiguity. A row
        // whose subject cannot be computed gets a unique key (its row id under a reserved
        // sentinel aggregate a real table name never is), so it fails on its own without blocking
        // any real key; delivery re-throws the same error and converts it to a transient failure.
        private static (string Aggregate, string Subject) KeyOf(IDbModel model, IReadOnlyDictionary<string, object?> row)
        {
            try
            {
                var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture) ?? "";
                return (aggregate, ComputeSubject(model, row));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ("\0unparseable", Convert.ToString(row[MetadataKeys.Cdc.ColId], CultureInfo.InvariantCulture) ?? "");
            }
        }

        // Row ids compare across reads by their invariant text: a provider may return the same id
        // as int in one read and long in another.
        private static string IdKey(object? id) => Convert.ToString(id, CultureInfo.InvariantCulture) ?? "";

        // Locks the window's undelivered rows (ids firstId..lastId) that no other transaction is
        // locking, and returns those whose claim is free or expired. A row another host is
        // claiming right now is skipped (SKIP LOCKED / READPAST), and a row whose claim is live
        // is left alone: both are missing from the result, so phase 1 blocks their keys. The claim
        // is tested here, under the lock, not from the window read, so a claim another host
        // committed between the two reads is seen; and it is tested against the database
        // server's clock, the same clock every host stamps claims with.
        private static async Task<HashSet<string>> LockFreeRowsAsync(
            DbConnection conn, DbTransaction transaction, ISqlDialect dialect, IDbTable outbox,
            object? firstId, object? lastId, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var id = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId);
            var until = dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedUntil);
            var sql =
                $"SELECT {id} " +
                $"FROM {tableRef}{dialect.SkipLockedTableHint} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} IS NULL " +
                $"AND {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDead)} = @dead " +
                $"AND {id} >= @firstId AND {id} <= @lastId " +
                $"AND ({until} IS NULL OR {until} <= {dialect.UtcNowSql}){dialect.SkipLockedClause};";
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            AddParameter(cmd, "@dead", false);
            AddParameter(cmd, "@firstId", firstId);
            AddParameter(cmd, "@lastId", lastId);

            var free = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                free.Add(IdKey(reader.GetValue(0)));
            return free;
        }

        private static async Task ClaimAsync(
            DbConnection conn, DbTransaction transaction, ISqlDialect dialect, IDbTable outbox,
            IReadOnlyList<object?> ids, string token, int leaseSeconds, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var values = new Dictionary<string, object?> { ["claimedBy"] = token };
            var names = new List<string>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                values[$"id{i}"] = ids[i];
                names.Add($"@id{i}");
            }
            // The rows named here are the ones LockFreeRowsAsync locked in this transaction, so the
            // skip-locked hint never skips one of them. It matters when the engine scans rather
            // than seeks: SQL Server's UPDATE then reads every row of the outbox and, without
            // READPAST, waited on a row another host's claim had locked while this transaction
            // held its own window's locks; that host did the same and one pass died as the
            // deadlock victim (1205). PostgreSQL and MySQL (read committed) never lock or wait on
            // a row the WHERE does not match, and their hint is empty.
            var sql =
                $"UPDATE {tableRef}{dialect.SkipLockedTableHint} SET {dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedBy)} = @claimedBy, " +
                $"{dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedUntil)} = {dialect.UtcNowPlusSecondsSql(leaseSeconds)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} IN ({string.Join(", ", names)});";
            await MutationCommandExecutor.ExecuteNonQuery(conn, transaction, sql, values, cancellationToken: ct);
        }

        // Extends this pass's claim on one row; false when the row is no longer this pass's
        // (its claim expired and another host took it, or it was delivered meanwhile).
        private static async Task<bool> RenewClaimAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, object? id, string token, int leaseSeconds, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedUntil)} = {dialect.UtcNowPlusSecondsSql(leaseSeconds)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id " +
                $"AND {dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedBy)} = @claimedBy " +
                $"AND {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} IS NULL;";
            var affected = await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, new Dictionary<string, object?>
            {
                ["id"] = id,
                ["claimedBy"] = token,
            }, cancellationToken: ct);
            return affected == 1;
        }

        // Gives back this pass's claims on rows it will not deliver (a key that stopped), so
        // another host or the next pass can take them without waiting for the lease to expire.
        private static async Task ReleaseClaimsAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox,
            IEnumerable<Dictionary<string, object?>> rows, string token, CancellationToken ct)
        {
            var ids = rows.Select(r => r[MetadataKeys.Cdc.ColId]).ToList();
            if (ids.Count == 0)
                return;
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var values = new Dictionary<string, object?> { ["claimedBy"] = token };
            var names = new List<string>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                values[$"id{i}"] = ids[i];
                names.Add($"@id{i}");
            }
            var sql =
                $"UPDATE {tableRef} SET {ClearClaimSql(dialect)} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} IN ({string.Join(", ", names)}) " +
                $"AND {dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedBy)} = @claimedBy;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, values, cancellationToken: ct);
        }

        private static string ClearClaimSql(ISqlDialect dialect)
            => $"{dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedBy)} = NULL, " +
               $"{dialect.EscapeIdentifier(OutboxLeaseColumns.ClaimedUntil)} = NULL";

        private static void AddParameter(DbCommand cmd, string name, object? value)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(parameter);
        }

        /// <summary>
        /// Bounded, jittered exponential backoff as a pure function of the attempt count.
        /// Equal-jitter: the delay is uniform in <c>[capped/2, capped]</c> where
        /// <c>capped = min(maxDelay, baseDelay·2^(attempts-1))</c> — so it grows
        /// exponentially, is capped, is randomised to avoid thundering herds, and always
        /// keeps a floor (never a tight retry). <paramref name="jitter"/> is injected in
        /// [0,1) so the result is deterministic under test.
        /// </summary>
        internal static TimeSpan ComputeBackoff(int attempts, double jitter, TimeSpan baseDelay, TimeSpan maxDelay)
        {
            if (attempts < 1) attempts = 1;
            // Cap the exponent well below double-overflow; 2^30·1s already dwarfs any sane max.
            var exponent = Math.Min(attempts - 1, 30);
            var scaledMs = baseDelay.TotalMilliseconds * Math.Pow(2, exponent);
            var cappedMs = Math.Min(scaledMs, maxDelay.TotalMilliseconds);
            var half = cappedMs / 2.0;
            var withJitterMs = half + Math.Clamp(jitter, 0.0, 1.0) * half;
            return TimeSpan.FromMilliseconds(withJitterMs);
        }

        private static async Task<List<Dictionary<string, object?>>> ReadEligibleAsync(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable outbox, int batchSize, object? afterId, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var hasState = HasStateColumn(outbox);
            var columns = hasState
                ? MetadataKeys.Cdc.OutboxColumns.Append(DeferredOutboxColumns.State)
                : MetadataKeys.Cdc.OutboxColumns;
            var columnList = string.Join(",", columns.Select(dialect.EscapeIdentifier));
            var pagination = dialect.Pagination(
                new[] { dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId) }, offset: 0, limit: batchSize);
            // Held rows (pending_hold) are read too: they are not dispatched, but they hold their
            // key, so a later event for the same row cannot overtake a held one. Suppressed
            // (discarded) rows are neither delivered nor block anything.
            var stateColumn = dialect.EscapeIdentifier(DeferredOutboxColumns.State);
            var sql =
                $"SELECT {columnList} FROM {tableRef} " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} IS NULL " +
                $"AND {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDead)} = @dead " +
                (afterId is null ? string.Empty : $"AND {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} > @afterId ") +
                (hasState
                    ? $"AND ({stateColumn} IS NULL OR {stateColumn} = '{DeferredOutboxColumns.Pending}' OR {stateColumn} = '{DeferredOutboxColumns.PendingHold}') "
                    : string.Empty) + pagination + ";";

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            var deadParam = cmd.CreateParameter();
            deadParam.ParameterName = "@dead";
            deadParam.Value = false;
            cmd.Parameters.Add(deadParam);
            if (afterId is not null)
            {
                var afterParam = cmd.CreateParameter();
                afterParam.ParameterName = "@afterId";
                afterParam.Value = afterId;
                cmd.Parameters.Add(afterParam);
            }

            var rows = new List<Dictionary<string, object?>>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = await reader.IsDBNullAsync(i, ct) ? null : BifrostQL.Core.Resolvers.DbCell.Read(reader, i);
                NormalizeCreatedAt(row);
                rows.Add(row);
            }
            return rows;
        }

        private static async Task StampDispatchedAsync(
            DbConnection conn, DbTransaction? transaction, ISqlDialect dialect, IDbTable outbox, bool clearClaim, DateTime dispatchedAt, object? id, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} = @dispatchedAt" +
                (clearClaim ? $", {ClearClaimSql(dialect)} " : " ") +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, transaction, sql, new Dictionary<string, object?>
            {
                ["dispatchedAt"] = dispatchedAt,
                ["id"] = id,
            }, cancellationToken: ct);
        }

        private static async Task IncrementAttemptsAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, bool clearClaim, object? id, CancellationToken ct)
        {
            var attemptsCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColAttempts);
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            // The claim is given back with the failure, so the retry is any host's to take.
            var sql =
                $"UPDATE {tableRef} SET {attemptsCol} = {attemptsCol} + 1" +
                (clearClaim ? $", {ClearClaimSql(dialect)} " : " ") +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, new Dictionary<string, object?>
            {
                ["id"] = id,
            }, cancellationToken: ct);
        }

        // Runs a sink's outcome step and the row's stamp in one transaction: dispatched_at for a
        // final outcome, or the dead flag for a last transient attempt. True when both committed;
        // false when the step threw (rolled back, logged by type only: its message can quote the
        // response or the payload), and the caller retries the row as a transient failure.
        private static async Task<bool> CompleteAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, bool clearClaim, DateTime dispatchedAt, object? id,
            Func<DbConnection, DbTransaction, CancellationToken, Task> complete, bool dead, ILogger? logger,
            CancellationToken ct)
        {
            await using var transaction = await conn.BeginTransactionAsync(ct);
            try
            {
                await complete(conn, transaction, ct);
                if (dead)
                    await MarkDeadAsync(conn, dialect, outbox, clearClaim, id, ct, transaction);
                else
                    await StampDispatchedAsync(conn, transaction, dialect, outbox, clearClaim, dispatchedAt, id, ct);
                await transaction.CommitAsync(ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger?.LogError(
                    "CDC event outcome could not be applied for outbox row id {Id} ({Error}); the row is retried.",
                    id, ex.GetType().Name);
                return false;
            }
        }

        // Dead-letter: increment the attempt counter AND raise the dead flag in one write, so
        // the eligible read excludes the row from every future pass. The row is left in place
        // (never deleted) for operator inspection.
        private static async Task MarkDeadAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, bool clearClaim, object? id, CancellationToken ct,
            DbTransaction? transaction = null)
        {
            var attemptsCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColAttempts);
            var deadCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDead);
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {attemptsCol} = {attemptsCol} + 1, {deadCol} = @dead" +
                (clearClaim ? $", {ClearClaimSql(dialect)} " : " ") +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, transaction, sql, new Dictionary<string, object?>
            {
                ["dead"] = true,
                ["id"] = id,
            }, cancellationToken: ct);
        }

        /// <summary>
        /// Computes the CloudEvents <c>subject</c> — the row's primary key — from the payload
        /// column, honouring composite keys (all key columns joined, never just the first). An
        /// application event (an aggregate that names no table) uses the outbox row id.
        /// </summary>
        private static string ComputeSubject(IDbModel model, IReadOnlyDictionary<string, object?> row)
        {
            var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(aggregate))
                throw new InvalidOperationException("Outbox row has a blank 'aggregate' column.");

            var table = ModelTableReference.Find(model, aggregate);
            if (table is null)
            {
                // An application event: a row written straight into the outbox (by SQL, a
                // trigger, a scheduled job) whose aggregate names no table, such as
                // 'email.invitation'. It has no primary key to order by, so each event is its own
                // key and its subject is the outbox row id.
                return Convert.ToString(row[MetadataKeys.Cdc.ColId], CultureInfo.InvariantCulture)
                    ?? throw new InvalidOperationException("Outbox row has no 'id'.");
            }

            var keyColumns = table.KeyColumns.Select(k => k.ColumnName).ToList();
            if (keyColumns.Count == 0)
                throw new InvalidOperationException(
                    $"Aggregate table '{aggregate}' has no primary key; cannot compute event subject.");

            var payloadText = Convert.ToString(row[MetadataKeys.Cdc.ColPayload], CultureInfo.InvariantCulture);
            var payload = JsonNode.Parse(payloadText ?? "null") as JsonObject
                ?? throw new InvalidOperationException($"Outbox payload for '{aggregate}' is not a JSON object.");

            var parts = new List<string>(keyColumns.Count);
            foreach (var column in keyColumns)
            {
                if (!payload.TryGetPropertyValue(column, out var value) || value is null)
                    throw new InvalidOperationException(
                        $"Outbox payload for '{aggregate}' is missing key column '{column}'.");
                parts.Add(value.ToString());
            }
            return string.Join(":", parts);
        }

        // Applies the subscription's payload redaction in place: parses the row's payload
        // JSON, strips the redacted (non-key) columns, and writes the redacted JSON string
        // back onto the row so the envelope built from it carries no redacted column. The
        // key columns are the same source ComputeSubject reads, so the subject is preserved.
        // A blank/unknown aggregate or a non-object payload is left untouched — the delivery
        // loop's ComputeSubject/envelope build re-detects and reports it as a real failure.
        private static void RedactPayload(IDbModel model, CdcSubscription subscription, IDictionary<string, object?> row)
        {
            var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(aggregate))
                return;

            var table = ModelTableReference.Find(model, aggregate);
            if (table is null)
                return;

            var keyColumns = table.KeyColumns.Select(k => k.ColumnName);
            var payloadText = Convert.ToString(row[MetadataKeys.Cdc.ColPayload], CultureInfo.InvariantCulture);
            if (JsonNode.Parse(payloadText ?? "null") is not JsonObject payload)
                return;

            subscription.Redact(payload, keyColumns);
            row[MetadataKeys.Cdc.ColPayload] = payload.ToJsonString();
        }

        // The outbox created_at reads back as a provider-native DateTime on SQL Server but as
        // an ISO-8601 TEXT string on SQLite. CloudEventEnvelope.Build requires a DateTime, so
        // normalise a string here (as UTC — the writer stored UtcNow).
        private static void NormalizeCreatedAt(IDictionary<string, object?> row)
        {
            if (row.TryGetValue(MetadataKeys.Cdc.ColCreatedAt, out var value) && value is string text
                && DateTime.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                row[MetadataKeys.Cdc.ColCreatedAt] = parsed;
            }
        }

        private static bool HasStateColumn(IDbTable outbox)
            => outbox.Columns.Any(c => string.Equals(c.ColumnName, DeferredOutboxColumns.State, StringComparison.OrdinalIgnoreCase));

        // A deferred change set's event parked until the set is released.
        private static bool IsHeld(IReadOnlyDictionary<string, object?> row)
            => row.TryGetValue(DeferredOutboxColumns.State, out var state)
               && string.Equals(Convert.ToString(state, CultureInfo.InvariantCulture), DeferredOutboxColumns.PendingHold, StringComparison.Ordinal);

        // The row's created_at as a DateTime (NormalizeCreatedAt has parsed SQLite's text), or null.
        private static DateTime? CreatedAt(IReadOnlyDictionary<string, object?> row)
            => row.TryGetValue(MetadataKeys.Cdc.ColCreatedAt, out var value) ? value switch
            {
                DateTime d => d,
                DateTimeOffset o => o.UtcDateTime,
                _ => null,
            } : null;

        private static int ToInt(object? value)
            => value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The result of one <see cref="OutboxDispatcher.DrainOnceAsync"/> pass. <see cref="Delivered"/>
    /// counts rows delivered to the sink; <see cref="Consumed"/> counts rows the subscription
    /// routed to nobody (stamped without delivery); <see cref="DeadLettered"/> counts rows the sink
    /// refused permanently (dead-lettered at once); <see cref="FailedAttempts"/> is the post-increment attempt count of
    /// the row that hit a transient failure (null when the pass had none), which the loop feeds
    /// into <see cref="OutboxDispatcher.ComputeBackoff"/>. <see cref="Deferred"/> is the soonest a
    /// sink that held events back without trying them is due again (null when none did).
    /// </summary>
    internal readonly record struct DrainOutcome(
        int Delivered, int? FailedAttempts, int Consumed = 0, int DeadLettered = 0, TimeSpan? RetryAfter = null,
        TimeSpan? Deferred = null)
    {
        public static readonly DrainOutcome Idle = new(0, null);
    }
}
