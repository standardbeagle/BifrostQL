using BifrostQL.Core.Model;

namespace BifrostQL.Server.Ldap
{
    /// <summary>
    /// The LDAP per-adapter subtype of <see cref="ProtocolAuthAttemptLimiter"/> for bind attempts. It
    /// counts failed binds in three windows: per source (one client IP spraying many accounts), per
    /// source and account, and per account over all sources (many clients guessing one DN). A bind is
    /// refused BEFORE any adaptive-hash work when a window is at its cap, so a rate-limit trip costs
    /// essentially nothing (it is not itself a hash-DoS vector).
    ///
    /// <para>A deployment that needs cross-node limiting layers its own lockout policy through
    /// <see cref="ILdapBindObserver"/>.</para>
    /// </summary>
    internal sealed class LdapBindRateLimiter : ProtocolAuthAttemptLimiter
    {
        public LdapBindRateLimiter(
            int maxPerSource, int maxPerSourceAndAccount, int maxPerAccount, TimeSpan window,
            Func<DateTimeOffset>? clock = null, int maxTrackedKeys = DefaultMaxTrackedKeys,
            int maxKnownSourcesPerAccount = 1000)
            : base(maxPerSource, maxPerAccount, window, clock, maxTrackedKeys, maxPerSourceAndAccount, maxKnownSourcesPerAccount)
        {
        }

        /// <summary>
        /// Admits one bind, or returns false when a window it is held to is at its cap. Every admitted
        /// <paramref name="attempt"/> goes to <see cref="ProtocolAuthAttemptLimiter.Complete"/> once its
        /// outcome is known.
        /// </summary>
        public bool TryBind(string source, string account, out Attempt attempt) => TryBegin(source, account, out attempt);

        // The per-account key is the DN's canonical comparison form (RFC 4514: attribute types and
        // values match case-insensitively, separator whitespace is insignificant), hashed. The
        // canonical form makes every respelling of one DN share ONE window — keyed on the raw
        // string, "cn=Alice, dc=x" and "CN=alice,dc=x" would each get a fresh per-account cap and
        // the brute-force bound would never trip. The base hashes whatever this returns, which
        // bounds the tracked key's length for every adapter.
        protected override string CanonicalAccountName(string account) =>
            LdapDn.CanonicalKey(account) ?? account;
    }
}
