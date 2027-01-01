using System;
using System.Data.Common;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// What the <see cref="OutboxDispatcher"/> tells an <see cref="IOutcomeEventSink"/> about one
    /// delivery: the endpoint's model and connection (a sink that reads a row of its own, such as
    /// a connection's credentials, reads it here) and where the row stands in its attempt budget.
    /// </summary>
    public sealed class EventDeliveryContext
    {
        /// <param name="model">The model of the endpoint whose outbox is drained.</param>
        /// <param name="connectionFactory">That endpoint's connection factory.</param>
        /// <param name="attempt">This attempt, counted from 1.</param>
        /// <param name="maxAttempts">The attempt cap; <see cref="int.MaxValue"/> when there is none. <see cref="IsLastAttempt"/> says whether this attempt is the last.</param>
        public EventDeliveryContext(IDbModel model, IDbConnFactory connectionFactory, int attempt, int maxAttempts)
        {
            Model = model ?? throw new ArgumentNullException(nameof(model));
            ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            Attempt = attempt;
            MaxAttempts = maxAttempts;
        }

        /// <summary>The model of the endpoint whose outbox is drained.</summary>
        public IDbModel Model { get; }

        /// <summary>That endpoint's connection factory.</summary>
        public IDbConnFactory ConnectionFactory { get; }

        /// <summary>This attempt, counted from 1.</summary>
        public int Attempt { get; }

        /// <summary>The attempt cap; <see cref="int.MaxValue"/> when the budget is time-based only.</summary>
        public int MaxAttempts { get; }

        /// <summary>
        /// True when a transient failure on this attempt spends the row's budget (its attempt cap,
        /// or its age past <c>Cdc:Delivery:RetryFor</c>): the outcome is then final and the row is
        /// dead-lettered.
        /// </summary>
        public bool IsLastAttempt { get; init; }
    }

    /// <summary>
    /// The result of one delivery by an <see cref="IOutcomeEventSink"/>: the
    /// <see cref="EventDeliveryResult"/>, plus an optional <see cref="Complete"/> step the
    /// dispatcher runs when this outcome is final, and an optional <see cref="RetryAfter"/> the
    /// downstream asked for.
    /// </summary>
    public readonly record struct EventDelivery(EventDeliveryResult Result)
    {
        /// <summary>
        /// Runs on the dispatcher's connection, inside the transaction that also stamps the
        /// outbox row, when the outcome is final: <see cref="EventDeliveryResult.Delivered"/>,
        /// <see cref="EventDeliveryResult.PermanentFailure"/>, or a
        /// <see cref="EventDeliveryResult.TransientFailure"/> on the last attempt. The step and
        /// the stamp commit together. When the step throws, the transaction rolls back and the
        /// row is retried like a transient failure (the request is sent again). A completed
        /// permanent failure is stamped dispatched, not dead-lettered: the step has handled it.
        /// Not run for a transient failure with attempts left.
        /// </summary>
        public Func<DbConnection, DbTransaction, CancellationToken, Task>? Complete { get; init; }

        /// <summary>
        /// For a transient failure: the wait the downstream asked for (an HTTP <c>Retry-After</c>).
        /// The dispatcher waits at least this long, up to its back-off ceiling, before it tries the event again.
        /// </summary>
        public TimeSpan? RetryAfter { get; init; }

        /// <summary>
        /// For a transient failure: whose fault it is. <see cref="EventFaultScope.Event"/> (the
        /// default) is this event's; <see cref="EventFaultScope.Endpoint"/> is the downstream's as a
        /// whole (a rate limit, a server error, an outage), so a <see cref="GuardedEventSink"/> stops
        /// sending every queued event into it and backs the whole sink off.
        /// </summary>
        public EventFaultScope Scope { get; init; }

        /// <summary>
        /// True when the sink did not try to deliver the event at all (it is backing off as a whole):
        /// the dispatcher keeps the row pending without spending an attempt, and waits
        /// <see cref="RetryAfter"/> before the sink is due again.
        /// </summary>
        public bool NotAttempted { get; init; }

        /// <summary>
        /// A short, log-safe reason for a transient failure (a status and an error code, never a
        /// message, an address or a payload), shown in logs and the sink's status.
        /// </summary>
        public string? Reason { get; init; }
    }

    /// <summary>Whose fault a transient delivery failure is.</summary>
    public enum EventFaultScope
    {
        /// <summary>This event's: other events may still go.</summary>
        Event,

        /// <summary>The downstream endpoint's as a whole (429, 5xx, timeout, network): back the sink off.</summary>
        Endpoint,

        /// <summary>
        /// The sink's configuration (a rejected token, an unconfirmed sender, an account that may
        /// not send): every event would fail the same way until an operator fixes it, so a
        /// <see cref="GuardedEventSink"/> pauses the sink and holds the event without spending an attempt.
        /// </summary>
        Configuration,
    }

    /// <summary>
    /// An <see cref="IEventSink"/> whose delivery has an outcome to apply in the database (the
    /// response of an HTTP request a SQL function records) and that needs the endpoint's model and
    /// connection to deliver. The dispatcher calls this overload instead of
    /// <see cref="IEventSink.DeliverAsync"/>. The sink contract is unchanged: it never retries and
    /// never touches the outbox table; the dispatcher runs <see cref="EventDelivery.Complete"/>.
    /// </summary>
    public interface IOutcomeEventSink : IEventSink
    {
        /// <summary>Delivers <paramref name="envelope"/>, as <see cref="IEventSink.DeliverAsync"/> does.</summary>
        ValueTask<EventDelivery> DeliverAsync(
            JsonObject envelope, string idempotencyKey, EventDeliveryContext context, CancellationToken cancellationToken);
    }
}
