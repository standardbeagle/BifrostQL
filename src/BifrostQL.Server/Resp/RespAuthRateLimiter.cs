using BifrostQL.Core.Utils;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// The RESP per-adapter subtype of <see cref="ProtocolAuthAttemptLimiter"/> for AUTH attempts. It
    /// counts failed attempts in three windows: per source (one peer spraying many accounts), per source
    /// and account, and per account over all sources (many peers guessing one login). An attempt is
    /// refused when a window is at its cap — BEFORE the credential is resolved or compared, so a refusal
    /// costs nothing and cannot itself be turned into a work amplifier.
    /// </summary>
    internal sealed class RespAuthRateLimiter : ProtocolAuthAttemptLimiter
    {
        public RespAuthRateLimiter(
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
