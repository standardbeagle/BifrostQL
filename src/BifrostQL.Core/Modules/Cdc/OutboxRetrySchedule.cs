using System;
using System.Collections.Generic;
using System.Linq;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// When each outbox row that failed transiently may be tried again. Each row waits out its own
    /// back-off, so the <see cref="OutboxDispatcher"/> loop keeps polling for the other rows.
    ///
    /// <para>Kept in memory, per host: a restart, or another host that drains the same outbox,
    /// tries a failed row at its next pass, as it did when the whole loop slept the back-off.
    /// Used by one drain pass at a time; the pass guards calls from keys it delivers at once.</para>
    /// </summary>
    internal sealed class OutboxRetrySchedule
    {
        // A timer may fire this much before the clock says its time has passed.
        private static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(20);

        private readonly OutboxDeliverySettings _delivery;
        private readonly Func<double> _jitter;
        private readonly TimeProvider _time;
        private readonly Dictionary<string, (long Since, TimeSpan Wait, int Attempts)> _waiting = new(StringComparer.Ordinal);

        public OutboxRetrySchedule(OutboxDeliverySettings delivery, Func<double> jitter, TimeProvider time)
        {
            _delivery = delivery;
            _jitter = jitter;
            _time = time;
        }

        /// <summary>
        /// The wait after a row's <paramref name="attempts"/>-th transient failure: its jittered
        /// exponential back-off, or the longer wait the downstream asked for (HTTP 429/503
        /// <c>Retry-After</c>), never above the back-off ceiling.
        /// </summary>
        public TimeSpan WaitAfter(int attempts, TimeSpan? retryAfter)
        {
            var backoff = OutboxDispatcher.ComputeBackoff(attempts, _jitter(), _delivery.BaseBackoff, _delivery.MaxBackoff);
            return retryAfter is { } asked && asked > backoff
                ? (asked < _delivery.MaxBackoff ? asked : _delivery.MaxBackoff)
                : backoff;
        }

        /// <summary>Holds the row back for <paramref name="wait"/>.</summary>
        public void Hold(string id, int attempts, TimeSpan wait) => _waiting[id] = (_time.GetTimestamp(), wait, attempts);

        /// <summary>
        /// How long the row must still wait; null when it may go now. A row that shows fewer
        /// attempts than the failure left it with was re-queued since, and starts afresh.
        /// </summary>
        public TimeSpan? Remaining(string id, int attempts)
            => _waiting.TryGetValue(id, out var held) && attempts >= held.Attempts && Left(held.Since, held.Wait) is var left && left > TimerSlack
                ? left
                : null;

        /// <summary>Forgets the rows whose wait has passed.</summary>
        public void Prune()
        {
            foreach (var id in _waiting.Where(w => Left(w.Value.Since, w.Value.Wait) <= TimerSlack).Select(w => w.Key).ToList())
                _waiting.Remove(id);
        }

        private TimeSpan Left(long since, TimeSpan wait) => wait - _time.GetElapsedTime(since);
    }
}
