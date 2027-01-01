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
        private readonly int _maxKnownSourcesPerAccount;

        // The last sign-in per account and source. Only a verified password adds an entry, and past the
        // account's cap its longest unused source goes. So the map is bounded by the accounts that
        // exist, and sign-ins to one account never push out the sources of another.
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTimeOffset>> _lastSignIns = new(StringComparer.Ordinal);

        public LdapBindRateLimiter(
            int maxPerSource, int maxPerSourceAndAccount, int maxPerAccount, TimeSpan window,
            Func<DateTimeOffset>? clock = null, int maxTrackedKeys = DefaultMaxTrackedKeys,
            int maxKnownSourcesPerAccount = 1000)
            : base(maxPerSource, maxPerAccount, window, clock, maxTrackedKeys)
        {
            if (maxPerSourceAndAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxPerSourceAndAccount));
            if (maxKnownSourcesPerAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxKnownSourcesPerAccount));
            _maxPerSource = maxPerSource;
            _maxPerSourceAndAccount = maxPerSourceAndAccount;
            _maxPerAccount = maxPerAccount;
            _maxKnownSourcesPerAccount = maxKnownSourcesPerAccount;
        }

        /// <summary>
        /// Admits one bind, or returns false when a window it is held to is at its cap. Every admitted
        /// <paramref name="attempt"/> goes to <see cref="Complete"/> once its outcome is known.
        /// </summary>
        public bool TryBind(string source, string account, out Attempt attempt)
        {
            var (known, perSource, perPair, perAccount) = AxesOf(source, account);

            Admission slots = default;
            var admitted = known
                ? HasRoom(perPair) && TryAdmit([perSource], out slots)
                : TryAdmit([perSource, perPair, perAccount], out slots);
            attempt = new Attempt(slots, known, source, perPair, perAccount);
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
                Remember(attempt.PerAccount.Key, attempt.Source);
            }
            else if (attempt.Known)
            {
                Count(attempt.PerPair);
                Count(attempt.PerAccount);
            }
        }

        /// <summary>What the limiter holds for one source and account now, for the state model's driver.</summary>
        internal (bool Known, int PerSource, int PerSourceAndAccount, int PerAccount) Counts(string source, string account)
        {
            var (known, perSource, perPair, perAccount) = AxesOf(source, account);
            return (known, Taken(perSource), Taken(perPair), Taken(perAccount));
        }

        private (bool Known, Axis PerSource, Axis PerPair, Axis PerAccount) AxesOf(string source, string account)
        {
            var accountKey = AccountKey(account);
            var known = _lastSignIns.TryGetValue(accountKey, out var sources)
                && sources.TryGetValue(source, out var last)
                && Now - last < KnownSourceLifetime;
            // The known sources are bounded by their own map, so their windows never fall back to the
            // shared overflow window, which other clients can fill.
            return (known,
                new Axis("s:", source, _maxPerSource, AlwaysTracked: known),
                new Axis("p:", $"{source}|{accountKey}", _maxPerSourceAndAccount, AlwaysTracked: known),
                new Axis("a:", accountKey, _maxPerAccount));
        }

        /// <summary>An admitted bind, opaque outside the limiter.</summary>
        internal readonly struct Attempt
        {
            internal Attempt(Admission slots, bool known, string source, Axis perPair, Axis perAccount)
            {
                Slots = slots;
                Known = known;
                Source = source;
                PerPair = perPair;
                PerAccount = perAccount;
            }

            internal Admission Slots { get; }
            internal bool Known { get; }
            internal string Source { get; }
            internal Axis PerPair { get; }
            internal Axis PerAccount { get; }
        }

        private void Remember(string accountKey, string source)
        {
            var sources = _lastSignIns.GetOrAdd(accountKey, _ => new(StringComparer.Ordinal));
            sources[source] = Now;
            while (sources.Count > _maxKnownSourcesPerAccount)
                sources.TryRemove(sources.MinBy(entry => entry.Value));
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
