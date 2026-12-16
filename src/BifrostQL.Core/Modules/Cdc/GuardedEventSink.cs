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
    /// </summary>
    public sealed class GuardedEventSink : IOutcomeEventSink
    {
        // How soon an event that met a probe already in flight asks to be tried again.
        private static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(1);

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

        /// <param name="name">The sink's name in logs and status (for example <c>postmark</c>).</param>
        /// <param name="inner">The sink guarded.</param>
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
                        return new CdcSinkStatus(Name, CdcSinkState.Healthy, null, null, null, 0);
                    return new CdcSinkStatus(Name, CdcSinkState.BackingOff, _reason, _since, _openUntil, _faults);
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
                delivery = context is not null && _inner is IOutcomeEventSink outcome
                    ? await outcome.DeliverAsync(envelope, idempotencyKey, context, cancellationToken)
                    : new EventDelivery(await _inner.DeliverAsync(envelope, idempotencyKey, cancellationToken));
            }
            catch
            {
                if (probe)
                    lock (_gate) _probing = false;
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
                return delivery;
            }
        }

        // Opens (or re-opens) the guard after an endpoint fault; caller holds the lock.
        private EventDelivery Open(EventDelivery delivery)
        {
            var now = _time.GetUtcNow();
            _faults++;
            var wait = OutboxDispatcher.ComputeBackoff(_faults, _jitter(), _delivery.BaseBackoff, _delivery.MaxBackoff);
            if (delivery.RetryAfter is { } asked && asked > wait)
                wait = asked < _delivery.MaxBackoff ? asked : _delivery.MaxBackoff;
            _openUntil = now + wait;
            _scope = delivery.Scope;
            _reason = delivery.Reason ?? "the endpoint is failing";
            _since ??= now;
            if (_faults == 1)
                _logger?.LogWarning(
                    "CDC sink '{Sink}' is backing off as a whole: {Reason}. Queued events wait, without spending attempts, and one is retried in {Wait}.",
                    Name, _reason, wait);
            else
                _logger?.LogDebug("CDC sink '{Sink}' still failing ({Reason}); next try in {Wait}.", Name, _reason, wait);
            return delivery with { RetryAfter = wait };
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

        /// <summary>The endpoint is failing (rate limit, server error, outage); events wait and are retried with back-off.</summary>
        BackingOff,
    }

    /// <summary>One CDC sink's status: its state, why, since when, and when it is next tried.</summary>
    /// <param name="Name">The sink's name.</param>
    /// <param name="State">The state.</param>
    /// <param name="Reason">Why events are held, log-safe (status and error code, never a message or address); null when healthy.</param>
    /// <param name="Since">When the current problem began; null when healthy.</param>
    /// <param name="NextAttemptAt">When the sink is next tried; null when healthy.</param>
    /// <param name="ConsecutiveFailures">Failed tries in a row.</param>
    public sealed record CdcSinkStatus(
        string Name, CdcSinkState State, string? Reason, DateTimeOffset? Since, DateTimeOffset? NextAttemptAt, int ConsecutiveFailures);
}
