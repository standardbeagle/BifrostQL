using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// Unit coverage for the Crypto slice-1 primitives: key-ref parsing, AES-256-GCM
/// field encryption with cell-binding AAD, the blind-index HMAC, and the envelope
/// key manager (root-key wrapping of DEKs). These are the foundation the encrypt-on
/// -write transformer (slice 2) builds on, so their security properties are pinned
/// here: tamper/AAD/wrong-key must fail, and equal plaintexts must not produce equal
/// ciphertext.
/// </summary>
public class CryptoPrimitivesTests
{
    private static byte[] Key(byte seed)
    {
        var k = new byte[FieldCipher.KeySize];
        Array.Fill(k, seed);
        return k;
    }

    private static byte[] Aad(string s) => Encoding.UTF8.GetBytes(s);

    [Theory]
    [InlineData("kms:pii", "kms", "pii")]
    [InlineData("config:customer-data", "config", "customer-data")]
    [InlineData("  kms : pii ", "kms", "pii")] // trimmed
    public void KeyRef_TryParse_Valid(string raw, string provider, string id)
    {
        KeyRef.TryParse(raw, out var kr).Should().BeTrue();
        kr.Provider.Should().Be(provider);
        kr.Id.Should().Be(id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pii")]              // no provider
    [InlineData("vault:pii")]        // unknown provider
    [InlineData("kms:")]             // empty id
    [InlineData(":pii")]             // empty provider
    [InlineData("config:piiv2")]     // is config:pii's DEK version-2 store slot
    [InlineData("kms:ssnv10")]       // is kms:ssn's DEK version-10 store slot
    public void KeyRef_TryParse_Invalid(string? raw)
        => KeyRef.TryParse(raw, out _).Should().BeFalse();

    [Fact]
    public void FieldCipher_RoundTrips_WithMatchingKeyAndAad()
    {
        var dek = Key(1);
        var aad = CryptoAad.Build("dbo", "customers", "ssn");

        var envelope = FieldCipher.Encrypt(dek, "123-45-6789", aad);
        FieldCipher.Decrypt(dek, envelope, aad).Should().Be("123-45-6789");
    }

    [Fact]
    public void FieldCipher_EqualPlaintexts_ProduceDifferentCiphertext()
    {
        // Random nonce per call ⇒ non-deterministic ciphertext (no equality oracle).
        var dek = Key(1);
        var aad = Aad("a");
        FieldCipher.Encrypt(dek, "same", aad).Should().NotBe(FieldCipher.Encrypt(dek, "same", aad));
    }

    [Fact]
    public void FieldCipher_WrongKey_FailsAuthentication()
    {
        var aad = Aad("a");
        var envelope = FieldCipher.Encrypt(Key(1), "secret", aad);
        var act = () => FieldCipher.Decrypt(Key(2), envelope, aad);
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void FieldCipher_WrongAad_FailsAuthentication()
    {
        // A ciphertext copy-pasted into another column (different AAD) will not decrypt.
        var dek = Key(1);
        var envelope = FieldCipher.Encrypt(dek, "secret", CryptoAad.Build("dbo", "customers", "ssn"));
        var act = () => FieldCipher.Decrypt(dek, envelope, CryptoAad.Build("dbo", "customers", "dob"));
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void FieldCipher_TamperedCiphertext_FailsAuthentication()
    {
        var dek = Key(1);
        var aad = Aad("a");
        var envelope = FieldCipher.Encrypt(dek, "secret", aad);
        var bytes = Convert.FromBase64String(envelope);
        bytes[^1] ^= 0xFF; // flip a ciphertext byte
        var act = () => FieldCipher.Decrypt(dek, Convert.ToBase64String(bytes), aad);
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void FieldCipher_RejectsWrongSizedKey()
    {
        var act = () => FieldCipher.Encrypt(new byte[16], "x", Aad("a"));
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BlindIndex_IsDeterministic_AndKeySensitive()
    {
        var k1 = Key(1);
        var k2 = Key(2);
        var a = BlindIndexComputer.Compute(k1, "alice@example.com");
        var b = BlindIndexComputer.Compute(k1, "alice@example.com");
        var c = BlindIndexComputer.Compute(k2, "alice@example.com");

        a.Should().Be(b, "the same key + value always yields the same index (so equality search works)");
        a.Should().NotBe(c, "a different index key yields a different hash");
        a.Should().MatchRegex("^[0-9a-f]{64}$", "HMAC-SHA-256 hex");
    }

    [Fact]
    public async Task EnvelopeKeyManager_GeneratesWrapsAndUnwraps_StableDek()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());

        var first = (await manager.GetDataKeyAsync("config:pii"));
        var second = (await manager.GetDataKeyAsync("config:pii"));

        first.Should().HaveCount(FieldCipher.KeySize);
        second.Should().Equal(first, "the same key-ref resolves to the same DEK across calls");
    }

    [Fact]
    public async Task EnvelopeKeyManager_WrappedDek_UnwrapsAcrossManagerInstances_SameRoot()
    {
        var store = new InMemoryDataEncryptionKeyStore();
        var root = Key(9);
        var dek1 = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), store).GetDataKeyAsync("config:pii"));
        // A fresh manager over the same store + root must unwrap the persisted DEK.
        var dek2 = (await new EnvelopeKeyManager(new ConfigRootKeyProvider(root), store).GetDataKeyAsync("config:pii"));
        dek2.Should().Equal(dek1);
    }

    [Fact]
    public async Task EnvelopeKeyManager_WrongRootKey_FailsToUnwrap()
    {
        var store = new InMemoryDataEncryptionKeyStore();
        await new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), store).GetDataKeyAsync("config:pii");

