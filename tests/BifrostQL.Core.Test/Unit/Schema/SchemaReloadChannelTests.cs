using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Schema;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Schema;

/// <summary>
/// <c>:root { schema-reload-channel }</c>: the one parser (model load and the listener), the
/// <c>LISTEN</c> statement PostgreSQL renders, and model load's refusal of a bad name or a
/// database with no notification channels.
/// </summary>
public sealed class SchemaReloadChannelTests
{
    [Fact]
    public void Absent_is_not_configured()
        => SchemaReloadChannel.Parse(null, PostgresDialect.Instance).Should().BeNull();

    [Theory]
    [InlineData("bifrost_schema", "bifrost_schema")]
    [InlineData("  _reload2  ", "_reload2")]
    public void A_plain_lowercase_name_is_kept(string raw, string expected)
        => SchemaReloadChannel.Parse(raw, PostgresDialect.Instance).Should().Be(expected);

    [Fact]
    public void A_name_of_63_characters_is_accepted_and_64_is_refused()
    {
        SchemaReloadChannel.Parse(new string('a', 63), PostgresDialect.Instance).Should().HaveLength(63);
        var act = () => SchemaReloadChannel.Parse(new string('a', 64), PostgresDialect.Instance);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not a channel name*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bifrost_Schema")]
    [InlineData("bifrost-schema")]
    [InlineData("1schema")]
    [InlineData("bifrost schema")]
    [InlineData("bifrost\"; NOTIFY x; --")]
    [InlineData("public.bifrost")]
    public void A_name_that_is_not_a_plain_lowercase_identifier_is_refused(string raw)
    {
        var act = () => SchemaReloadChannel.Parse(raw, PostgresDialect.Instance);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Postgres_listens_on_the_quoted_name()
        => PostgresDialect.Instance.ListenStatement("bifrost_schema").Should().Be("LISTEN \"bifrost_schema\"");

    public static TheoryData<ISqlDialect> DialectsWithoutChannels => new()
    {
        SqlServerDialect.Instance,
        MySqlDialect.Instance,
        SqliteDialect.Instance,
    };

    [Theory]
    [MemberData(nameof(DialectsWithoutChannels))]
    public void Model_load_refuses_the_key_on_a_database_with_no_notification_channels(ISqlDialect dialect)
    {
        dialect.ListenStatement("bifrost_schema").Should().BeNull();
        var model = ModelWith("bifrost_schema", dialect);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($":root [{MetadataKeys.Model.SchemaReloadChannel}]")
            .And.Contain("needs PostgreSQL");
    }

    [Fact]
    public void Model_load_accepts_the_key_on_postgres()
    {
        var model = ModelWith("bifrost_schema", PostgresDialect.Instance);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
        SchemaReloadChannel.FromModel(model).Should().Be("bifrost_schema");
    }

    [Fact]
    public void Model_load_refuses_a_bad_name_under_the_key()
    {
        var model = ModelWith("Bifrost", PostgresDialect.Instance);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($":root [{MetadataKeys.Model.SchemaReloadChannel}]")
            .And.Contain("not a channel name");
    }

    private static IDbModel ModelWith(string value, ISqlDialect dialect) => DbModelTestFixture.Create()
        .WithDialect(dialect)
        .WithModelMetadata(MetadataKeys.Model.SchemaReloadChannel, value)
        .WithTable("items", t => t.WithSchema("public").WithPrimaryKey("id"))
        .Build();
}
