using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.SqlServer;
using FluentAssertions;

namespace BifrostQL.Core.Test.Modules;

/// <summary>Which NOT NULL columns the null check covers: those only the client can fill.</summary>
public sealed class NotNullValidationTests
{
    [Theory]
    [InlineData("name", "name is required.")]
    [InlineData("amount", "amount is required.")]
    [InlineData("id", null)]
    [InlineData("number", null)]
    [InlineData("total", null)]
    [InlineData("version", null)]
    [InlineData("stamped", null)]
    public async Task ExplicitNullOnUpdate(string column, string? refusal)
    {
        var model = DbModelTestFixture.Create()
            .WithTypeMapper(SqlServerTypeMapper.Instance)
            .WithTable("Items", t => t
                .WithPrimaryKey("id")
                .WithColumn("name", "nvarchar")
                .WithColumn("amount", "int", hasDefault: true)
                .WithColumn("number", "int", isIdentity: true)
                .WithColumn("total", "int", isComputed: true)
                .WithColumn("version", "timestamp", hasDefault: true)
                .WithColumn("stamped", "nvarchar")
                .WithColumnMetadata("stamped", MetadataKeys.AutoPopulate.Marker, "host"))
            .Build();

        var result = await new ExtendedServerValidationTransformer().TransformAsync(
            model.GetTableFromDbName("Items"), MutationType.Update,
            new Dictionary<string, object?> { [column] = null },
            new MutationTransformContext { Model = model, UserContext = new Dictionary<string, object?>() });

        result.Errors.Should().Equal(refusal is null ? Array.Empty<string>() : new[] { refusal });
        result.ErrorCode.Should().BeNull();
    }
}
