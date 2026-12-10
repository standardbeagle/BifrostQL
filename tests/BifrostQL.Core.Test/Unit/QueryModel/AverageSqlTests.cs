using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Schema;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// SQL Server's <c>AVG</c> returns its operand's type, so <c>AVG(int)</c> truncated 6.5 to 6
/// in Charts, Pivot, KPI tiles and the Assistant (H-42). Every AVG emitter goes through
/// <see cref="ISqlDialect.Average"/>: SQL Server widens an integer operand to
/// <c>decimal(38, 10)</c>; a decimal operand and the other engines (whose integer average
/// is already fractional) keep plain <c>AVG</c>. The per-engine values are pinned end to end by
/// <c>BifrostQL.Integration.Test.AggregateIntegerAverageTests</c>.
/// </summary>
public sealed class AverageSqlTests
{
    [Theory]
    [InlineData("int")]
    [InlineData("bigint")]
    [InlineData("smallint")]
    [InlineData("tinyint")]
    [InlineData("INT")]
    public void SqlServer_widens_an_integer_operand(string dataType)
        => SqlServerDialect.Instance.Average("[qty]", dataType).Should().Be("AVG(CAST([qty] AS decimal(38, 10)))");

    [Theory]
    [InlineData("decimal")]
    [InlineData("money")]
    [InlineData("float")]
    [InlineData(null)]
    public void SqlServer_leaves_a_fractional_operand_as_it_is(string? dataType)
        => SqlServerDialect.Instance.Average("[qty]", dataType).Should().Be("AVG([qty])");

    public static IEnumerable<object[]> OtherDialects => new[]
    {
        new object[] { PostgresDialect.Instance },
        new object[] { MySqlDialect.Instance },
        new object[] { SqliteDialect.Instance },
    };

    [Theory]
    [MemberData(nameof(OtherDialects))]
    public void Other_engines_average_an_integer_as_it_is(ISqlDialect dialect)
        => dialect.Average("\"qty\"", "int").Should().Be("AVG(\"qty\")");

    private static ColumnDto Qty()
        => DbModelTestFixture.Create()
            .WithTable("Lines", t => t.WithPrimaryKey("Id").WithColumn("Qty", "int"))
            .Build()
            .GetTableFromDbName("Lines").Columns.Single(c => c.DbName == "Qty");

    [Fact]
    public void Grouped_aggregate_average_of_an_int_column_is_widened_on_SqlServer()
        => GroupedAggregate.MeasureSql(SqlServerDialect.Instance, AggregateOperationType.Avg, Qty(), distinct: false)
            .Should().Be("AVG(CAST([Qty] AS decimal(38, 10)))");

    [Fact]
    public void Grouped_aggregate_sum_is_untouched()
        => GroupedAggregate.MeasureSql(SqlServerDialect.Instance, AggregateOperationType.Sum, Qty(), distinct: false)
            .Should().Be("SUM([Qty])");

    [Fact]
    public void Pivot_average_of_an_int_column_is_widened_in_every_arm_on_SqlServer()
    {
        var config = PivotQueryConfig.Create("Status", "Qty", "AVG", new[] { "Region" });
        var sql = PivotSqlGenerator.GeneratePivot(SqlServerDialect.Instance, config, "[dbo].[Lines]", new List<object?> { "open", null }, valueDataType: "int").Sql;

        sql.Should().Contain("AVG(CAST(CASE WHEN [Status] = @p0 THEN [Qty] END AS decimal(38, 10))) AS [__pivot_0]");
        sql.Should().Contain("AVG(CAST(CASE WHEN [Status] IS NULL THEN [Qty] END AS decimal(38, 10))) AS [__pivot_1]");
    }

    [Fact]
    public void Pivot_sum_is_untouched()
    {
        var config = PivotQueryConfig.Create("Status", "Qty", "SUM", new[] { "Region" });
        var sql = PivotSqlGenerator.GeneratePivot(SqlServerDialect.Instance, config, "[dbo].[Lines]", new List<object?> { "open" }, valueDataType: "int").Sql;

        sql.Should().Contain("SUM(CASE WHEN [Status] = @p0 THEN [Qty] END) AS [__pivot_0]");
    }
}