        Func<Task> act = async () => await new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(8)), store).GetDataKeyAsync("config:pii");
        (await act.Should().ThrowAsync<BifrostExecutionError>("a different root key cannot unwrap the DEK"))
            .Which.Message.Should().NotContain("config:pii");
    }

    [Fact]
    public async Task EnvelopeKeyManager_DistinctKeyRefs_HaveDistinctDeks()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        (await manager.GetDataKeyAsync("config:pii")).Should().NotEqual((await manager.GetDataKeyAsync("config:hr")));
    }

    [Fact]
    public async Task EnvelopeKeyManager_BlindIndexKey_IsDerived_DistinctFromDek()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        var binding = CryptoAad.Build("main", "people", "ssn");
        var dek = (await manager.GetDataKeyAsync("config:pii"));
        var idx = (await manager.GetBlindIndexKeyAsync("config:pii", binding));

        idx.Should().HaveCount(32);
        idx.Should().NotEqual(dek, "the blind-index key is HKDF-derived, not the DEK itself");
        (await manager.GetBlindIndexKeyAsync("config:pii", binding)).Should().Equal(idx, "derivation is deterministic");
    }

    [Fact]
    public async Task EnvelopeKeyManager_BlindIndexKey_DiffersPerColumn_UnderTheSameKeyRef()
    {
        // Two columns SHARING a key-ref must derive DISTINCT blind-index keys, or equal plaintext
        // in different columns hashes identically — a cross-column equality oracle (correlate, or
        // test a hidden column against a known value, from the visible index alone). The column
        // binding (schema, table, column) is folded into the derivation to break the collision.
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());

        var ssn = (await manager.GetBlindIndexKeyAsync("config:pii", CryptoAad.Build("main", "people", "ssn")));
        var dob = (await manager.GetBlindIndexKeyAsync("config:pii", CryptoAad.Build("main", "people", "dob")));
        var ssnOtherTable = (await manager.GetBlindIndexKeyAsync("config:pii", CryptoAad.Build("main", "staff", "ssn")));

        ssn.Should().NotEqual(dob, "a different column under the same key-ref gets a different index key");
        ssn.Should().NotEqual(ssnOtherTable, "the same column name in another table is a distinct binding");
    }

    [Fact]
    public void ConfigRootKeyProvider_RejectsWrongSizedKey()
    {
        var act = () => new ConfigRootKeyProvider(new byte[16]);
        act.Should().Throw<ArgumentException>();
    }

    // ---- Key rotation: version-in-ciphertext + version-directed decrypt ----

    [Fact]
    public void FieldCipher_Versioned_CarriesKeyVersion_AndRoundTrips()
    {
        var dek = Key(1);
        var aad = CryptoAad.Build("dbo", "customers", "ssn");

        var envelope = FieldCipher.Encrypt(dek, "123-45-6789", aad, keyVersion: 7);

        FieldCipher.PeekKeyVersion(envelope).Should().Be(7, "the key version travels with the ciphertext");
        FieldCipher.Decrypt(dek, envelope, aad).Should().Be("123-45-6789");
    }

    [Fact]
    public void FieldCipher_LegacyEnvelope_HasNoKeyVersion_AndStillDecrypts()
    {
        // A value written by the pre-rotation (legacy-format) code path must still decrypt.
        var dek = Key(1);
        var aad = CryptoAad.Build("dbo", "customers", "ssn");

        var legacy = FieldCipher.Encrypt(dek, "legacy-secret", aad); // 3-arg = legacy format

        FieldCipher.PeekKeyVersion(legacy).Should().BeNull("legacy envelopes carry no embedded key version");
        FieldCipher.Decrypt(dek, legacy, aad).Should().Be("legacy-secret");
    }

    [Fact]
    public void FieldCipher_Versioned_RejectsZeroKeyVersion()
    {
        var act = () => FieldCipher.Encrypt(Key(1), "x", Aad("a"), keyVersion: 0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task EnvelopeKeyManager_FreshKeyRef_IsVersionOne()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        (await manager.GetCurrentVersionAsync("config:pii")).Should().Be(1, "a never-rotated key-ref is version 1");
    }

    [Fact]
    public async Task EnvelopeKeyManager_Rotate_MintsHigherVersion_KeepingOldResolvable()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        var v1Dek = (await manager.GetDataKeyAsync("config:pii", 1));

        var newVersion = (await manager.RotateAsync("config:pii"));

        newVersion.Should().Be(2);
        (await manager.GetCurrentVersionAsync("config:pii")).Should().Be(2, "rotation makes the new version current for writes");
        (await manager.GetDataKeyAsync("config:pii", 1)).Should().Equal(v1Dek, "the old DEK stays durably resolvable for reads");
        (await manager.GetDataKeyAsync("config:pii", 2)).Should().NotEqual(v1Dek, "the new version is a fresh, distinct DEK");
    }

    [Fact]
    public async Task EnvelopeKeyManager_Version1_EqualsUnversionedSlot_ForBackwardCompat()
    {
        // Legacy stored ciphertext resolves via the unversioned slot; version 1 must be that
        // same DEK so pre-rotation data still decrypts.
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        (await manager.GetDataKeyAsync("config:pii", 1)).Should().Equal((await manager.GetDataKeyAsync("config:pii")));
    }

    [Fact]
    public async Task EnvelopeKeyManager_ValueWrittenUnderOldVersion_DecryptsAfterRotation()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        var aad = CryptoAad.Build("dbo", "customers", "ssn");

        // Write under the current (v1) DEK, stamping v1 into the envelope.
        var v1 = (await manager.GetCurrentVersionAsync("config:pii"));
        var envelope = FieldCipher.Encrypt((await manager.GetDataKeyAsync("config:pii", v1)), "old-value", aad, v1);

        // Rotate: current becomes v2, but the envelope still names v1.
        (await manager.RotateAsync("config:pii")).Should().Be(2);

        // Version-directed read: resolve the version named in the envelope, not the current one.
        var version = FieldCipher.PeekKeyVersion(envelope)!.Value;
        FieldCipher.Decrypt((await manager.GetDataKeyAsync("config:pii", version)), envelope, aad)
            .Should().Be("old-value", "an old-DEK value stays decryptable after rotation");
    }

    [Fact]
    public async Task EnvelopeKeyManager_Rotation_PersistsAcrossManagerInstances_SameStore()
    {
        var store = new InMemoryDataEncryptionKeyStore();
        var root = Key(9);
        var m1 = new EnvelopeKeyManager(new ConfigRootKeyProvider(root), store);
        await m1.RotateAsync("config:pii"); // -> v2

        // A fresh manager over the same durable store must see the rotated version and resolve
        // the same v2 DEK — versions are durably resolvable across the sweep / restarts.
        var m2 = new EnvelopeKeyManager(new ConfigRootKeyProvider(root), store);
        (await m2.GetCurrentVersionAsync("config:pii")).Should().Be(2);
        (await m2.GetDataKeyAsync("config:pii", 2)).Should().Equal((await m1.GetDataKeyAsync("config:pii", 2)));
        (await m2.GetDataKeyAsync("config:pii", 1)).Should().Equal((await m1.GetDataKeyAsync("config:pii", 1)));
    }

    // DEK version N>=2 of a key-ref lives at store key keyRef + "v" + N; version 1 lives at the
    // bare key-ref. So the key-ref "config:piiv2" (its v1 slot is "config:piiv2") is the store
    // slot of "config:pii" version 2: the two share one wrapped DEK and one AAD, and
    // "config:pii" reports version 2 without ever being rotated.
    [Fact]
    public async Task EnvelopeKeyManager_KeyRefOccupyingAnotherKeyRefsVersionSlot_IsRefused()
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());

        ArgumentException? refusal = null;
        try { await manager.GetDataKeyAsync("config:piiv2"); }
        catch (ArgumentException ex) { refusal = ex; }

        (await manager.GetCurrentVersionAsync("config:pii")).Should().Be(1,
            "config:pii was never rotated; config:piiv2 must not occupy its version-2 slot");
        refusal.Should().NotBeNull("a key-ref that is another key-ref's version slot is refused");
        refusal!.Message.Should().Contain("config:piiv2").And.Contain("config:pii");
    }

    [Theory]
    [InlineData("config:piiv2")]
    [InlineData("config:piiv10")]
    [InlineData("kms:v7")]
    public async Task EnvelopeKeyManager_EveryEntryPoint_RefusesVersionSlotKeyRef(string keyRef)
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        await FluentActions.Awaiting(async () => await manager.GetDataKeyAsync(keyRef)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(async () => await manager.GetDataKeyAsync(keyRef, 1)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(async () => await manager.GetCurrentVersionAsync(keyRef)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(async () => await manager.RotateAsync(keyRef)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(async () => await manager.WarmAsync(new[] { keyRef })).Should().ThrowAsync<ArgumentException>();
        FluentActions.Invoking(() => manager.TryGetCachedDataKey(keyRef, null, out _)).Should().Throw<ArgumentException>();
    }

    // Only a lowercase 'v' followed by the invariant rendering of an int >= 2 is ever written
    // after a key-ref, so these never collide and stay accepted.
    [Theory]
    [InlineData("config:piiv1")]   // version 1 is the bare key-ref, never "...v1"
    [InlineData("config:piiv0")]
    [InlineData("config:piiv02")]  // leading zero is never rendered
    [InlineData("config:piiV2")]   // store keys are ordinal; the suffix is lowercase
    [InlineData("config:piiv")]
    [InlineData("config:v2pii")]
    public async Task EnvelopeKeyManager_NonCollidingSuffix_IsAccepted(string keyRef)
    {
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        (await manager.GetCurrentVersionAsync(keyRef)).Should().Be(1);
        KeyRef.TryParse(keyRef, out _).Should().BeTrue();
    }

    [Fact]
    public async Task EnvelopeKeyManager_BlindIndexKey_IsStableAcrossRotation()
    {
        // Blind-index hashes must keep matching across rotation, so the index key must NOT
        // change when the DEK rotates (it is bound to version 1).
        var manager = new EnvelopeKeyManager(new ConfigRootKeyProvider(Key(9)), new InMemoryDataEncryptionKeyStore());
        var binding = CryptoAad.Build("main", "people", "ssn");
        var before = (await manager.GetBlindIndexKeyAsync("config:pii", binding));
        await manager.RotateAsync("config:pii");
        (await manager.GetBlindIndexKeyAsync("config:pii", binding)).Should().Equal(before, "the blind-index key survives rotation");
    }

}
