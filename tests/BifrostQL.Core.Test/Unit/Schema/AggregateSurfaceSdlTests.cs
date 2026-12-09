using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Schema;
using BifrostQL.Sqlite;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Unit.Schema;

/// <summary>
/// The SDL of the aggregate additions: <c>groupByGrain</c> offers only visible columns the
/// dialect can bucket, <c>_countDistinct</c> only visible columns, and <c>orderBy</c> names the
/// table's column enum. A hidden column is absent from all three.
/// </summary>
public sealed class AggregateSurfaceSdlTests
{
    private static string Sdl(ISqlDialect? dialect)
    {
        var fixture = DbModelTestFixture.Create();
        if (dialect is not null)
            fixture = fixture.WithDialect(dialect);
        var model = fixture
            .WithTable("orders", t => t.WithSchema("main").WithPrimaryKey("id")
                .WithColumn("region", "text")
                .WithColumn("amount", "integer")
                .WithColumn("placed_at", "datetime")
                .WithColumn("secret_at", "datetime")
                .WithColumnMetadata("secret_at", MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
            .Build();
        return SchemaGenerator.SchemaTextFromModel(model);
    }

    private static string Block(string sdl, string header)
    {
        var start = sdl.IndexOf(header, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the SDL defines '{header}'");
        return sdl[start..sdl.IndexOf('}', start)];
    }

    [Fact]
    public void AggregateField_TakesGroupByGrainAndOrderBy()
    {
        var sdl = Sdl(SqliteDialect.Instance);

        sdl.Should().Contain("ordersAggregate(limit: Int, offset: Int, filter: TableFilterordersInput, groupBy: [ordersEnum!], groupByGrain: [orders_groupByGrain!], orderBy: [orders_aggregateOrder!]): [orders_aggregate!]!");
        sdl.Should().Contain("enum orders_dateColumnEnum { placed_at }");
        Block(sdl, "input orders_groupByGrain {").Should().Contain("column : orders_dateColumnEnum!").And.Contain("grain : DateGrain!");
        sdl.Should().Contain("enum DateGrain { year quarter month week day hour }");
        Block(sdl, "input orders_aggregateOrder {").Should().Contain("measure : AggregateMeasure!").And.Contain("column : ordersEnum").And.Contain("direction : AggregateDirection! = asc");
        sdl.Should().Contain("enum AggregateMeasure { count countDistinct sum avg min max }");
        sdl.Should().Contain("enum AggregateDirection { asc desc }");
    }

    [Fact]
    public void CountDistinct_ListsVisibleColumnsOnly()
    {
        var sdl = Sdl(SqliteDialect.Instance);

        Block(sdl, "type orders_aggregate {").Should().Contain("_countDistinct : orders_countDistinctFields");
        var fields = Block(sdl, "type orders_countDistinctFields {");
        fields.Should().Contain("region : Int").And.Contain("placed_at : Int").And.Contain("amount : Int").And.Contain("id : Int");
        fields.Should().NotContain("secret_at");
        Block(sdl, "enum ordersEnum {").Should().NotContain("secret_at");
    }

    [Fact]
    public void WithoutADialect_NoColumnIsOfferedAGrain()
    {
        var sdl = Sdl(dialect: null);

        sdl.Should().NotContain("groupByGrain: [").And.NotContain("orders_groupByGrain").And.NotContain("orders_dateColumnEnum");
        sdl.Should().Contain("orderBy: [orders_aggregateOrder!]");
    }
}
