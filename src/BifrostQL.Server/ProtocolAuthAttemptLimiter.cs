using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BifrostQL.Server
{
    /// <summary>
    /// A fixed-window cap on pre-auth attempts, bounded on TWO independent axes so neither one
    /// hostile source nor a distributed guess at one account runs unbounded: a per-SOURCE cap
    /// (one peer spraying many accounts) and a per-ACCOUNT cap (many peers hammering one login).
    /// An attempt is counted against both and refused when EITHER window is already at its cap —
    /// BEFORE the credential is resolved or compared, so a refusal costs nothing and cannot itself
    /// be turned into a work amplifier.
    ///
    /// <para>This is the ONE implementation of the pre-auth attempt window for every front door
    /// (H11 follow-up: the arithmetic was copied three times — LDAP bind, RESP AUTH, pgwire SCRAM —
    /// and three copies of one security decision drift). Each adapter keeps its own SUBTYPE
    /// (<c>LdapBindRateLimiter</c>, <c>RespAuthRateLimiter</c>, <c>PgAuthRateLimiter</c>) with its
    /// own instance and budget, exactly as <see cref="ProtocolConnectionLimiter"/> does: a limiter
    /// instance shared between two front doors would let traffic on one consume the other's
    /// budget.</para>
    ///
    /// <para><b>Limits on failures.</b> A door that tells the limiter how each attempt ended uses
    /// <see cref="TryBegin"/> and <see cref="Complete"/> instead of <c>TryAdmit</c>. Only failures then
    /// count, and in a third window too: per source and account. An attempt takes its slots when it is
    /// admitted, so parallel guesses cannot all pass before the first one fails, and
    /// <see cref="Complete"/> gives them back unless it failed.</para>
    ///
    /// <para><b>Known sources.</b> A source that signed in to an account within
    /// <see cref="KnownSourceLifetime"/> is not held to the account's window over all sources, so other
    /// clients cannot use that window up for it. Its own window with the account then counts finished
    /// failures only: a service account that signs in many times at once is not refused because the
    /// earlier attempts are still being verified. The per-source window still takes a slot for each of
    /// them, which bounds how many can run at once.</para>
    ///
    /// <para>Counters live in a <see cref="ConcurrentDictionary{TKey,TValue}"/> keyed by axis+key
    /// and roll over with their window. This is a per-process guard on the unauthenticated path; a
    /// deployment needing cross-node lockout layers its own policy on top.</para>
    /// </summary>
    internal abstract class ProtocolAuthAttemptLimiter
    {
        /// <summary>
        /// Hard cap on tracked (axis+key) counters, apart from <see cref="Axis.AlwaysTracked"/> keys, which
        /// the map of known sources bounds. Nothing removes an entry on its own and a fresh
        /// key is created per distinct source or account, so an account-spraying or
        /// address-churning peer would otherwise grow this map without bound on the
        /// unauthenticated path. The cap is enforced on INSERT only: an already-tracked counter
        /// always updates in place, so a live rate-limit decision can never be evicted to admit a
        /// new key — the cap cannot be turned into a bypass. Past the cap a NEW key is counted in
        /// its axis's shared overflow window instead (one per axis, outside the map), under the
        /// same per-axis cap: every untracked source shares one source budget and every untracked
        /// account one account budget. That keeps memory bounded and the hot path O(1) amortized
        /// while a saturated map still limits; the cost of a flood falls on new callers during it,
        /// never on an already-tracked decision.
        /// </summary>
        internal const int DefaultMaxTrackedKeys = 20_000;

        /// <summary>How long after its last sign-in to an account a source stays known for it.</summary>
        internal static readonly TimeSpan KnownSourceLifetime = TimeSpan.FromHours(24);

        private readonly int _maxPerSource;
        private readonly int _maxPerAccount;
        private readonly int _maxPerSourceAndAccount;
        private readonly int _maxKnownSourcesPerAccount;
        private readonly TimeSpan _window;
        private readonly Func<DateTimeOffset> _clock;
        private readonly int _maxTrackedKeys;
        private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
        // The shared windows for keys the full map cannot track, keyed by axis ("s:"/"p:"/"a:").
        private readonly ConcurrentDictionary<string, Window> _overflow = new(StringComparer.Ordinal);
        // The last sign-in per account key, then per KnownSourceKey. Only a verified credential adds an entry,
        // and past the account key's cap its longest unused entry goes. So the map is bounded by the accounts
        // that exist, and sign-ins under one account key never push out the sources of another.
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTimeOffset>> _lastSignIns = new(StringComparer.Ordinal);
        // Plain object + Monitor: the sweep needs Monitor.TryEnter, so a skipped sweep never
        // blocks an admission behind another thread's sweep.
        private readonly object _sweepGate = new();
        private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

        protected ProtocolAuthAttemptLimiter(
            int maxPerSource, int maxPerAccount, TimeSpan window,
            Func<DateTimeOffset>? clock = null, int maxTrackedKeys = DefaultMaxTrackedKeys,
            int maxPerSourceAndAccount = int.MaxValue, int maxKnownSourcesPerAccount = 1000)
        {
            if (maxPerSource < 1) throw new ArgumentOutOfRangeException(nameof(maxPerSource));
            if (maxPerAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxPerAccount));
            if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
            if (maxTrackedKeys < 1) throw new ArgumentOutOfRangeException(nameof(maxTrackedKeys));
            if (maxPerSourceAndAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxPerSourceAndAccount));
            if (maxKnownSourcesPerAccount < 1) throw new ArgumentOutOfRangeException(nameof(maxKnownSourcesPerAccount));
            _maxPerSource = maxPerSource;
            _maxPerAccount = maxPerAccount;
            _window = window;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _maxTrackedKeys = maxTrackedKeys;
            _maxPerSourceAndAccount = maxPerSourceAndAccount;
            _maxKnownSourcesPerAccount = maxKnownSourcesPerAccount;
        }

        /// <summary>Number of tracked counters — for tests asserting the map stays bounded.</summary>
        internal int TrackedKeyCount => _windows.Count;

        /// <summary>The tracked (axis+key) strings — for tests asserting what a key costs to hold.</summary>
        internal IEnumerable<string> TrackedKeys => _windows.Keys;

        /// <summary>
        /// Counts one attempt against its source window and (when <paramref name="account"/> is
        /// non-null) its account window, and returns whether it is admitted. False when EITHER
        /// axis is already at its cap for the current window. An admitted attempt increments the
        /// counters; a refused attempt increments none, so a refusal on one axis cannot be
        /// leveraged to inflate the other.
        /// </summary>
        protected bool TryAdmit(string source, string? account) => TryAdmit(source, account, out _);

        /// <summary>
        /// <see cref="TryAdmit(string, string?)"/>, also returning the slots the admitted attempt
        /// took so a caller can give them back with <see cref="Refund"/> once the credential
        /// verifies. Without the refund, a client that authenticates on every request (HTTP Basic,
        /// where each request carries the password) spends the window on its own good logins and
        /// is refused at the cap, and anyone who knows the username can top the account window
        /// up to that cap from the victim's own traffic.
        /// </summary>
        protected bool TryAdmit(string source, string? account, out Admission admission)
        {
            var sourceAxis = new Axis("s:", source, _maxPerSource);
            return account is null
                ? TryAdmit([sourceAxis], out admission)
                : TryAdmit([sourceAxis, new Axis("a:", AccountKey(account), _maxPerAccount)], out admission);
        }

        /// <summary>
        /// Admits one attempt whose failure counts and whose sign-in does not, or returns false when a
        /// window it is held to is at its cap. Every admitted <paramref name="attempt"/> goes to
        /// <see cref="Complete"/> once its outcome is known.
        /// </summary>
        public bool TryBegin(string source, string account, out Attempt attempt)
        {
            var (known, perSource, perPair, perAccount) = AxesOf(source, account);

            Admission slots = default;
            var admitted = known
                ? HasRoom(perPair) && TryAdmit([perSource], out slots)
                : TryAdmit([perSource, perPair, perAccount], out slots);
            attempt = new Attempt(slots, known, KnownSourceKey(source, account), perPair, perAccount);
            return admitted;
        }

        /// <summary>Records how an attempt <see cref="TryBegin"/> admitted ended.</summary>
        public void Complete(in Attempt attempt, Outcome outcome)
        {
            switch (outcome)
            {
                case Outcome.SignedIn:
                    Refund(attempt.Slots);
                    Remember(attempt.PerAccount.Key, attempt.KnownSourceKey);
                    break;
                case Outcome.NotChecked:
                    Refund(attempt.Slots);
                    break;
                case Outcome.Failed when attempt.Known:
                    Count(attempt.PerPair);
                    Count(attempt.PerAccount);
                    break;
            }
        }

        /// <summary>How an attempt ended.</summary>
        internal enum Outcome
        {
            /// <summary>It did not sign in. It stays counted.</summary>
            Failed,

            /// <summary>It signed in. Its slots are given back, and the source is known for the account.</summary>
            SignedIn,

            /// <summary>The credential store gave no answer, so nothing was checked. Its slots are given back.</summary>
            NotChecked,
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
                && sources.TryGetValue(KnownSourceKey(source, account), out var last)
                && _clock() - last < KnownSourceLifetime;
            // The known sources are bounded by their own map, so their windows never fall back to the
            // shared overflow window, which other clients can fill.
            return (known,
                new Axis("s:", source, _maxPerSource, AlwaysTracked: known),
                new Axis("p:", $"{source}|{accountKey}", _maxPerSourceAndAccount, AlwaysTracked: known),
                new Axis("a:", accountKey, _maxPerAccount));
        }

        /// <summary>An attempt <see cref="TryBegin"/> admitted, opaque outside the limiter.</summary>
        internal readonly struct Attempt
        {
            internal Attempt(Admission slots, bool known, string knownSourceKey, Axis perPair, Axis perAccount)
            {
                Slots = slots;
                Known = known;
                KnownSourceKey = knownSourceKey;
                PerPair = perPair;
                PerAccount = perAccount;
            }

            internal Admission Slots { get; }
            internal bool Known { get; }
            internal string KnownSourceKey { get; }
            internal Axis PerPair { get; }
            internal Axis PerAccount { get; }
        }

        private void Remember(string accountKey, string knownSourceKey)
        {
            var sources = _lastSignIns.GetOrAdd(accountKey, _ => new(StringComparer.Ordinal));
            sources[knownSourceKey] = _clock();
            while (sources.Count > _maxKnownSourcesPerAccount)
                sources.TryRemove(sources.MinBy(entry => entry.Value));
        }

        /// <summary>
        /// Takes one slot on every one of <paramref name="axes"/>, or on none when any of them is at
        /// its cap: a refusal on one axis must not consume another.
        /// </summary>
        private bool TryAdmit(ReadOnlySpan<Axis> axes, out Admission admission)
        {
            var now = _clock();
            var slots = new Slot[axes.Length];
            for (var i = 0; i < axes.Length; i++)
            {
                // Each axis is reserved atomically: check-and-increment in one compare-and-swap, so N
                // concurrent attempts against a window at cap-1 admit exactly one, not N. A separate
                // read then increment let every in-flight attempt pass the read before any counted.
                var window = Track(axes[i], now);
                if (!TryReserve(window, axes[i].Cap, now, out var start))
                {
                    Refund(new Admission(slots[..i]));
                    admission = default;
                    return false;
                }
                slots[i] = new Slot(window.Map, window.Key, start);
            }
            admission = new Admission(slots);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="axis"/> is under its cap now, taking no slot. For an attempt whose
        /// failure is counted afterwards with <see cref="Count"/>; the caller bounds how many of those
        /// run at once on another axis.
        /// </summary>
        private bool HasRoom(in Axis axis) => Taken(axis) < axis.Cap;

        /// <summary>Counts one failure on <paramref name="axis"/>, past its cap too.</summary>
        private void Count(in Axis axis)
        {
            var now = _clock();
            TryReserve(Track(axis, now), int.MaxValue, now, out _);
        }

        /// <summary>The slots taken on <paramref name="axis"/> in its current window.</summary>
        private int Taken(in Axis axis)
        {
            var now = _clock();
            var window = Track(axis, now);
            return window.Map.TryGetValue(window.Key, out var seen) && now - seen.Start < _window ? seen.Count : 0;
        }

        /// <summary>
        /// One window an attempt is counted in. <paramref name="Prefix"/> keeps the axes apart and names
        /// the overflow window; <paramref name="AlwaysTracked"/> gives the key a window of its own even
        /// when the map is full, for a set of keys that is bounded elsewhere.
        /// </summary>
        internal readonly record struct Axis(string Prefix, string Key, int Cap, bool AlwaysTracked = false);

        /// <summary>The key of an account name in any axis: its canonical form, hashed.</summary>
        private string AccountKey(string account) => HashAccountKey(CanonicalAccountName(account));

        /// <summary>The key a source is known under for an account, within the account's own entries.</summary>
        private string KnownSourceKey(string source, string account) =>
            $"{source}|{HashAccountKey(KnownAccountName(account))}";

        /// <summary>
        /// Gives back the slots <paramref name="admission"/> took, on every axis, after the
        /// credential verified. Each slot is released only while its window is still the one it
        /// was taken in (the same compare-and-swap <see cref="TryAdmit(string, string?)"/> uses), so
        /// a refund never credits a later window. A default <see cref="Admission"/> refunds nothing.
        /// Failed attempts are never refunded: they are what the window counts.
        /// </summary>
        protected void Refund(in Admission admission)
        {
            foreach (var slot in admission.Slots)
                Release((slot.Map, slot.Key), slot.Start);
        }

        /// <summary>The window slot one admitted attempt took on one axis.</summary>
        internal readonly record struct Slot(ConcurrentDictionary<string, Window> Map, string Key, DateTimeOffset Start);

        /// <summary>
        /// The slots an admitted attempt took, handed back to the caller of
        /// <see cref="TryAdmit(string, string?, out Admission)"/> so it can <see cref="Refund"/>
        /// them on success. Opaque outside the limiter.
        /// </summary>
        internal readonly struct Admission
        {
            private readonly Slot[]? _slots;

            internal Admission(Slot[] slots) => _slots = slots;

            internal Slot[] Slots => _slots ?? [];
        }

        /// <summary>
        /// Picks the window an attempt is counted in: the key's own when it is tracked or the map
        /// has room (rolled-over counters are reclaimed first — <see cref="TryReserve"/> already treats
        /// them as empty, so dropping them changes no decision), else its axis's shared overflow
        /// window. Existing counters are never evicted, so a live decision is never dropped.
        /// </summary>
        private (ConcurrentDictionary<string, Window> Map, string Key) Track(in Axis axis, DateTimeOffset now)
        {
            var key = axis.Prefix + axis.Key;
            if (axis.AlwaysTracked || _windows.ContainsKey(key) || _windows.Count < _maxTrackedKeys)
                return (_windows, key);
            TrySweepExpired(now);
            return _windows.Count < _maxTrackedKeys ? (_windows, key) : (_overflow, axis.Prefix);
        }

        /// <summary>
        /// Maps the wire-supplied account name to its canonical comparison form. The default is
        /// the raw string; an adapter whose account names have a canonical form (an LDAP bind DN)
        /// overrides this so every respelling of one account shares ONE window.
        /// </summary>
        protected virtual string CanonicalAccountName(string account) => account;

        /// <summary>
        /// The form of the account name a sign-in is remembered under (<see cref="KnownSourceLifetime"/>).
        /// The default is the canonical form, for a door whose canonical form names one account. A door
        /// where two accounts may have one canonical form returns the exact name, so a source that
        /// signed in to one of them is not known for the other.
        /// </summary>
        protected virtual string KnownAccountName(string account) => CanonicalAccountName(account);

        /// <summary>
        /// Every account key is stored as the SHA-256 of its canonical name, here in the base so
        /// no adapter can forget it. The name is attacker-controlled and arrives before
        /// authentication: tracked raw, a username near the frame cap (1 MiB) made each of the
        /// up-to-<see cref="DefaultMaxTrackedKeys"/> counters cost megabytes.
        /// </summary>
        private static string HashAccountKey(string canonical) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

        /// <summary>
        /// Takes one slot in the window when it is under <paramref name="cap"/>, atomically. A
        /// rolled-over window restarts at this attempt. <paramref name="start"/> names the window the
        /// slot was taken in, so <see cref="Release"/> never gives a slot back to a later window.
        /// </summary>
        private bool TryReserve(
            (ConcurrentDictionary<string, Window> Map, string Key) window, int cap, DateTimeOffset now, out DateTimeOffset start)
        {
            start = default;
            if (cap < 1)
                return false;
            while (true)
            {
                if (!window.Map.TryGetValue(window.Key, out var seen))
                {
                    if (window.Map.TryAdd(window.Key, new Window(now, 1)))
                    {
                        start = now;
                        return true;
                    }
                    continue;
                }
                var live = now - seen.Start < _window ? seen : new Window(now, 0);
                if (live.Count >= cap)
                    return false;
                if (window.Map.TryUpdate(window.Key, live with { Count = live.Count + 1 }, seen))
                {
                    start = live.Start;
                    return true;
                }
            }
        }

        /// <summary>Gives back a slot taken by <see cref="TryReserve"/>, if its window is still current.</summary>
        private static void Release((ConcurrentDictionary<string, Window> Map, string Key) window, DateTimeOffset start)
        {
            while (window.Map.TryGetValue(window.Key, out var seen) && seen.Start == start && seen.Count > 0)
            {
                if (window.Map.TryUpdate(window.Key, seen with { Count = seen.Count - 1 }, seen))
                    return;
            }
        }

        private void TrySweepExpired(DateTimeOffset now)
        {
            // At most one full-map scan per window, one thread at a time: a sustained at-cap flood
            // costs O(1) amortized per attempt, never an O(n) scan on every one. A thread that
            // finds the sweep running (or run too recently) skips it and the caller counts the new
            // key in the overflow window — correctness never depends on the sweep firing.
            if (!Monitor.TryEnter(_sweepGate))
                return;
            try
            {
                if (now - _lastSweep < _window)
                    return;
                _lastSweep = now;
                foreach (var entry in _windows)
                {
                    if (now - entry.Value.Start >= _window)
                        // Conditional remove: Window is a value type, so the counter is dropped
                        // only if a concurrent attempt has not replaced it since we read it.
                        _windows.TryRemove(entry);
                }
            }
            finally
            {
                Monitor.Exit(_sweepGate);
            }
        }

        internal readonly record struct Window(DateTimeOffset Start, int Count);
    }
}
