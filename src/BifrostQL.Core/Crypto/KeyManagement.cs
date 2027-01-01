using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Crypto
{
    /// <summary>
    /// Supplies the 32-byte root (master) key that wraps every data-encryption key
    /// (DEK). The root key never encrypts field data directly — it only wraps DEKs —
    /// so rotating a compromised root key re-wraps DEKs without re-encrypting data.
    /// Implementations back onto config/env (<see cref="ConfigRootKeyProvider"/>) or a
    /// KMS/HSM (a later provider); the manager never sees where the key came from.
    /// </summary>
    public interface IRootKeyProvider
    {
        /// <summary>Returns the 32-byte root key. Must be exactly 32 bytes (AES-256).</summary>
        byte[] GetRootKey();
    }

    /// <summary>
    /// Root key held in memory, sourced from configuration/environment (e.g. a base64
    /// secret injected at deploy time). The bytes are copied defensively so a caller
    /// cannot mutate the provider's key.
    /// </summary>
    public sealed class ConfigRootKeyProvider : IRootKeyProvider
    {
        private readonly byte[] _key;

        public ConfigRootKeyProvider(byte[] key)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (key.Length != FieldCipher.KeySize)
                throw new ArgumentException($"The root key must be {FieldCipher.KeySize} bytes (AES-256).", nameof(key));
            _key = (byte[])key.Clone();
        }

        /// <summary>Builds a provider from a base64-encoded 32-byte key.</summary>
        public static ConfigRootKeyProvider FromBase64(string base64)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(base64);
            byte[] key;
            try { key = Convert.FromBase64String(base64); }
            catch (FormatException ex) { throw new ArgumentException("The root key is not valid base64.", nameof(base64), ex); }
            return new ConfigRootKeyProvider(key);
        }

        public byte[] GetRootKey() => (byte[])_key.Clone();
    }

    /// <summary>
    /// Persists wrapped (root-key-encrypted) DEKs keyed by their <c>key-ref</c>. Only
    /// ever holds ciphertext — the plaintext DEK exists solely in memory inside
    /// <see cref="EnvelopeKeyManager"/>. A production store backs onto a table or the
    /// KMS; the in-memory implementation is for tests and single-process defaults.
    /// </summary>
    public interface IDataEncryptionKeyStore
    {
        /// <summary>Returns the wrapped DEK for <paramref name="keyRef"/>, or null if none exists yet.</summary>
        ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default);

        /// <summary>Stores the wrapped DEK for <paramref name="keyRef"/>, overwriting any prior value.</summary>
        ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default);

        /// <summary>
        /// The stored keys whose name starts with <paramref name="prefix"/> (ordinal), or null when
        /// this store cannot list its keys. <see cref="EnvelopeKeyManager"/> uses it to notice a
        /// lost key version: without a list it looks only a few versions past the first missing one.
        /// </summary>
        ValueTask<IReadOnlyCollection<string>?> ListAsync(string prefix, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyCollection<string>?>(null);
    }

    /// <summary>Process-memory wrapped-DEK store. Thread-safe. Not durable across restarts.</summary>
    public sealed class InMemoryDataEncryptionKeyStore : IDataEncryptionKeyStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _wrapped = new(StringComparer.Ordinal);

        public ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_wrapped.TryGetValue(keyRef, out var v) ? (byte[]?)v.Clone() : null);

        public ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
        {
            _wrapped[keyRef] = (byte[])wrappedDek.Clone();
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyCollection<string>?> ListAsync(string prefix, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyCollection<string>?>(
                _wrapped.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList());
    }

    /// <summary>
    /// Durable file-backed wrapped-DEK store: one file per key-ref under a root directory,
    /// holding the root-key-wrapped DEK bytes verbatim (never plaintext). Opt-in — the DI
    /// wiring never fabricates this; a deployment registers it explicitly.
    /// <para>
    /// Filenames are the lowercase-hex encoding of the UTF-8 key-ref, so arbitrary key-ref
    /// strings (dots, slashes, <c>..</c>) can neither escape the directory nor collide — the
    /// raw key-ref is never used as a path segment.
    /// </para>
    /// <para>
    /// <see cref="StoreAsync"/> is persist-if-absent / first-writer-wins: it writes to a unique
    /// temp file in the same directory then atomically renames it into place with
    /// fail-if-exists semantics. If the destination already exists (another writer/process
    /// won), the temp file is deleted and the existing value is left intact — overwriting
    /// would orphan every value already encrypted under the persisted DEK. A half-written
    /// temp file is never the live file, so readers never see a torn DEK.
    /// </para>
    /// </summary>
    public sealed class FileDataEncryptionKeyStore : IDataEncryptionKeyStore
    {
        private readonly string _rootDir;
        private readonly SemaphoreSlim _sync = new(1, 1);

        public FileDataEncryptionKeyStore(string rootDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
            _rootDir = rootDirectory;
            Directory.CreateDirectory(_rootDir);
        }

        public async ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(keyRef);
            var path = PathFor(keyRef);
            // First-writer-wins means the live file is only ever fully-written wrapped bytes,
            // and a key file is never deleted, so an existing path stays readable.
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
        }

        public async ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(keyRef);
            ArgumentNullException.ThrowIfNull(wrappedDek);

            var path = PathFor(keyRef);
            // Cheap pre-check: if a value already exists, this is a no-op (first-writer-wins).
            // The authoritative guard is the fail-if-exists rename below (races/other processes).
            if (File.Exists(path))
                return;

            // Serialize same-process writers so two callers don't both pass the pre-check and
            // both attempt the rename; cross-process safety comes from the O_EXCL-style rename.
            await _sync.WaitAsync(cancellationToken);
            try
            {
                if (File.Exists(path))
                    return;

                var temp = Path.Combine(_rootDir, "." + Guid.NewGuid().ToString("N") + ".tmp");
                await File.WriteAllBytesAsync(temp, wrappedDek, cancellationToken);
                try
                {
                    // Atomic, fail-if-destination-exists — the cross-process first-writer-wins gate.
                    File.Move(temp, path, overwrite: false);
                }
                catch (IOException)
                {
                    // File.Move(overwrite:false) throws IOException BOTH when another writer
                    // won the race (destination already exists — a benign no-op) AND on a
                    // genuine move failure (disk full, permissions, IO error) that persisted
                    // nothing. Distinguish them: only a destination that now EXISTS confirms a
                    // lost race we may swallow. If nothing is there, persistence genuinely
                    // failed — rethrow so the caller does not proceed to cache an unpersisted
                    // DEK (which would make encrypted data unrecoverable on restart).
                    TryDelete(temp);
                    if (!File.Exists(path))
                        throw;
                }
                catch
                {
                    TryDelete(temp);
                    throw;
                }
            }
            finally
            {
                _sync.Release();
            }
        }

        public ValueTask<IReadOnlyCollection<string>?> ListAsync(string prefix, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
            var keys = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_rootDir, FileNameFor(prefix) + "*"))
            {
                // Any other file an operator keeps here (a backup copy) is not a key.
                try { keys.Add(Encoding.UTF8.GetString(Convert.FromHexString(Path.GetFileName(path)))); }
                catch (FormatException) { }
            }
            return ValueTask.FromResult<IReadOnlyCollection<string>?>(keys);
        }

        private string PathFor(string keyRef) => Path.Combine(_rootDir, FileNameFor(keyRef));

        private static string FileNameFor(string keyRef)
            => Convert.ToHexString(Encoding.UTF8.GetBytes(keyRef)).ToLowerInvariant();

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* best-effort cleanup of an orphaned temp file */ }
        }
    }

    /// <summary>
    /// The refusal for a stored data-encryption key this server cannot use: the root key does not
    /// open it, or a version is missing. It is the only <see cref="BifrostExecutionError"/>
    /// <see cref="EnvelopeKeyManager"/> throws, and it names nothing; the manager logs which key and
    /// why. A plain error, not a subtype: GraphQL derives the wire code from the type's name.
    /// </summary>
    internal static class DataKeyUnavailable
    {
        private const string WireMessage =
            "The server's encryption keys are unavailable; an operator must correct them. The server log names the key.";

        /// <summary>A fresh refusal for a request whose key fault is already logged.</summary>
        internal static BifrostExecutionError Refusal() => new(WireMessage);

        /// <summary>Logs the fault and returns its refusal, without the cause: GraphQL lists the codes of inner exceptions.</summary>
        internal static BifrostExecutionError Fault(string detail, Exception? cause)
            => BifrostErrorSink.ServerFault(WireMessage, detail, nameof(EnvelopeKeyManager), cause);

        /// <summary>Whether <paramref name="error"/> is this refusal: the server's fault, never the caller's.</summary>
        internal static bool Is(Exception error) => error is BifrostExecutionError { Message: WireMessage };
    }

    /// <summary>
    /// Envelope key manager: resolves a <c>key-ref</c> to its plaintext DEK by
    /// unwrapping the stored wrapped-DEK with the root key, generating and wrapping a
    /// fresh random DEK on first use. Wrapping is AES-256-GCM with the key-ref bound as
    /// AAD, so a wrapped DEK cannot be relocated to another key-ref. Unwrapped DEKs are
    /// cached in memory (standard envelope-encryption practice) so hot columns do not
    /// re-unwrap per row.
    /// <para>
    /// Fail-closed: only the first version of a key-ref with no stored version, and the next
    /// version of a rotation, are ever generated. A missing version (its file was lost), or one the
    /// root key does not open, is refused with a <see cref="BifrostExecutionError"/> whose text
    /// names nothing; the log names the key and the version.
    /// </para>
    /// </summary>
    public sealed class EnvelopeKeyManager
    {
        private readonly IRootKeyProvider _rootKeys;
        private readonly IDataEncryptionKeyStore _store;
        private readonly ConcurrentDictionary<string, byte[]> _dekCache = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _generateLock = new(1, 1);

        public EnvelopeKeyManager(IRootKeyProvider rootKeys, IDataEncryptionKeyStore store)
        {
            _rootKeys = rootKeys ?? throw new ArgumentNullException(nameof(rootKeys));
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// The DEK-version separator embedded in a store key. Version 1 uses the bare key-ref
        /// (backward compatible with pre-rotation stored DEKs); version N&gt;1 appends a plain
        /// lowercase <c>v</c> + N (invariant digits). There is no unit separator, so version 2
        /// of <c>config:pii</c> is stored as <c>config:piiv2</c>: the bare (version 1) slot of
        /// the key-ref <c>config:piiv2</c>. Such key-refs are refused
        /// (<see cref="IsVersionSlotOfAnotherKeyRef"/>) instead of changing the separator,
        /// which would orphan every stored version-2+ DEK.
        /// </summary>
        private const string VersionSeparator = "v";

        /// <summary>
        /// True when <paramref name="keyRef"/> is exactly the store slot <see cref="StoreKeyFor"/>
        /// gives version N&gt;=2 of a shorter key-ref: a non-blank <paramref name="baseKeyRef"/>,
        /// then <c>v</c>, then N rendered as invariant digits (no sign, no leading zero). Using
        /// both key-refs would share one wrapped DEK and one wrap AAD, and the shorter key-ref
        /// would report a version it never rotated to.
        /// </summary>
        internal static bool IsVersionSlotOfAnotherKeyRef(string keyRef, out string baseKeyRef, out int version)
        {
            baseKeyRef = string.Empty;
            version = 0;
            var separatorAt = keyRef.LastIndexOf(VersionSeparator, StringComparison.Ordinal);
            if (separatorAt <= 0)
                return false;
            var digits = keyRef[(separatorAt + VersionSeparator.Length)..];
            if (!int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                || n < 2
                || !string.Equals(digits, n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
                return false;
            var candidate = keyRef[..separatorAt];
            if (string.IsNullOrWhiteSpace(candidate))
                return false;
            baseKeyRef = candidate;
            version = n;
            return true;
        }

        /// <summary>The refusal text for a key-ref that <see cref="IsVersionSlotOfAnotherKeyRef"/> matches.</summary>
        internal static string VersionSlotCollisionMessage(string keyRef, string baseKeyRef, int version)
            => $"key-ref '{keyRef}' is the stored slot of DEK version {version} of key-ref '{baseKeyRef}', " +
               "so the two would share one data-encryption key; choose a key-ref that does not end in 'v' " +
               "followed by a number of 2 or more";

        /// <summary>
        /// Validates a key-ref at every manager entry point: non-blank, and not another
        /// key-ref's version slot (<see cref="IsVersionSlotOfAnotherKeyRef"/>).
        /// </summary>
        private static void ThrowIfInvalidKeyRef(string keyRef)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(keyRef);
            if (IsVersionSlotOfAnotherKeyRef(keyRef, out var baseKeyRef, out var version))
                throw new ArgumentException(VersionSlotCollisionMessage(keyRef, baseKeyRef, version), nameof(keyRef));
        }

        /// <summary>
        /// Returns the 32-byte plaintext DEK for <paramref name="keyRef"/>'s ORIGINAL
        /// (version 1 / unversioned) slot, unwrapping — or generating + wrapping on first
        /// use — as needed. This is the DEK legacy (unversioned-format) ciphertext was
        /// written under. The returned array is a copy the caller may use freely.
        /// </summary>
        public ValueTask<byte[]> GetDataKeyAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            ThrowIfInvalidKeyRef(keyRef);
            return ResolveDekAsync(keyRef, 1, DekCreation.FirstVersion, cancellationToken);
        }

        /// <summary>
        /// Returns the 32-byte plaintext DEK for a SPECIFIC <paramref name="version"/> of
        /// <paramref name="keyRef"/> — the version-directed resolution a value written under an
        /// old DEK needs to decrypt after rotation. Version 1 is the original/unversioned slot;
        /// higher versions are created only by <see cref="RotateAsync"/>, so asking for one that is
        /// not stored is refused.
        /// </summary>
        public ValueTask<byte[]> GetDataKeyAsync(string keyRef, int version, CancellationToken cancellationToken = default)
        {
            ThrowIfInvalidKeyRef(keyRef);
            if (version < 1)
                throw new ArgumentOutOfRangeException(nameof(version), version, "DEK version must be >= 1.");
            return ResolveDekAsync(keyRef, version, version == 1 ? DekCreation.FirstVersion : DekCreation.Never, cancellationToken);
        }

        /// <summary>
        /// Returns the current (highest) DEK version for <paramref name="keyRef"/>, the version new
        /// writes must encrypt under, generating version 1 when no version is stored. Refuses when a
        /// version below the highest is missing: writing on under an older version would hide the
        /// loss, and rotating would mint the lost version a second time.
        /// </summary>
        public async ValueTask<int> GetCurrentVersionAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            ThrowIfInvalidKeyRef(keyRef);
            var versions = await StoredVersionsAsync(keyRef, cancellationToken);
            if (FirstMissing(versions) is { } missing)
                throw MissingVersion(keyRef, missing, versions.Last());
            // Version 1 must open even when it is not the newest: the blind index derives from it.
            await ResolveDekAsync(keyRef, 1, DekCreation.FirstVersion, cancellationToken);
            return Math.Max(1, versions.LastOrDefault());
        }

        /// <summary>
        /// How many slots past the first missing version are read in a store that cannot list its
        /// keys (<see cref="IDataEncryptionKeyStore.ListAsync"/>).
        /// </summary>
        internal const int UnlistedLookahead = 3;

        // The highest version of a key-ref after which UnlistedLookahead slots were found empty.
        // Rotation mints one version at a time, so those slots need no second look.
        private readonly ConcurrentDictionary<string, int> _verifiedEnd = new(StringComparer.Ordinal);

        /// <summary>
        /// The versions of <paramref name="keyRef"/> that exist, ascending: stored ones, and those
        /// this process already unwrapped (a version stays usable here after its file is lost).
        /// </summary>
        private async ValueTask<IReadOnlyList<int>> StoredVersionsAsync(string keyRef, CancellationToken cancellationToken)
        {
            var versions = new SortedSet<int>();
            foreach (var storeKey in _dekCache.Keys)
                if (TryGetVersion(storeKey, keyRef, out var cached))
                    versions.Add(cached);

            if (await GuardedAsync(keyRef, () => _store.ListAsync(keyRef, cancellationToken)) is { } listed)
            {
                foreach (var storeKey in listed)
                    if (TryGetVersion(storeKey, keyRef, out var stored))
                        versions.Add(stored);
                // A listing taken while another process stores a first key and rotates it may show
                // the second without the first. Only a slot that also loads as absent is missing.
                while (FirstMissing(versions.ToList()) is { } gap && await ExistsAsync(keyRef, gap, cancellationToken))
                    versions.Add(gap);
                return versions.ToList();
            }

            var end = 0;
            while (versions.Contains(end + 1) || await ExistsAsync(keyRef, end + 1, cancellationToken))
                versions.Add(++end);
            if (_verifiedEnd.TryGetValue(keyRef, out var verified) && verified == end)
                return versions.ToList();
            for (var version = end + 2; version <= end + 1 + UnlistedLookahead; version++)
                if (await ExistsAsync(keyRef, version, cancellationToken))
                    versions.Add(version);
            if (FirstMissing(versions.ToList()) is null)
                _verifiedEnd[keyRef] = end;
            return versions.ToList();
        }

        private async ValueTask<bool> ExistsAsync(string keyRef, int version, CancellationToken cancellationToken)
        {
            var storeKey = StoreKeyFor(keyRef, version);
            return await GuardedAsync(storeKey, () => _store.LoadAsync(storeKey, cancellationToken)) is not null;
        }

        /// <summary>The version of <paramref name="keyRef"/> that <paramref name="storeKey"/> holds, if it holds one.</summary>
        private static bool TryGetVersion(string storeKey, string keyRef, out int version)
        {
            version = 1;
            return string.Equals(storeKey, keyRef, StringComparison.Ordinal)
                || (IsVersionSlotOfAnotherKeyRef(storeKey, out var baseKeyRef, out version)
                    && string.Equals(baseKeyRef, keyRef, StringComparison.Ordinal));
        }

        /// <summary>The lowest version missing below the highest of <paramref name="versions"/> (ascending), or null.</summary>
        private static int? FirstMissing(IReadOnlyList<int> versions)
        {
            for (var i = 0; i < versions.Count; i++)
                if (versions[i] != i + 1)
                    return i + 1;
            return null;
        }

        /// <summary>
        /// Rotates <paramref name="keyRef"/>: generates a fresh DEK as a NEW higher version and
        /// makes it the current version for writes, WITHOUT touching any prior version — every
        /// old DEK stays durably resolvable so values already written under it still decrypt.
        /// Returns the new current version. Idempotent under a concurrent race: two rotations
        /// computing the same next version converge on one persisted DEK (first-writer-wins).
        /// </summary>
        public async ValueTask<int> RotateAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            ThrowIfInvalidKeyRef(keyRef);
            var next = await GetCurrentVersionAsync(keyRef, cancellationToken) + 1;
            // Materialize (generate + persist) the new version's slot so GetCurrentVersionAsync
            // sees it as the new highest. Resolution is first-writer-wins, so a lost race adopts
            // the winner's DEK rather than orphaning data.
            await ResolveDekAsync(keyRef, next, DekCreation.Rotation, cancellationToken);
            return next;
        }

        /// <summary>
        /// Brings every stored DEK version of each key-ref into the in-process cache, so the
        /// synchronous per-row read paths
        /// (<see cref="TryGetCachedDataKey"/>, <see cref="GetCachedBlindIndexKey"/>) can run
        /// without I/O. Call it from the async edge of a request before projecting rows. A missing
        /// version is logged and left out: the values written under it read as redacted, while the
        /// others stay readable. A version the root key does not open is refused.
        /// </summary>
        public async ValueTask WarmAsync(IEnumerable<string> keyRefs, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(keyRefs);
            foreach (var keyRef in keyRefs.Distinct(StringComparer.Ordinal))
            {
                ThrowIfInvalidKeyRef(keyRef);
                // A version newer than the cached ones exists only after a rotation, which this
                // process caches as it mints it. Another process's rotation is found by probing
                // the store for the next slot, at most once per VersionProbeInterval per key-ref,
                // so a read request costs no store I/O in the steady state.
                var now = Environment.TickCount64;
                if (_lastVersionProbe.TryGetValue(keyRef, out var probedAt)
                    && now - probedAt < VersionProbeInterval.TotalMilliseconds)
                    continue;

                var versions = await StoredVersionsAsync(keyRef, cancellationToken);
                if (FirstMissing(versions) is { } missing)
                    _ = MissingVersion(keyRef, missing, versions.Last()); // logs it
                if (versions.Count == 0)
                    await ResolveDekAsync(keyRef, 1, DekCreation.FirstVersion, cancellationToken);
                foreach (var version in versions)
                    await ResolveDekAsync(keyRef, version, DekCreation.Never, cancellationToken);
                _lastVersionProbe[keyRef] = now;
            }
        }

        /// <summary>
        /// How long <see cref="WarmAsync"/> trusts the cached versions of a key-ref before it
        /// probes the store again for a version another process minted. A value written under
        /// such a version reads as redacted until the next probe.
        /// </summary>
        internal static readonly TimeSpan VersionProbeInterval = TimeSpan.FromSeconds(1);

        private readonly ConcurrentDictionary<string, long> _lastVersionProbe = new(StringComparer.Ordinal);

        /// <summary>
        /// The cached DEK for <paramref name="keyRef"/> at <paramref name="version"/> (null =
        /// the original/unversioned slot), without I/O. False when <see cref="WarmAsync"/> has not
        /// brought that version in; the caller treats it as an undecryptable value.
        /// </summary>
        public bool TryGetCachedDataKey(string keyRef, int? version, out byte[] dek)
        {
            ThrowIfInvalidKeyRef(keyRef);
            if (_dekCache.TryGetValue(StoreKeyFor(keyRef, version ?? 1), out var cached))
            {
                dek = (byte[])cached.Clone();
                return true;
            }
            dek = Array.Empty<byte>();
            return false;
        }

        private static string StoreKeyFor(string keyRef, int version)
            => version <= 1 ? keyRef : keyRef + VersionSeparator + version.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>When <see cref="ResolveDekAsync"/> may generate a DEK for an empty slot.</summary>
        private enum DekCreation
        {
            /// <summary>Never: an empty slot is a lost or unknown version.</summary>
            Never,

            /// <summary>Only when the key-ref has no other version: its first use.</summary>
            FirstVersion,

            /// <summary><see cref="RotateAsync"/> mints the version after the current one.</summary>
            Rotation,
        }

        /// <summary>
        /// Resolves the DEK of one version of a key-ref: unwraps the stored one, or generates, wraps
        /// and persists one when <paramref name="creation"/> allows it. The store key doubles as the
        /// wrap AAD, so a wrapped DEK cannot be relocated to another key-ref OR another version.
        /// Cached in memory per store key.
        /// </summary>
        private async ValueTask<byte[]> ResolveDekAsync(string keyRef, int version, DekCreation creation, CancellationToken cancellationToken)
        {
            var storeKey = StoreKeyFor(keyRef, version);
            if (_dekCache.TryGetValue(storeKey, out var cached))
                return (byte[])cached.Clone();

            // Serialize the load-or-generate so two concurrent first-uses of the same
            // store key cannot each generate (and store) a different DEK — that would
            // orphan data encrypted under the loser's key.
            await _generateLock.WaitAsync(cancellationToken);
            try
            {
                if (_dekCache.TryGetValue(storeKey, out cached))
                    return (byte[])cached.Clone();

                var rootKey = _rootKeys.GetRootKey();
                var wrapped = await GuardedAsync(storeKey, () => _store.LoadAsync(storeKey, cancellationToken));
                if (wrapped is null)
                {
                    var stored = creation == DekCreation.Rotation
                        ? Array.Empty<int>()
                        : await StoredVersionsAsync(keyRef, cancellationToken);
                    // A new DEK in a lost slot would not open what the lost one encrypted, and a
                    // new version 1 would derive another blind-index key, so lookups would find
                    // nothing without saying why.
                    if (stored.Contains(version)) // another process stored it since the load above
                        wrapped = await GuardedAsync(storeKey, () => _store.LoadAsync(storeKey, cancellationToken));
                    else if (creation != DekCreation.Never && stored.Count == 0)
                        wrapped = await GenerateAsync(rootKey, storeKey, cancellationToken);
                    if (wrapped is null)
                        throw MissingVersion(keyRef, version, stored.LastOrDefault());
                }

                var dek = Unwrap(rootKey, wrapped, storeKey);
                _dekCache[storeKey] = dek;
                _unavailable.TryRemove(storeKey, out _);
                return (byte[])dek.Clone();
            }
            finally
            {
                _generateLock.Release();
            }
        }

        // Generate + persist. The store is persist-if-absent (first-writer-wins) for a
        // durable/cross-process backend, so our store call may be a no-op if another manager
        // already won the race. We therefore re-load and adopt the AUTHORITATIVE persisted bytes
        // instead of trusting our own freshly generated DEK: otherwise the losing manager would
        // cache and return a DEK that no writer persisted, orphaning anything it then encrypts.
        // With the in-memory store (store overwrites) the re-load returns exactly what we stored.
        private Task<byte[]> GenerateAsync(byte[] rootKey, string storeKey, CancellationToken cancellationToken)
            => GuardedAsync(storeKey, async () =>
            {
                var justWrapped = Wrap(rootKey, RandomNumberGenerator.GetBytes(FieldCipher.KeySize), storeKey);
                await _store.StoreAsync(storeKey, justWrapped, cancellationToken);
                // A null here means the store failed to persist AND holds nothing — fail fast
                // rather than fall back to our own un-persisted DEK, which would cache a key no
                // writer stored and orphan everything encrypted under it on restart.
                return await _store.LoadAsync(storeKey, cancellationToken)
                    ?? throw new CryptographicException(
                        "The key was not persisted by the key store; refusing to use an unpersisted key " +
                        "that would make encrypted data unrecoverable.");
            });

        // Store keys that could not be used, with when that was last logged. A broken key is hit by
        // every request, so it is logged once per FaultLogInterval, not once per request.
        private readonly ConcurrentDictionary<string, long> _unavailable = new(StringComparer.Ordinal);

        internal static readonly TimeSpan FaultLogInterval = TimeSpan.FromSeconds(30);

        /// <summary>Logs why <paramref name="storeKey"/> cannot be used and returns the wire-safe refusal.</summary>
        private BifrostExecutionError Unavailable(string storeKey, string detail, Exception? cause = null)
        {
            var now = Environment.TickCount64;
            if (!_unavailable.TryGetValue(storeKey, out var loggedAt) || now - loggedAt >= FaultLogInterval.TotalMilliseconds)
            {
                _unavailable[storeKey] = now;
                return DataKeyUnavailable.Fault(detail, cause);
            }
            return DataKeyUnavailable.Refusal();
        }

        private BifrostExecutionError MissingVersion(string keyRef, int version, int highest)
            => Unavailable(StoreKeyFor(keyRef, version),
                $"Data-encryption key '{keyRef}' version {version} is missing from the key store" +
                (highest > version ? $", though version {highest} is there" : "") +
                "; restore it from a backup. No replacement was generated: it could not decrypt what the missing key encrypted.");

        // A store that fails (an unreadable file, a KMS that does not answer) is the server's fault,
        // and its text may name a path.
        private async Task<T> GuardedAsync<T>(string storeKey, Func<ValueTask<T>> read)
        {
            try
            {
                return await read();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Unavailable(storeKey, $"The key store failed for data-encryption key {Describe(storeKey)}.", ex);
            }
        }

        private static string Describe(string storeKey)
            => IsVersionSlotOfAnotherKeyRef(storeKey, out var keyRef, out var version)
                ? $"'{keyRef}' version {version}"
                : $"'{storeKey}' version 1";

        /// <summary>
        /// Derives the per-column blind-index key from the ORIGINAL (version 1) DEK for
        /// <paramref name="keyRef"/> via HKDF-SHA-256, so the deterministic index key is distinct
        /// from the DEK that encrypts the data (compromising one does not reveal the other). Bound
        /// to version 1 deliberately: the blind-index hash must stay STABLE across key rotation so
        /// equality search still matches rows written under different DEK versions.
        ///
        /// <para><paramref name="columnBinding"/> — the stable length-prefixed
        /// (schema, table, column) triple from <see cref="CryptoAad.Build"/> — is folded into the
        /// HKDF <c>info</c> so two columns sharing a key-ref derive DISTINCT index keys. Without it,
        /// equal plaintext in different columns hashes identically: a cross-column equality oracle
        /// (correlate, or test a hidden column against a known value, purely from the visible index).
        /// The binding is column IDENTITY, never row data or DEK version, so the derived key stays
        /// constant across rotation — equality search still matches rows written under earlier DEKs.</para>
        /// </summary>
        public async ValueTask<byte[]> GetBlindIndexKeyAsync(string keyRef, ReadOnlyMemory<byte> columnBinding,
            CancellationToken cancellationToken = default)
            => DeriveBlindIndexKey(await GetDataKeyAsync(keyRef, cancellationToken), columnBinding.Span);

        /// <summary>
        /// <see cref="GetBlindIndexKeyAsync"/> from the cache, for the synchronous query rewrite.
        /// Version 1 never changes once persisted, so one <see cref="WarmAsync"/> per manager
        /// suffices. Throws when the key could not be loaded, or the key-ref was never warmed: no
        /// token can be derived.
        /// </summary>
        public byte[] GetCachedBlindIndexKey(string keyRef, ReadOnlySpan<byte> columnBinding)
        {
            if (!TryGetCachedDataKey(keyRef, null, out var dek))
                throw _unavailable.ContainsKey(keyRef)
                    ? DataKeyUnavailable.Refusal()
                    : new InvalidOperationException(
                        $"The data-encryption key for '{keyRef}' was not loaded before the query rewrite; " +
                        "warm the key manager on the request's async path first.");
            return DeriveBlindIndexKey(dek, columnBinding);
        }

        private static byte[] DeriveBlindIndexKey(byte[] dek, ReadOnlySpan<byte> columnBinding)
        {
            var info = new byte[BlindIndexInfo.Length + columnBinding.Length];
            BlindIndexInfo.CopyTo(info, 0);
            columnBinding.CopyTo(info.AsSpan(BlindIndexInfo.Length));
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, dek, outputLength: 32, info: info);
        }

        private static readonly byte[] BlindIndexInfo = Encoding.UTF8.GetBytes("bifrost-blind-index-v1");

        // Wrap/unwrap use AES-256-GCM with the key-ref bound as AAD. Layout mirrors the
        // field envelope minus the version byte: [nonce:12][tag:16][ciphertext:32].
        private static byte[] Wrap(byte[] rootKey, byte[] dek, string keyRef)
        {
            var aad = Encoding.UTF8.GetBytes(keyRef);
            var nonce = RandomNumberGenerator.GetBytes(FieldCipher.NonceSize);
            var cipher = new byte[dek.Length];
            var tag = new byte[FieldCipher.TagSize];
            using var aes = new AesGcm(rootKey, FieldCipher.TagSize);
            aes.Encrypt(nonce, dek, cipher, tag, aad);

            var wrapped = new byte[FieldCipher.NonceSize + FieldCipher.TagSize + cipher.Length];
            nonce.CopyTo(wrapped, 0);
            tag.CopyTo(wrapped, FieldCipher.NonceSize);
            cipher.CopyTo(wrapped, FieldCipher.NonceSize + FieldCipher.TagSize);
            return wrapped;
        }

        private byte[] Unwrap(byte[] rootKey, byte[] wrapped, string keyRef)
        {
            if (wrapped.Length != FieldCipher.NonceSize + FieldCipher.TagSize + FieldCipher.KeySize)
                throw Unavailable(keyRef, $"The stored data-encryption key {Describe(keyRef)} is corrupt: it has the wrong length ({wrapped.Length} bytes).");

            var aad = Encoding.UTF8.GetBytes(keyRef);
            var nonce = wrapped.AsSpan(0, FieldCipher.NonceSize);
            var tag = wrapped.AsSpan(FieldCipher.NonceSize, FieldCipher.TagSize);
            var cipher = wrapped.AsSpan(FieldCipher.NonceSize + FieldCipher.TagSize);
            var dek = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(rootKey, FieldCipher.TagSize);
                aes.Decrypt(nonce, cipher, tag, dek, aad);
            }
            catch (CryptographicException ex)
            {
                throw Unavailable(keyRef,
                    $"The root key does not open data-encryption key {Describe(keyRef)}: the configured root key is " +
                    "not the one that wrapped it, or the stored key was changed.", ex);
            }
            return dek;
        }
    }
}
