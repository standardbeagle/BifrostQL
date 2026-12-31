using System.Collections.Concurrent;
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
    /// <para><b>Only failures count.</b> A bind takes its slots when it is admitted, so parallel guesses
    /// cannot all pass before the first one fails, and <see cref="Complete"/> gives them back when it
    /// signs in.</para>
    ///
    /// <para><b>Known sources.</b> A source that signed in to an account within
    /// <see cref="KnownSourceLifetime"/> is not held to the account's window over all sources, so other
    /// clients cannot use that window up for it. Its own window with the account then counts finished
    /// failures only: a service account that binds many times at once is not refused because the earlier
    /// binds are still being verified. The per-source window still takes a slot for each of them, which
    /// bounds how many can run at once.</para>
    ///
    /// <para>A deployment that needs cross-node limiting layers its own lockout policy through
    /// <see cref="ILdapBindObserver"/>.</para>
    /// </summary>
    internal sealed class LdapBindRateLimiter : ProtocolAuthAttemptLimiter
    {
        /// <summary>How long after its last sign-in to an account a source stays known for it.</summary>
        internal static readonly TimeSpan KnownSourceLifetime = TimeSpan.FromHours(24);

        private readonly int _maxPerSource;
        private readonly int _maxPerSourceAndAccount;
        private readonly int _maxPerAccount;
        private readonly int _maxKnownSources;

        // The last sign-in per source and account. Only a verified password adds an entry, and past
        // the cap the longest unused one goes, so the map stays bounded and a busy client stays in it.
        private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSignIn = new(StringComparer.Ordinal);

        public LdapBindRateLimiter(
            int maxPerSource, int maxPerSourceAndAccount, int maxPerAccount, TimeSpan window,
            Func<DateTimeOffset>? clock = null, int maxTrackedKeys = DefaultMaxTrackedKeys)
            : base(maxPerSource, maxPerAccount, window, clock, maxTrackedKeys)
        {
            if (maxPerSourceAndAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxPerSourceAndAccount));
            _maxPerSource = maxPerSource;
            _maxPerSourceAndAccount = maxPerSourceAndAccount;
            _maxPerAccount = maxPerAccount;
            _maxKnownSources = maxTrackedKeys;
        }

        /// <summary>
        /// Admits one bind, or returns false when a window it is held to is at its cap. Every admitted
        /// <paramref name="attempt"/> goes to <see cref="Complete"/> once its outcome is known.
        /// </summary>
        public bool TryBind(string source, string account, out Attempt attempt)
        {
            var accountKey = AccountKey(account);
            var pairKey = $"{source}|{accountKey}";
            var known = _lastSignIn.TryGetValue(pairKey, out var last) && Now - last < KnownSourceLifetime;
            // The known sources are bounded by their own map, so their windows never fall back to the
            // shared overflow window, which other clients can fill.
            var perSource = new Axis("s:", source, _maxPerSource, AlwaysTracked: known);
            var perPair = new Axis("p:", pairKey, _maxPerSourceAndAccount, AlwaysTracked: known);
            var perAccount = new Axis("a:", accountKey, _maxPerAccount);

            Admission slots = default;
            var admitted = known
                ? HasRoom(perPair) && TryAdmit([perSource], out slots)
                : TryAdmit([perSource, perPair, perAccount], out slots);
            attempt = new Attempt(slots, known, perPair, perAccount);
            return admitted;
        }

        /// <summary>
        /// Records the outcome of an admitted bind: a sign-in gives its slots back and makes the source
        /// known for the account, anything else stays counted.
        /// </summary>
        public void Complete(in Attempt attempt, bool signedIn)
        {
            if (signedIn)
            {
                Refund(attempt.Slots);
                Remember(attempt.PerPair.Key);
            }
            else if (attempt.Known)
            {
                Count(attempt.PerPair);
                Count(attempt.PerAccount);
            }
        }

        /// <summary>An admitted bind, opaque outside the limiter.</summary>
        internal readonly struct Attempt
        {
            internal Attempt(Admission slots, bool known, Axis perPair, Axis perAccount)
            {
                Slots = slots;
                Known = known;
                PerPair = perPair;
                PerAccount = perAccount;
            }

            internal Admission Slots { get; }
            internal bool Known { get; }
            internal Axis PerPair { get; }
            internal Axis PerAccount { get; }
        }

        private void Remember(string pairKey)
        {
            _lastSignIn[pairKey] = Now;
            while (_lastSignIn.Count > _maxKnownSources)
                _lastSignIn.TryRemove(_lastSignIn.MinBy(entry => entry.Value));
        }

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
