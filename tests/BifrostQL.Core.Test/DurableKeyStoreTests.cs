using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Crypto;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// Coverage for durable DEK persistence: the manager re-Load convergence fix and the
/// file-backed <see cref="FileDataEncryptionKeyStore"/> (persist-if-absent, at-rest
/// wrapped-only, crash-safe atomic first-writer-wins). These pin the security property
/// that concurrent first-uses of a key-ref across processes converge on ONE DEK, so no
/// caller ever encrypts data under a DEK that will be orphaned by another writer.
/// </summary>
public class DurableKeyStoreTests
{
    private static byte[] Key(byte seed)
    {
        var k = new byte[FieldCipher.KeySize];
        Array.Fill(k, seed);
        return k;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bifrost-dek-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// A store that simulates a LOST persist-if-absent race: the first Load sees an empty
    /// store (so the manager generates), Store is a no-op (a prior writer already won), and
    /// the re-Load returns the pre-seeded winner. Without the manager re-Load-and-adopt fix
    /// the manager would cache and return its own freshly generated DEK (the orphaning bug).
    /// </summary>
    private sealed class LostRaceStore : IDataEncryptionKeyStore
    {
        private readonly string _keyRef;
        private readonly byte[] _winner;
        private bool _raceLost;

        public LostRaceStore(string keyRef, byte[] winner) => (_keyRef, _winner) = (keyRef, winner);

        public ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            if (keyRef != _keyRef) return ValueTask.FromResult<byte[]?>(null);
            if (!_raceLost) return ValueTask.FromResult<byte[]?>(null);
            return ValueTask.FromResult<byte[]?>((byte[])_winner.Clone());
        }

        // persist-if-absent: the winner persisted first, so ours is dropped.
        public ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
        {
            _raceLost = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A store whose load is in flight until the test releases it — a database or KMS round
    /// trip. The manager must await it, never park the calling thread on it.
    /// </summary>
    private sealed class GatedLoadStore : IDataEncryptionKeyStore
    {
        private readonly InMemoryDataEncryptionKeyStore _inner = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ReceivedToken { get; private set; }

        public async ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
        {
            ReceivedToken = cancellationToken;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return await _inner.LoadAsync(keyRef, cancellationToken);
        }

        public ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
            => _inner.StoreAsync(keyRef, wrappedDek, cancellationToken);
    }

    // The DEK path used to read the key store with synchronous file I/O from inside async
    // resolvers. Now the manager awaits the store end to end and forwards the caller's token,
    // so a slow store costs a pending task, not a blocked thread-pool thread.
    [Fact]
    public async Task GetDataKeyAsync_AwaitsTheStoreLoad_InsteadOfBlockingTheCaller()
    {
        var store = new GatedLoadStore();
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(5)), store);
        using var call = new CancellationTokenSource();
        var returned = new TaskCompletionSource<Task<byte[]>>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start the call on its own thread so a blocking manager cannot hang the test itself.
        _ = Task.Run(() => returned.TrySetResult(manager.GetDataKeyAsync("config:pii", call.Token).AsTask()));
        try
        {
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var pending = await returned.Task.WaitAsync(TimeSpan.FromSeconds(10));

            pending.IsCompleted.Should().BeFalse("the store load is still in flight");
            store.ReceivedToken.Should().Be(call.Token, "the caller's cancellation reaches the store");

            store.Release.SetResult();
            (await pending.WaitAsync(TimeSpan.FromSeconds(30))).Should().HaveCount(FieldCipher.KeySize);
        }
        finally
        {
            store.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task GetDataKey_LostStoreRace_AdoptsPersistedWinnerDek()
    {
        var root = Key(7);
        const string keyRef = "config:pii";

        // Produce a real wrapped winner DEK via a manager over an in-memory store.
        var winnerStore = new InMemoryDataEncryptionKeyStore();
        var winnerDek = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), winnerStore).GetDataKeyAsync(keyRef));
        var winnerWrapped = (await winnerStore.LoadAsync(keyRef))!;

        // A manager that loses the persist race must still return the persisted winner DEK.
        var loser = new EnvelopeKeyManager(new ConfigRootKeyProvider(root), new LostRaceStore(keyRef, winnerWrapped));
        var loserDek = (await loser.GetDataKeyAsync(keyRef));

