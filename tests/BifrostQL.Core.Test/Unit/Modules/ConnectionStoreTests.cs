using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Connectors;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;
using NSubstitute;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// Which connections tables <see cref="ConnectionStore.For"/> opens: it writes refreshed tokens
/// itself and keeps no blind index, so a token column may not have one.
/// </summary>
public class ConnectionStoreTests
{
    private static ConnectionStore Open(string? indexedColumn)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("connections", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("id");
                foreach (var column in new[] { "access_token", "refresh_token", "token_expires_at", "api_key", "search_index" })
                    t.WithColumn(column, "nvarchar", isNullable: true);
                foreach (var column in new[] { "access_token", "refresh_token", "token_expires_at", "api_key" })
                {
                    t.WithColumnMetadata(column, MetadataKeys.Crypto.Encrypt, "aes-256-gcm");
                    t.WithColumnMetadata(column, MetadataKeys.Crypto.KeyRef, "config:pii");
                }
                if (indexedColumn is not null)
                    t.WithColumnMetadata(indexedColumn, MetadataKeys.Crypto.BlindIndex, "search_index");
            })
            .Build();
        return ConnectionStore.For(model, Substitute.For<IDbConnFactory>(), "dbo.connections", null);
    }

    [Theory]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    [InlineData("token_expires_at")]
    public void For_ATokenColumnWithABlindIndex_Throws(string column)
    {
        var open = () => Open(column);

        open.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.connections").And.Contain($"'{column}'").And.Contain(MetadataKeys.Crypto.BlindIndex);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api_key")]
    public void For_OtherEncryptedColumns_OpensTheStore(string? indexedColumn)
        => Open(indexedColumn).Should().NotBeNull();
}
