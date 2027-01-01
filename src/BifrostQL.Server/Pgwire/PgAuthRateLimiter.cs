using BifrostQL.Core.Utils;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// The pgwire per-adapter subtype of <see cref="ProtocolAuthAttemptLimiter"/> for
    /// authentication attempts (SCRAM and cleartext alike). It counts failed attempts in three
    /// windows: per connection source (client IP), per source and login name, and per login name over
    /// all sources. Either method costs PBKDF2 of CPU, and each connection carries one attempt while
    /// reconnecting is free, so a single peer or many together could otherwise burn CPU and guess one
    /// login without limit. The refusal happens BEFORE any credential lookup or hash work, so a
    /// tripped limit costs essentially nothing.
    /// </summary>
    internal sealed class PgAuthRateLimiter : ProtocolAuthAttemptLimiter
    {
        public PgAuthRateLimiter(
            int maxPerSource, int maxPerSourceAndAccount, int maxPerAccount, TimeSpan window,
            Func<DateTimeOffset>? clock = null, int maxTrackedKeys = DefaultMaxTrackedKeys)
            : base(maxPerSource, maxPerAccount, window, clock, maxTrackedKeys, maxPerSourceAndAccount)
        {
        }

        // Login names that differ only in case share one count.
        protected override string CanonicalAccountName(string account) =>
            StringNormalizer.Normalize(account);

        // A sign-in makes the address known for the exact name only.
        protected override string KnownAccountName(string account) => account;
    }
}