        loserDek.Should().Equal(winnerDek);
    }

    /// <summary>
    /// A store that accepts Store but persists NOTHING (Load always returns null) models a
    /// genuine persistence failure — disk full, permission denied, a broken durable backend.
    /// The manager must FAIL FAST rather than fall back to its own freshly generated,
    /// unpersisted DEK: caching that key would encrypt data under a key no store holds, which
    /// becomes unrecoverable the moment the in-memory cache is gone (restart). This pins the
    /// "never fallback data" invariant against the exact silent-orphan bug review caught.
    /// </summary>
    private sealed class NonPersistingStore : IDataEncryptionKeyStore
    {
        // never persists, never returns anything
        public ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<byte[]?>(null);
        public ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetDataKey_StoreSilentlyPersistsNothing_FailsFast_NoUnpersistedDek()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new NonPersistingStore());

        // Must throw — never return a DEK the store did not persist.
        Func<Task> act = async () => await manager.GetDataKeyAsync("config:pii");

        await act.Should().ThrowAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(
            "a DEK the store failed to persist would orphan all data encrypted under it on restart");
    }

    [Fact]
    public async Task FileStore_PersistsWrappedBytesVerbatim_PlaintextDekNeverAtRest()
    {
        var dir = TempDir();
        try
        {
            var root = Key(3);
            const string keyRef = "config:pii";

            // Wrap a known plaintext DEK using a manager over an in-memory store, then
            // persist those exact wrapped bytes via the file store.
            var stage = new InMemoryDataEncryptionKeyStore();
            var plaintextDek = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), stage).GetDataKeyAsync(keyRef));
            var wrapped = (await stage.LoadAsync(keyRef))!;

            var store = new FileDataEncryptionKeyStore(dir);
            await store.StoreAsync(keyRef, wrapped);

            // Exactly one file was written and it holds the wrapped bytes verbatim.
            var files = Directory.GetFiles(dir);
            files.Should().HaveCount(1);
            var atRest = File.ReadAllBytes(files[0]);
            atRest.Should().Equal(wrapped);

            // The plaintext DEK must never appear at rest.
            Contains(atRest, plaintextDek).Should().BeFalse("the plaintext DEK must not exist at rest");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FileStore_SurvivesRestart_FreshInstanceLoadsAndUnwraps()
    {
        var dir = TempDir();
        try
        {
            var root = Key(4);
            const string keyRef = "config:pii";

            var stage = new InMemoryDataEncryptionKeyStore();
            var originalDek = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), stage).GetDataKeyAsync(keyRef));
            var wrapped = (await stage.LoadAsync(keyRef))!;

            await new FileDataEncryptionKeyStore(dir).StoreAsync(keyRef, wrapped);

            // A FRESH store over the SAME directory (simulated restart) returns the same bytes.
            var reopened = new FileDataEncryptionKeyStore(dir);
            (await reopened.LoadAsync(keyRef)).Should().Equal(wrapped);

            // And a manager over the reopened store unwraps to the original plaintext DEK.
            var dek = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), reopened).GetDataKeyAsync(keyRef));
            dek.Should().Equal(originalDek);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FileStore_Load_ReturnsNull_WhenAbsent()
    {
        var dir = TempDir();
        try
        {
            (await new FileDataEncryptionKeyStore(dir).LoadAsync("config:missing")).Should().BeNull();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FileStore_Store_IsFirstWriterWins_DoesNotClobber()
    {
        var dir = TempDir();
        try
        {
            const string keyRef = "config:pii";
            var wrappedA = MakeWrappedBytes(0xA1);
            var wrappedB = MakeWrappedBytes(0xB2);

            var store = new FileDataEncryptionKeyStore(dir);
            await store.StoreAsync(keyRef, wrappedA);
            await store.StoreAsync(keyRef, wrappedB); // must NOT replace wrappedA

            (await store.LoadAsync(keyRef)).Should().Equal(wrappedA);
            Directory.GetFiles(dir).Should().HaveCount(1, "no temp file should be left behind");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task FileStore_ArbitraryKeyRef_CannotEscapeDirectory_OrCollide()
    {
        var dir = TempDir();
        try
        {
            var store = new FileDataEncryptionKeyStore(dir);
            var a = MakeWrappedBytes(0x11);
            var b = MakeWrappedBytes(0x22);

            // Path-hostile key-refs with dots/slashes must stay inside the directory and
            // must not collide with each other.
            await store.StoreAsync("../escape:pii", a);
            await store.StoreAsync("config:../../etc/passwd", b);

            Directory.GetFiles(dir).Should().HaveCount(2);
            (await store.LoadAsync("../escape:pii")).Should().Equal(a);
            (await store.LoadAsync("config:../../etc/passwd")).Should().Equal(b);
            // Nothing was written outside the directory.
            Directory.GetFiles(dir).All(f => Path.GetDirectoryName(f) == dir.TrimEnd(Path.DirectorySeparatorChar)
                                             || Path.GetFullPath(Path.GetDirectoryName(f)!) == Path.GetFullPath(dir))
                     .Should().BeTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ConcurrentGetDataKey_AcrossManagers_OneStore_ConvergeOnOneDek()
    {
        var dir = TempDir();
        try
        {
            var root = Key(5);
            const string keyRef = "config:pii";
            const int n = 16;

            // ONE durable store shared by N independent managers (each its own cache + lock).
            var store = new FileDataEncryptionKeyStore(dir);

            var tasks = Enumerable.Range(0, n).Select(_ => Task.Run(async () =>
                await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), store).GetDataKeyAsync(keyRef))).ToArray();
            var deks = await Task.WhenAll(tasks);

            // Every returned DEK is byte-identical: the persist-if-absent store picks one
            // winner and the manager re-Load fix makes every loser adopt it.
            foreach (var dek in deks)
                dek.Should().Equal(deks[0]);

            // Exactly one wrapped DEK is persisted.
            Directory.GetFiles(dir).Should().HaveCount(1);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // A well-formed wrapped-DEK-shaped byte blob ([nonce:12][tag:16][ciphertext:32]) for
    // no-clobber / encoding tests that don't need real cryptographic content.
    private static byte[] MakeWrappedBytes(byte seed)
    {
        var b = new byte[FieldCipher.NonceSize + FieldCipher.TagSize + FieldCipher.KeySize];
        Array.Fill(b, seed);
        return b;
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return false;
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
}
