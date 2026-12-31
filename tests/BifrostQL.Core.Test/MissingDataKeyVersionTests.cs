using BifrostQL.Core.Crypto;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Test;

/// <summary>
/// A lost data-encryption key version is refused, never replaced: a new version 1 would derive
/// another blind-index key, so lookups would find nothing, and writing on under an older version
/// would hide that a newer one is gone. Only the very first use of a key-ref makes a key.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class MissingDataKeyVersionTests : IDisposable
{
    private const string KeyRef = "config:pii";
    private readonly string _dir = Directory.CreateTempSubdirectory("bifrost-key-versions-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>A store that implements only load and store, as one written before listing existed.</summary>
    private sealed class LoadOnlyStore(IDataEncryptionKeyStore inner) : IDataEncryptionKeyStore
    {
        public ValueTask<byte[]?> LoadAsync(string keyRef, CancellationToken cancellationToken = default)
            => inner.LoadAsync(keyRef, cancellationToken);

        public ValueTask StoreAsync(string keyRef, byte[] wrappedDek, CancellationToken cancellationToken = default)
            => inner.StoreAsync(keyRef, wrappedDek, cancellationToken);
    }

    /// <summary>A manager as a restarted process has it: nothing cached, the same root key and directory.</summary>
    private EnvelopeKeyManager Restart(bool listing = true)
    {
        IDataEncryptionKeyStore store = new FileDataEncryptionKeyStore(_dir);
        return new EnvelopeKeyManager(new ConfigRootKeyProvider(Enumerable.Repeat((byte)5, 32).ToArray()),
            listing ? store : new LoadOnlyStore(store));
    }

    private string PathOf(string storeKey)
        => Path.Combine(_dir, Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(storeKey)).ToLowerInvariant());

    private async Task RotateToThreeAsync()
    {
        var manager = Restart();
        await manager.RotateAsync(KeyRef);
        (await manager.RotateAsync(KeyRef)).Should().Be(3);
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "an operator's file is not a key");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Version1Missing_IsRefused_NotReplaced(bool listing)
    {
        await RotateToThreeAsync();
        File.Delete(PathOf(KeyRef));
        using var log = new ErrorSinkCapture();

        await RefusedAsync(async () => await Restart(listing).GetDataKeyAsync(KeyRef));
        await RefusedAsync(async () => await Restart(listing).GetCurrentVersionAsync(KeyRef));
        await RefusedAsync(async () => await Restart(listing).GetBlindIndexKeyAsync(KeyRef, "column"u8.ToArray()));
        await RefusedAsync(async () => await Restart(listing).RotateAsync(KeyRef));

        File.Exists(PathOf(KeyRef)).Should().BeFalse("a new random version 1 could not open what the lost one encrypted");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error
            && e.Message.Contains($"'{KeyRef}' version 1 is missing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MiddleVersionMissing_NewWritesAreRefused_NotMadeUnderAnOlderKey(bool listing)
    {
        await RotateToThreeAsync();
        File.Delete(PathOf(KeyRef + "v2"));
        using var log = new ErrorSinkCapture();

        await RefusedAsync(async () => await Restart(listing).GetCurrentVersionAsync(KeyRef));
        await RefusedAsync(async () => await Restart(listing).RotateAsync(KeyRef));
        await RefusedAsync(async () => await Restart(listing).GetDataKeyAsync(KeyRef, 2));

        File.Exists(PathOf(KeyRef + "v2")).Should().BeFalse();
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error
            && e.Message.Contains($"'{KeyRef}' version 2 is missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MiddleVersionMissing_TheOtherVersionsStillLoadForReads()
    {
        await RotateToThreeAsync();
        File.Delete(PathOf(KeyRef + "v2"));
        var manager = Restart();

        await manager.WarmAsync(new[] { KeyRef });

        manager.TryGetCachedDataKey(KeyRef, 1, out _).Should().BeTrue();
        manager.TryGetCachedDataKey(KeyRef, 2, out _).Should().BeFalse("that key is lost, so its values read as redacted");
        manager.TryGetCachedDataKey(KeyRef, 3, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstUse_StillMakesVersion1_AndRotationTheNext(bool listing)
    {
        // Another key-ref whose name starts with this one is not a version of it.
        await Restart(listing).RotateAsync(KeyRef + "-other");

        (await Restart(listing).GetCurrentVersionAsync(KeyRef)).Should().Be(1);
        File.Exists(PathOf(KeyRef)).Should().BeTrue();
        (await Restart(listing).RotateAsync(KeyRef)).Should().Be(2);
        (await Restart(listing).GetCurrentVersionAsync(KeyRef)).Should().Be(2, "control: complete versions are served after a restart");
    }

    [Fact]
    public async Task ARestoredKeyFile_IsUsedAgain_WithoutARestart()
    {
        await RotateToThreeAsync();
        var bytes = File.ReadAllBytes(PathOf(KeyRef));
        File.Delete(PathOf(KeyRef));
        var manager = Restart();
        await RefusedAsync(async () => await manager.GetCurrentVersionAsync(KeyRef));

        File.WriteAllBytes(PathOf(KeyRef), bytes);

        (await manager.GetCurrentVersionAsync(KeyRef)).Should().Be(3);
    }

    private static async Task RefusedAsync(Func<Task> act)
    {
        var refusal = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        refusal.Message.Should().NotContain(KeyRef, "the answer names no key");
        refusal.InnerException.Should().BeNull("GraphQL lists the codes of inner exceptions on the wire");
    }
}
