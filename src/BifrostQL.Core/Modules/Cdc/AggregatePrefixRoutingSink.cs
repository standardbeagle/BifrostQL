using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Routes each outbox event by its aggregate (the CloudEvents <c>source</c>): an event whose
    /// aggregate starts with the prefix goes to the prefixed sink, every other event to the
    /// fallback sink. This is how a host sends <c>email.*</c> rows to Postmark while the rest of
    /// the outbox still drains to its webhook or NATS sink, without the dispatcher learning about
    /// more than one <see cref="IEventSink"/>.
    ///
    /// <para>With no fallback, an event outside the prefix is refused permanently and the
    /// dispatcher dead-letters it: it stays in the outbox for an operator to inspect or replay,
    /// and it does not back the loop off (which would delay the prefixed events).</para>
    /// </summary>
    public sealed class AggregatePrefixRoutingSink : IOutcomeEventSink
    {
        private readonly string _prefix;
        private readonly IEventSink _prefixed;
        private readonly IEventSink? _fallback;
        private readonly ILogger? _logger;

        /// <param name="prefix">The aggregate prefix, compared ordinally. Must not be blank.</param>
        /// <param name="prefixed">Receives events whose aggregate starts with <paramref name="prefix"/>.</param>
        /// <param name="fallback">Receives every other event; null when no other sink is configured.</param>
        /// <param name="logger">Optional logger.</param>
        public AggregatePrefixRoutingSink(string prefix, IEventSink prefixed, IEventSink? fallback, ILogger? logger = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                throw new ArgumentException("A routing prefix is required.", nameof(prefix));
            _prefix = prefix;
            _prefixed = prefixed ?? throw new ArgumentNullException(nameof(prefixed));
            _fallback = fallback;
            _logger = logger;
        }

        /// <inheritdoc />
        public ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));

            var aggregate = envelope["source"]?.GetValue<string>() ?? "";
            if (aggregate.StartsWith(_prefix, StringComparison.Ordinal))
                return _prefixed.DeliverAsync(envelope, idempotencyKey, cancellationToken);

            if (_fallback is not null)
                return _fallback.DeliverAsync(envelope, idempotencyKey, cancellationToken);

            _logger?.LogWarning(
                "CDC event {Id} (aggregate {Aggregate}) matches no configured sink; dead-lettering.",
                idempotencyKey, aggregate);
            return ValueTask.FromResult(EventDeliveryResult.PermanentFailure);
        }

        /// <inheritdoc />
        /// <remarks>Routes as the plain overload does; a target that is an
        /// <see cref="IOutcomeEventSink"/> gets the context, any other target its plain delivery.</remarks>
        public async ValueTask<EventDelivery> DeliverAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken)
        {
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));

            var aggregate = envelope["source"]?.GetValue<string>() ?? "";
            var target = aggregate.StartsWith(_prefix, StringComparison.Ordinal) ? _prefixed : _fallback;
            if (target is IOutcomeEventSink outcome)
                return await outcome.DeliverAsync(envelope, idempotencyKey, context, cancellationToken);
            return new EventDelivery(await DeliverAsync(envelope, idempotencyKey, cancellationToken));
        }
    }
}
