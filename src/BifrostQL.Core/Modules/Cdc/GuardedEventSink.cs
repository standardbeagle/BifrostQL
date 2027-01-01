using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Backs a sink off as a whole when its endpoint, not an event, is the problem. When the inner
    /// sink reports a fault with <see cref="EventFaultScope.Endpoint"/> scope (a 429, a 5xx, a
    /// timeout, a network fault), the guard opens: every later event is answered at once as
    /// <see cref="EventDelivery.NotAttempted"/>, with no request sent and no attempt spent, until
    /// the back-off ends. Then one event goes through as a probe; its success closes the guard,
    /// its failure opens it again for a longer back-off. A downstream's <c>Retry-After</c> is
    /// honoured, up to the back-off ceiling.
    ///
    /// <para>This is what keeps a provider that is refusing from receiving every queued event on
    /// every pass: before it, 20 queued emails sent 40 refused requests in 0.6 s after a 429.</para>
    ///
    /// <para><b>Configuration faults pause the sink.</b> A fault with
    /// <see cref="EventFaultScope.Configuration"/> scope (a rejected token, an unconfirmed sender,
    /// an account not approved to send) is the operator's to fix, not a retry's. The guard pauses:
    /// the event that met it is held without spending an attempt, like every event after it; the
    /// problem is logged as an error once and shown in <see cref="Status"/> (and the host's health
    /// check, <c>AddBifrostCdcSinks</c>); one event probes the sink every
    /// <see cref="ConfigurationProbeInterval"/>, doubling to the back-off ceiling, and the first
    /// success resumes delivery. <see cref="Resume"/> (called when the configuration reloads)
    /// resumes at once.</para>
    ///
    /// <para><b>Event faults hold nothing back</b>, but while the latest delivery failed
    /// <see cref="Status"/> says <see cref="CdcSinkState.BackingOff"/>: a sink that gets nothing
    /// through must not look healthy because each event failed on its own.</para>
    /// </summary>
    public sealed class GuardedEventSink : IOutcomeEventSink
    {
        // How soon an event that met a probe already in flight asks to be tried again.
        private static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(1);

        /// <summary>The first wait before a paused sink is probed again; it doubles to the back-off ceiling.</summary>
        public static readonly TimeSpan ConfigurationProbeInterval = TimeSpan.FromSeconds(30);

        private readonly IEventSink _inner;
        private readonly OutboxDeliverySettings _delivery;
        private readonly TimeProvider _time;
        private readonly Func<double> _jitter;
        private readonly ILogger? _logger;
        private readonly object _gate = new();
        private int _faults;
        private DateTimeOffset _openUntil;
        private bool _probing;
        private EventFaultScope _scope;
        private string? _reason;
        private DateTimeOffset? _since;
        // Failures in a row that held nothing back (EventFaultScope.Event), since _failingSince.
        private int _failures;
        private string? _failure;
        private DateTimeOffset _failingSince;

        /// <summary>Wraps <paramref name="inner"/> so an endpoint or configuration fault backs off or pauses it as a whole.</summary>
        /// <param name="name">The sink's name in logs and status (for example <c>postmark</c>).</param>
        /// <param name="inner">The sink guarded. An <see cref="IOutcomeEventSink"/> is always called through its outcome overload (with a null context on the plain path), so it must accept a null context.</param>
        /// <param name="delivery">The back-off base and ceiling.</param>
        /// <param name="time">The clock; <see cref="TimeProvider.System"/> when null.</param>
        /// <param name="jitter">Randomness in [0,1) for the back-off; <see cref="Random.Shared"/> when null.</param>
        /// <param name="logger">Optional logger.</param>
        public GuardedEventSink(
            string name, IEventSink inner, OutboxDeliverySettings? delivery = null, TimeProvider? time = null,
            Func<double>? jitter = null, ILogger? logger = null)
        {
            Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("A sink name is required.", nameof(name)) : name;
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _delivery = delivery ?? OutboxDeliverySettings.Default;
            _time = time ?? TimeProvider.System;
            _jitter = jitter ?? Random.Shared.NextDouble;
            _logger = logger;
        }

        /// <summary>The sink's name in logs and status.</summary>
        public string Name { get; }

        /// <summary>The sink guarded.</summary>
        public IEventSink Inner => _inner;

        /// <summary>Whether events are being held back from the sink right now, and why.</summary>
        public CdcSinkStatus Status
        {
            get
            {
                lock (_gate)
                {
                    if (_faults == 0)
                        return _failures == 0
                            ? new CdcSinkStatus(Name, CdcSinkState.Healthy, null, null, null, 0)
                            : new CdcSinkStatus(Name, CdcSinkState.BackingOff, _failure, _failingSince, null, _failures);
                    var state = _scope == EventFaultScope.Configuration ? CdcSinkState.Paused : CdcSinkState.BackingOff;
                    return new CdcSinkStatus(Name, state, _reason, _since, _openUntil, _faults);
                }
            }
        }

        /// <inheritdoc />
        public async ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
            => (await DeliverCoreAsync(envelope, idempotencyKey, null, cancellationToken)).Result;

        /// <inheritdoc />
        public ValueTask<EventDelivery> DeliverAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken)
            => DeliverCoreAsync(envelope, idempotencyKey, context, cancellationToken);

        private async ValueTask<EventDelivery> DeliverCoreAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext? context, CancellationToken cancellationToken)
        {
            bool probe;
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (_faults > 0)
                {
                    if (now < _openUntil)
                        return Held(_openUntil - now);
                    if (_probing)
                        return Held(ProbeWait);
                    _probing = true;
                }
                probe = _faults > 0;
            }

            EventDelivery delivery;
            try
            {
                // An outcome sink is always asked through its outcome overload, because only that
                // reports the fault's scope; on the plain path (no dispatcher context) it gets a null
                // context, which PostmarkEventSink accepts.
                delivery = _inner is IOutcomeEventSink outcome
                    ? await outcome.DeliverAsync(envelope, idempotencyKey, context!, cancellationToken)
                    : new EventDelivery(await _inner.DeliverAsync(envelope, idempotencyKey, cancellationToken));
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (probe)
                        _probing = false;
                    if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                        NoteFailure(ex.GetType().Name);
                }
                throw;
            }

            lock (_gate)
            {
                if (probe)
                    _probing = false;
                if (delivery.Result == EventDeliveryResult.TransientFailure && delivery.Scope != EventFaultScope.Event)
                    return Open(delivery);
                if (_faults > 0 && !delivery.NotAttempted)
                {
                    _logger?.LogInformation(
                        "CDC sink '{Sink}' is answering again after {Faults} failed tries; resuming delivery.", Name, _faults);
                    Reset();
                }
                if (delivery.Result != EventDeliveryResult.TransientFailure)
                    _failures = 0;
                else if (!delivery.NotAttempted)
                    NoteFailure(delivery.Reason ?? "the last delivery failed; the log says why");
                return delivery;
            }
        }

        /// <summary>
        /// Resumes delivery at once, clearing a pause or a back-off; the host calls it when the
        /// sink's configuration reloads, so a fixed token is tried without waiting for the probe.
        /// </summary>
        public void Resume(string why)
        {
            lock (_gate)
            {
                if (_faults == 0)
                    return;
                _logger?.LogInformation("CDC sink '{Sink}' resumes delivery: {Why}.", Name, why);
                Reset();
            }
        }

        // Opens (or re-opens) the guard after an endpoint or configuration fault; caller holds the lock.
        private EventDelivery Open(EventDelivery delivery)
        {
            var now = _time.GetUtcNow();
            var configuration = delivery.Scope == EventFaultScope.Configuration;
            var wasPaused = _faults > 0 && _scope == EventFaultScope.Configuration;
            _faults++;
            var first = configuration ? ConfigurationProbeInterval : _delivery.BaseBackoff;
            var ceiling = _delivery.MaxBackoff > first ? _delivery.MaxBackoff : first;
            var wait = OutboxDispatcher.ComputeBackoff(_faults, _jitter(), first, ceiling);
            if (delivery.RetryAfter is { } asked && asked > wait)
                wait = asked < ceiling ? asked : ceiling;
            _openUntil = now + wait;
            _scope = delivery.Scope;
            _reason = delivery.Reason ?? (configuration ? "the sink's configuration was refused" : "the endpoint is failing");
            _since ??= now;
            if (configuration && !wasPaused)
                _logger?.LogError(
                    "CDC sink '{Sink}' is paused: {Reason}. This is a configuration problem (credentials, sender or account) " +
                    "that retrying cannot fix. Queued events are held without spending attempts; the sink is probed again in {Wait} " +
                    "and resumes on the first success or when its configuration reloads.",
                    Name, _reason, wait);
            else if (_faults == 1)
                _logger?.LogWarning(
                    "CDC sink '{Sink}' is backing off as a whole: {Reason}. Queued events wait, without spending attempts, and one is retried in {Wait}.",
                    Name, _reason, wait);
            else
                _logger?.LogDebug("CDC sink '{Sink}' still failing ({Reason}); next try in {Wait}.", Name, _reason, wait);
            // A configuration fault is not the event's: it keeps its attempts, like every held event.
            return delivery with { RetryAfter = wait, NotAttempted = delivery.NotAttempted || configuration };
        }

        private void NoteFailure(string reason)
        {
            if (_failures++ == 0)
                _failingSince = _time.GetUtcNow();
            _failure = reason;
        }

        private void Reset()
        {
            _faults = 0;
            _openUntil = default;
            _scope = EventFaultScope.Event;
            _reason = null;
            _since = null;
        }

        private EventDelivery Held(TimeSpan wait)
            => new(EventDeliveryResult.TransientFailure) { NotAttempted = true, RetryAfter = wait, Scope = _scope, Reason = _reason };
    }

    /// <summary>A CDC sink's state as the host sees it.</summary>
    public enum CdcSinkState
    {
        /// <summary>Delivering normally.</summary>
        Healthy,

        /// <summary>The latest delivery failed (rate limit, server error, outage); what failed waits and is retried with back-off.</summary>
        BackingOff,

        /// <summary>The sink's configuration was refused (token, sender, account): events are held until it is fixed.</summary>
        Paused,
    }

    /// <summary>
    /// Every guarded CDC sink the host built, so the host can read their status: register
    /// <c>AddBifrostCdcSinks()</c> on its health checks, or read <see cref="Statuses"/> itself.
    /// </summary>
    public sealed class CdcSinkHealth
    {
        private readonly object _gate = new();
        private readonly System.Collections.Generic.List<GuardedEventSink> _sinks = new();

        /// <summary>Adds a sink whose status is reported.</summary>
        public void Register(GuardedEventSink sink)
        {
            if (sink is null) throw new ArgumentNullException(nameof(sink));
            lock (_gate)
                _sinks.Add(sink);
        }

        /// <summary>Each registered sink's status, in registration order.</summary>
        public System.Collections.Generic.IReadOnlyList<CdcSinkStatus> Statuses
        {
            get
            {
                lock (_gate)
                    return _sinks.ConvertAll(s => s.Status);
            }
        }
    }

    /// <summary>One CDC sink's status: its state, why, since when, and when it is next tried.</summary>
    /// <param name="Name">The sink's name.</param>
    /// <param name="State">The state.</param>
    /// <param name="Reason">Why events are held, log-safe (status and error code, never a message or address); null when healthy.</param>
    /// <param name="Since">When the current problem began; null when healthy.</param>
    /// <param name="NextAttemptAt">When the sink is next tried; null when it is not held back and each event is retried at its own time.</param>
    /// <param name="ConsecutiveFailures">Failed tries in a row.</param>
    public sealed record CdcSinkStatus(
        string Name, CdcSinkState State, string? Reason, DateTimeOffset? Since, DateTimeOffset? NextAttemptAt, int ConsecutiveFailures);
}
