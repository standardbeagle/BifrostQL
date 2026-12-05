using System;
using System.Collections.Generic;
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
        // Exponential-backoff floor/ceiling applied after a transient sink failure.
        private static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
        // Rows read per pass: bounds memory and keeps a stuck row from starving shutdown.
        private const int BatchSize = 100;
        // Pages one pass reads at most when keys that failed this pass fill whole batches: the
        // pass reads past their pending rows to reach the keys behind them, up to this bound.
        internal const int MaxScanPages = 10;
        // Default delivery-attempt budget before a row is dead-lettered. This is a
        // delivery-POLICY knob (like the backoff constants above), not a per-table schema
        // concern, so it lives here as a dispatcher option rather than a metadata key.
        internal const int DefaultMaxAttempts = 5;

        private readonly PathCache<Inputs> _pathCache;
        private readonly IEventSink? _sink;
        private readonly Func<double> _jitter;
        private readonly ILogger? _logger;
        private readonly int _maxAttempts;
        // True while the endpoint model keeps failing to load, so a failure is logged once per
        // streak rather than every pass.
        private bool _modelLoadFailing;

        /// <summary>The wait between passes when there is nothing to drain (tests shorten it).</summary>
        internal TimeSpan PollInterval { get; init; } = DefaultPollInterval;

        /// <param name="pathCache">The endpoint cache the GraphQL middleware populates; its
        /// first value carries the resolved <c>model</c> and <c>connFactory</c>.</param>
        /// <param name="sink">The delivery target. Null when no sink is registered — the
        /// dispatcher then idles rather than busy-looping over undeliverable rows.</param>
        /// <param name="jitter">Injected randomness in [0,1) for deterministic backoff under
        /// test; defaults to <see cref="Random.Shared"/>.</param>
        /// <param name="maxAttempts">The delivery-attempt budget: once a row has failed this
        /// many times it is dead-lettered (never re-dispatched, never deleted). Defaults to
        /// <see cref="DefaultMaxAttempts"/>.</param>
        public OutboxDispatcher(
            PathCache<Inputs> pathCache,
            IEventSink? sink = null,
            Func<double>? jitter = null,
            ILogger? logger = null,
            int maxAttempts = DefaultMaxAttempts)
        {
            _pathCache = pathCache ?? throw new ArgumentNullException(nameof(pathCache));
            _sink = sink;
            _jitter = jitter ?? Random.Shared.NextDouble;
            _logger = logger;
            _maxAttempts = maxAttempts < 1 ? DefaultMaxAttempts : maxAttempts;
        }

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
                try
                {
                    var (model, connFactory) = await ResolveAsync();
                    if (model is not null && connFactory is not null)
                    {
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
                            var outcome = await DrainOnceAsync(model, connFactory, _sink, _logger, BatchSize, _maxAttempts, cancellationToken);
                            delay = NextDelay(outcome, BatchSize, _jitter);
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
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>
        /// The wait before the next drain pass. A failed delivery backs off; a pass that
        /// delivered a full batch with no failure runs again at once, because more rows are
        /// almost certainly queued (sleeping the poll interval there caps drain at
        /// <c>batchSize</c> per interval while the backlog grows); anything else means the
        /// queue is drained, so the loop polls.
        /// </summary>
        internal static TimeSpan NextDelay(DrainOutcome outcome, int batchSize, Func<double> jitter)
        {
            if (outcome.FailedAttempts is int attempts)
                return ComputeBackoff(attempts, jitter(), BaseBackoff, MaxBackoff);
            // Rows the subscription routed to nobody were stamped too: they used up batch
            // slots, so a batch full of them still means more rows are queued.
            // Rows dead-lettered on a permanent refusal likewise used up slots.
            return outcome.Delivered + outcome.Consumed + outcome.DeadLettered >= batchSize
                ? TimeSpan.Zero
                : DefaultPollInterval;
        }

        private bool _warnedMultiEndpoint;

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
        /// <para><b>Held events.</b> A deferred change set's parked event (state
        /// <c>pending_hold</c>) is read but never delivered while held, and it holds its key the
        /// way a failed row does, so a later event for the same row cannot overtake it. Release
        /// (state <c>pending</c>) delivers the key's events in id order; a discarded hold
        /// (<c>suppressed</c>) is not read and blocks nothing.</para>
        ///
        /// <para><b>Dead-letter.</b> Once a row's attempt count reaches
        /// <paramref name="maxAttempts"/> after a transient failure, its
        /// <see cref="MetadataKeys.Cdc.ColDead"/> flag is set (and <c>attempts</c> incremented):
        /// it is never re-dispatched (the eligible read excludes dead rows) and never deleted —
        /// it stays operator-inspectable. A dead-letter is logged with aggregate + op + attempts
        /// only; the payload and any secret are never logged.</para>
        ///
        /// <para>A <see cref="EventDeliveryResult.PermanentFailure"/> dead-letters the row at once
        /// (attempts incremented, dead flag set) without feeding the backoff; the key's next row
        /// is tried in the same pass.</para>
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
            CancellationToken cancellationToken)
        {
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

            var subscription = CdcSubscription.FromModel(model);
            var consumed = 0;
            var delivered = 0;
            var deadLettered = 0;
            var failedAttemptCounts = new List<int>();
            // Keys whose head failed this pass. Their later rows stay pending (same-key order),
            // and when the batch came back full the pass reads on past them, so a stuck
            // key with a batch or more of queued rows does not stall every key behind it.
            var blocked = new HashSet<(string Aggregate, string Subject)>();
            object? afterId = null;
            var scanned = 0;
            while (true)
            {
                var rows = await ReadEligibleAsync(conn, dialect, outbox, batchSize, afterId, cancellationToken);
                var pageCount = rows.Count;
                if (pageCount == 0)
                    break;
                afterId = rows[^1][MetadataKeys.Cdc.ColId];
                scanned += pageCount;

                // Route through the model-level subscription BEFORE grouping/delivery. A host
                // that declares no subscription-* key gets Unrestricted (Active=false): every
                // row passes and nothing below changes. When Active, a row the subscription
                // does not deliver (aggregate off the allow-list, or wrong/absent tenant) is
                // routed to NOBODY — it is stamped dispatched_at so it is CONSUMED and never
                // recirculates on the next poll, then dropped from this pass. Redaction of the
                // delivered rows' payloads happens per-row in the delivery loop below.
                if (subscription.Active)
                {
                    var routable = new List<Dictionary<string, object?>>(rows.Count);
                    foreach (var row in rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture) ?? "";
                        var rowTenant = Convert.ToString(row[MetadataKeys.Cdc.ColTenant], CultureInfo.InvariantCulture);
                        // A held row is not consumed while held: release decides its fate.
                        if (!IsHeld(row) && !subscription.Delivers(aggregate, rowTenant))
                        {
                            await StampDispatchedAsync(conn, dialect, outbox, row[MetadataKeys.Cdc.ColId], cancellationToken);
                            consumed++;
                            continue;
                        }
                        routable.Add(row);
                    }
                    rows = routable;
                }

                // Group by aggregate + subject (composite PK honoured by ComputeSubject) so each
                // key drains independently. The __outbox table is SHARED across all tracked source
                // tables, so the subject (PK) alone is not unique: two aggregates that share a PK
                // value (widgets/1 and orders/1 both subject "1") would collapse into one bucket and
                // head-of-line-block each other. The key is the (aggregate, subject) value tuple —
                // distinct aggregates never share a bucket, and the tuple compares component-wise
                // (ordinal string equality) so there is no "a"+"b" == "ab" concat ambiguity between
                // the two parts. Rows arrive in id order; GroupBy preserves that within a group. A
                // row whose subject cannot be computed gets a unique key so it fails on its own
                // without blocking any real key.
                var keyed = new List<(Dictionary<string, object?> Row, (string Aggregate, string Subject) Key)>(rows.Count);
                foreach (var row in rows)
                {
                    (string Aggregate, string Subject) key;
                    try
                    {
                        var aggregate = Convert.ToString(row[MetadataKeys.Cdc.ColAggregate], CultureInfo.InvariantCulture) ?? "";
                        key = (aggregate, ComputeSubject(model, row));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Unparseable subject: unique key (row id) under a reserved sentinel aggregate
                        // (a real aggregate is a table name, never "\0"), so grouping never lumps two
                        // of these together and it cannot block a real key. Delivery below re-throws
                        // the same error and converts it to a transient failure.
                        key = ("\0unparseable", Convert.ToString(row[MetadataKeys.Cdc.ColId], CultureInfo.InvariantCulture) ?? "");
                    }
                    keyed.Add((row, key));
                }

                foreach (var group in keyed.GroupBy(k => k.Key))
                {
                    // A key that failed on an earlier page of this pass keeps its rows pending.
                    if (blocked.Contains(group.Key))
                        continue;
                    foreach (var (row, _) in group)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // A held event keeps its key, as a failed one does: the key's later
                        // events wait until the hold is released (then this row goes first)
                        // or discarded.
                        if (IsHeld(row))
                        {
                            blocked.Add(group.Key);
                            break;
                        }

                        var currentAttempts = ToInt(row[MetadataKeys.Cdc.ColAttempts]);
                        EventDeliveryResult result;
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
                            result = await sink.DeliverAsync(envelope, idempotencyKey, cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Never leak payload/exception detail onto a wire; log server-side only.
                            logger?.LogError(ex, "CDC event delivery failed for outbox row id {Id}; will retry.",
                                row[MetadataKeys.Cdc.ColId]);
                            result = EventDeliveryResult.TransientFailure;
                        }

                        if (result == EventDeliveryResult.Delivered)
                        {
                            await StampDispatchedAsync(conn, dialect, outbox, row[MetadataKeys.Cdc.ColId], cancellationToken);
                            delivered++;
                            continue; // Same key may have a later row; deliver it next, still in id order.
                        }

                        if (result == EventDeliveryResult.PermanentFailure)
                        {
                            // The downstream refused this event for good: dead-letter it now rather
                            // than spending the attempt budget and backing the whole loop off. The
                            // dead row no longer holds its key, so the key's next row goes next.
                            await MarkDeadAsync(conn, dialect, outbox, row[MetadataKeys.Cdc.ColId], cancellationToken);
                            deadLettered++;
                            logger?.LogWarning(
                                "CDC event dead-lettered: the sink refused it permanently: aggregate={Aggregate} op={Op} id={Id}.",
                                row[MetadataKeys.Cdc.ColAggregate],
                                row[MetadataKeys.Cdc.ColOp],
                                row[MetadataKeys.Cdc.ColId]);
                            continue;
                        }

                        // Transient failure: bump attempts, leave dispatched_at null. Dead-letter
                        // once the budget is exhausted; either way STOP this key (so same-key order
                        // holds) but let the outer loop keep draining OTHER keys.
                        var newAttempts = currentAttempts + 1;
                        if (newAttempts >= maxAttempts)
                        {
                            await MarkDeadAsync(conn, dialect, outbox, row[MetadataKeys.Cdc.ColId], cancellationToken);
                            // aggregate + op + attempts ONLY — never the payload, never a secret.
                            logger?.LogWarning(
                                "CDC event dead-lettered after {Attempts} attempts: aggregate={Aggregate} op={Op} id={Id}.",
                                newAttempts,
                                row[MetadataKeys.Cdc.ColAggregate],
                                row[MetadataKeys.Cdc.ColOp],
                                row[MetadataKeys.Cdc.ColId]);
                        }
                        else
                        {
                            await IncrementAttemptsAsync(conn, dialect, outbox, row[MetadataKeys.Cdc.ColId], cancellationToken);
                        }

                        failedAttemptCounts.Add(newAttempts);
                        blocked.Add(group.Key);
                        break; // Head-of-line for THIS key only; other keys continue.
                    }
                }

                // A short page means the queue is read to its end. Otherwise read on only while a
                // blocked key is what kept this page from draining, and never past MaxScanPages
                // pages, so a pass stays bounded.
                if (pageCount < batchSize || blocked.Count == 0 || scanned >= batchSize * MaxScanPages)
                    break;
            }

            // Feed the SOONEST-eligible failing key into the backoff so the loop retries as
            // soon as the least-delayed key is due; null when the pass had no failures.
            var failedAttempts = failedAttemptCounts.Count == 0 ? (int?)null : failedAttemptCounts.Min();
            return new DrainOutcome(delivered, failedAttempts, consumed, deadLettered);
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
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, int batchSize, object? afterId, CancellationToken ct)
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
                    row[reader.GetName(i)] = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
                NormalizeCreatedAt(row);
                rows.Add(row);
            }
            return rows;
        }

        private static async Task StampDispatchedAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, object? id, CancellationToken ct)
        {
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDispatchedAt)} = @dispatchedAt " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, new Dictionary<string, object?>
            {
                ["dispatchedAt"] = DateTime.UtcNow,
                ["id"] = id,
            }, cancellationToken: ct);
        }

        private static async Task IncrementAttemptsAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, object? id, CancellationToken ct)
        {
            var attemptsCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColAttempts);
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {attemptsCol} = {attemptsCol} + 1 " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, new Dictionary<string, object?>
            {
                ["id"] = id,
            }, cancellationToken: ct);
        }

        // Dead-letter: increment the attempt counter AND raise the dead flag in one write, so
        // the eligible read excludes the row from every future pass. The row is left in place
        // (never deleted) for operator inspection.
        private static async Task MarkDeadAsync(
            DbConnection conn, ISqlDialect dialect, IDbTable outbox, object? id, CancellationToken ct)
        {
            var attemptsCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColAttempts);
            var deadCol = dialect.EscapeIdentifier(MetadataKeys.Cdc.ColDead);
            var tableRef = dialect.TableReference(outbox.TableSchema, outbox.DbName);
            var sql =
                $"UPDATE {tableRef} SET {attemptsCol} = {attemptsCol} + 1, {deadCol} = @dead " +
                $"WHERE {dialect.EscapeIdentifier(MetadataKeys.Cdc.ColId)} = @id;";
            await MutationCommandExecutor.ExecuteNonQuery(conn, null, sql, new Dictionary<string, object?>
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

        private static int ToInt(object? value)
            => value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The result of one <see cref="OutboxDispatcher.DrainOnceAsync"/> pass. <see cref="Delivered"/>
    /// counts rows delivered to the sink; <see cref="Consumed"/> counts rows the subscription
    /// routed to nobody (stamped without delivery); <see cref="DeadLettered"/> counts rows the sink
    /// refused permanently (dead-lettered at once); <see cref="FailedAttempts"/> is the post-increment attempt count of
    /// the row that hit a transient failure (null when the pass had none), which the loop feeds
    /// into <see cref="OutboxDispatcher.ComputeBackoff"/>.
    /// </summary>
    internal readonly record struct DrainOutcome(int Delivered, int? FailedAttempts, int Consumed = 0, int DeadLettered = 0)
    {
        public static readonly DrainOutcome Idle = new(0, null);
    }
}
