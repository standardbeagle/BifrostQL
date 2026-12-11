namespace BifrostQL.Server.Hooks
{
    /// <summary>
    /// The inbound-hook subtype of <see cref="ProtocolAuthAttemptLimiter"/>: one instance per route,
    /// counting calls per client IP in a one-minute window (<c>RateLimitPerMinute</c>). Only the
    /// source axis is used. On a credentialed route (Basic credentials or a signature) the slot of a
    /// call that proves itself is given back, so the window counts failed proofs and a provider's
    /// own deliveries are never throttled; on an open route every call counts.
    /// </summary>
    internal sealed class HookRateLimiter : ProtocolAuthAttemptLimiter
    {
        public HookRateLimiter(int perMinute, Func<DateTimeOffset>? clock = null)
            : base(perMinute, int.MaxValue, TimeSpan.FromMinutes(1), clock)
        {
        }

        /// <summary>Counts one call from <paramref name="source"/>; false when its window is full.</summary>
        public bool TryAttempt(string source, out Admission admission) => TryAdmit(source, null, out admission);

        /// <summary>Gives back the slot of a call that proved itself.</summary>
        public void Forgive(in Admission admission) => Refund(admission);
    }
}
