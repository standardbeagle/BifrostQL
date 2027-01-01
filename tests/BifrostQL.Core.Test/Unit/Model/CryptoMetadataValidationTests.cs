using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// Fail-fast validation coverage for the field-encryption metadata contract
/// (Crypto slice 1). These are security keys — a typo'd algorithm or an
/// unparseable key-ref must be rejected at model load, never silently leave a
/// column unencrypted or throw on the first write.
/// </summary>
public class CryptoMetadataValidationTests
{
    private static DbModelTestFixture EncryptedColumn(string key, string value, params (string k, string v)[] extra)
    {
        return DbModelTestFixture.Create()
            .WithTable("customers", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("ssn", "nvarchar").WithColumn("ssn_bidx", "nvarchar");
                t.WithColumnMetadata("ssn", key, value);
                foreach (var (k, v) in extra)
                    t.WithColumnMetadata("ssn", k, v);
            });
    }

    [Fact]
    public void Validate_WellFormedEncryptConfig_DoesNotThrow()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm",
            (MetadataKeys.Crypto.KeyRef, "kms:pii"),
            (MetadataKeys.Crypto.Mask, "last4"),
            (MetadataKeys.Crypto.UnmaskRole, "compliance"),
            (MetadataKeys.Crypto.BlindIndex, "ssn_bidx")).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_UnsupportedAlgorithm_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "des",
            (MetadataKeys.Crypto.KeyRef, "kms:pii")).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("des").And.Contain(MetadataKeys.Crypto.Encrypt);
    }

    [Fact]
    public void Validate_MissingKeyRef_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm").Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.Crypto.KeyRef);
    }

    [Fact]
    public void Validate_MalformedKeyRef_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm",
            (MetadataKeys.Crypto.KeyRef, "vault:pii")).Build(); // unknown provider

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("vault:pii").And.Contain(MetadataKeys.Crypto.KeyRef);
    }

    [Fact]
    public void Validate_KeyRefThatIsAnotherKeyRefsVersionSlot_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm",
            (MetadataKeys.Crypto.KeyRef, "config:piiv2")).Build(); // = config:pii DEK v2 slot

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("config:piiv2").And.Contain("version 2 of key-ref 'config:pii'");
    }

    [Fact]
    public void Validate_UnknownMaskMode_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm",
            (MetadataKeys.Crypto.KeyRef, "kms:pii"),
            (MetadataKeys.Crypto.Mask, "stars")).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("stars").And.Contain(MetadataKeys.Crypto.Mask);
    }

    [Fact]
    public void Validate_BlindIndexNamesMissingColumn_Throws()
    {
        var model = EncryptedColumn(MetadataKeys.Crypto.Encrypt, "aes-256-gcm",
            (MetadataKeys.Crypto.KeyRef, "kms:pii"),
            (MetadataKeys.Crypto.BlindIndex, "nonexistent")).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("nonexistent").And.Contain(MetadataKeys.Crypto.BlindIndex);
    }

    [Fact]
    public void Validate_CryptoMetadataWithoutEncrypt_Throws()
    {
        // key-ref/mask/etc without encrypt is a misconfiguration that does nothing.
        var model = EncryptedColumn(MetadataKeys.Crypto.KeyRef, "kms:pii").Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.Crypto.Encrypt);
    }

    [Theory]
    [InlineData("ssn_bidx", "ssn_bidx")]
    [InlineData("ssn_bidx", "SSN_BIDX")]
    public void Validate_TwoEncryptedColumnsSharingABlindIndex_Throws(string first, string second)
    {
        var act = () => ModelConfigValidator.Validate(TwoEncryptedColumns(first, second));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.Crypto.BlindIndex).And.Contain("'ssn'").And.Contain("'tax_id'");
    }

    [Fact]
    public void Validate_TwoEncryptedColumnsWithTheirOwnBlindIndex_DoesNotThrow()
    {
        var act = () => ModelConfigValidator.Validate(TwoEncryptedColumns("ssn_bidx", "tax_bidx"));

        act.Should().NotThrow();
    }

    private static IDbModel TwoEncryptedColumns(string ssnIndex, string taxIndex)
        => DbModelTestFixture.Create()
            .WithTable("customers", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id");
                foreach (var column in new[] { "ssn", "tax_id", "ssn_bidx", "tax_bidx" })
                    t.WithColumn(column, "nvarchar", isNullable: true);
                foreach (var (column, index) in new[] { ("ssn", ssnIndex), ("tax_id", taxIndex) })
                {
                    t.WithColumnMetadata(column, MetadataKeys.Crypto.Encrypt, "aes-256-gcm");
                    t.WithColumnMetadata(column, MetadataKeys.Crypto.KeyRef, "kms:pii");
                    t.WithColumnMetadata(column, MetadataKeys.Crypto.BlindIndex, index);
                }
            })
            .Build();
}
