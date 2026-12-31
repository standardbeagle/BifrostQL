using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// The public base for "filter by a value of the caller's". A claim no mapping names reaches the
/// user context as a <c>string[]</c>, and that array was bound as the parameter, so every query
/// failed in the provider.
/// </summary>
public sealed class ContextValueFilterTransformerTests
{
    private static readonly DateTime Moment = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    public static TheoryData<string, object, object> SingleValues => new()
    {
        { "region", new[] { "west" }, "west" },
        { "region", new List<string> { "west" }, "west" },
        { "region", "west", "west" },
        { "region", JsonDocument.Parse("[\"west\"]").RootElement, "west" },
        { "region_id", new[] { "7" }, 7 },
        { "region_id", "7", 7 },
        { "region_id", 7L, 7L },
        { "region_at", Moment, Moment },
    };

    [Theory]
    [MemberData(nameof(SingleValues))]
    public void OneValue_IsTheFiltersValue(string column, object claim, object expected)
        => Filter(column, claim)!.Next!.Value.Should().Be(expected);

    public static TheoryData<object> SeveralValues => new()
    {
        new[] { "west", "east" },
        Array.Empty<string>(),
        new List<string> { "west", "east" },
        JsonDocument.Parse("[\"west\",\"east\"]").RootElement,
    };

    [Theory]
    [MemberData(nameof(SeveralValues))]
    public void SeveralValuesOrNone_AreRefused(object claim)
        => Refusal("region", claim).Should().Be("region-filter value 'region' is not a single value for table 'dbo.Orders'.");

    [Fact]
    public void AValueTheColumnCannotHold_IsRefused()
        => Refusal("region_id", new[] { "west" }).Should().Be("region-filter value 'region' is invalid for the target column of table 'dbo.Orders'.");

    [Fact]
    public void NoValue_IsRefused()
    {
        Refusal("region", null).Should().Be("region-filter value cannot be null for table 'dbo.Orders'.");
        Refusal("region", new string?[] { null }).Should().Be("region-filter value cannot be null for table 'dbo.Orders'.");
        Refusal("region", null, present: false).Should().Be(
            "region-filter context required but not found. Expected 'region' in user context for table 'dbo.Orders'.");
    }

    /// <summary>The shared coercion: a one-element array holding null is no value, not a match for NULL rows.</summary>
    [Fact]
    public void Coercer_ArrayOfNull_IsRefused()
    {
        var model = Model("region");
        var act = () => ContextValueCoercer.Coerce(model.TypeMapper, model.GetTableFromDbName("Orders"), "region", new string?[] { null });

        act.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    private static string Refusal(string column, object? claim, bool present = true)
    {
        var act = () => Filter(column, claim, present);
        var error = act.Should().Throw<BifrostExecutionError>().Which;
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        return error.Message;
    }

    private static TableFilter? Filter(string column, object? claim, bool present = true)
    {
        var model = Model(column);
        var context = new Dictionary<string, object?>();
        if (present)
            context["region"] = claim;
        return new RegionFilter().GetAdditionalFilter(model.GetTableFromDbName("Orders"), new QueryTransformContext
        {
            Model = model,
            UserContext = context,
            QueryType = QueryType.Standard,
            Path = "",
            IsNestedQuery = false,
        });
    }

    private static IDbModel Model(string column) => DbModelTestFixture.Create()
        .WithTable("Orders", t => t
            .WithSchema("dbo")
            .WithPrimaryKey("Id")
            .WithColumn("region", "nvarchar")
            .WithColumn("region_id", "int")
            .WithColumn("region_at", "datetime2")
            .WithMetadata("region-filter", column))
        .Build();

    private sealed class RegionFilter : ContextValueFilterTransformerBase
    {
        public RegionFilter() : base("region-filter", "region", priority: 150) { }
        public override string ModuleName => "region-filter";
    }
}
