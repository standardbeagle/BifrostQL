using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.QueryModel;

/// <summary>
/// The date-grain bucket each dialect renders (golden text per grain), which types it
/// buckets, and the grouped aggregate statement built around grains, <c>orderBy</c> measures
/// and <c>_countDistinct</c>: valid in every grammar (ScriptDom for SQL Server), the measure
/// ordering ahead of the group keys, and no client text anywhere in it.
/// </summary>
public sealed class AggregateDateGrainSqlTests
{
    public static IEnumerable<object[]> Dialects => new[]
    {
        new object[] { SqlServerDialect.Instance, SqlFlavor.SqlServer, "datetime2" },
        new object[] { PostgresDialect.Instance, SqlFlavor.Postgres, "timestamp without time zone" },
        new object[] { MySqlDialect.Instance, SqlFlavor.MySql, "datetime" },
        new object[] { SqliteDialect.Instance, SqlFlavor.Sqlite, "datetime" },
    };

    private const string SqlServerValue = "CAST([placed_at] AS datetime2)";
    private const string SqlServerBase = "CAST('1900-01-01' AS datetime2)";

    [Theory]
    [InlineData(DateGrain.Year, $"DATEADD(year, DATEDIFF(year, {SqlServerBase}, {SqlServerValue}), {SqlServerBase})")]
    [InlineData(DateGrain.Quarter, $"DATEADD(quarter, DATEDIFF(quarter, {SqlServerBase}, {SqlServerValue}), {SqlServerBase})")]
    [InlineData(DateGrain.Month, $"DATEADD(month, DATEDIFF(month, {SqlServerBase}, {SqlServerValue}), {SqlServerBase})")]
    [InlineData(DateGrain.Week, $"DATEADD(day, DATEDIFF(day, CAST('0001-01-01' AS datetime2), {SqlServerValue}) / 7 * 7, CAST('0001-01-01' AS datetime2))")]
    [InlineData(DateGrain.Day, $"DATEADD(day, DATEDIFF(day, {SqlServerBase}, {SqlServerValue}), {SqlServerBase})")]
    [InlineData(DateGrain.Hour, $"DATEADD(hour, DATEDIFF(hour, {SqlServerBase}, {SqlServerValue}), {SqlServerBase})")]
    public void SqlServer_Golden(DateGrain grain, string expected)
        => SqlServerDialect.Instance.DateBucket("[placed_at]", "datetime2", grain).Should().Be(expected);

    [Fact]
    public void SqlServer_DateTimeOffset_IsBucketedOnItsUtcInstant()
        => SqlServerDialect.Instance.DateBucket("[at]", "datetimeoffset", DateGrain.Year).Should().Be(
            $"DATEADD(year, DATEDIFF(year, {SqlServerBase}, CAST(SWITCHOFFSET([at], '+00:00') AS datetime2)), {SqlServerBase})");

    [Theory]
    [InlineData(DateGrain.Year, "date_trunc('year', CAST(\"placed_at\" AS timestamp))")]
    [InlineData(DateGrain.Quarter, "date_trunc('quarter', CAST(\"placed_at\" AS timestamp))")]
    [InlineData(DateGrain.Month, "date_trunc('month', CAST(\"placed_at\" AS timestamp))")]
    [InlineData(DateGrain.Week, "date_trunc('week', CAST(\"placed_at\" AS timestamp))")]
    [InlineData(DateGrain.Day, "date_trunc('day', CAST(\"placed_at\" AS timestamp))")]
    [InlineData(DateGrain.Hour, "date_trunc('hour', CAST(\"placed_at\" AS timestamp))")]
    public void Postgres_Golden(DateGrain grain, string expected)
        => PostgresDialect.Instance.DateBucket("\"placed_at\"", "timestamp without time zone", grain).Should().Be(expected);

    [Theory]
    [InlineData("timestamptz")]
    [InlineData("timestamp with time zone")]
    public void Postgres_Timestamptz_IsBucketedAtUtc(string type)
        => PostgresDialect.Instance.DateBucket("\"at\"", type, DateGrain.Month).Should().Be("date_trunc('month', (\"at\" AT TIME ZONE 'UTC'))");

    [Theory]
    [InlineData(DateGrain.Year, "CAST(MAKEDATE(YEAR(`placed_at`), 1) AS DATETIME)")]
    [InlineData(DateGrain.Quarter, "CAST(MAKEDATE(YEAR(`placed_at`), 1) + INTERVAL (QUARTER(`placed_at`) - 1) QUARTER AS DATETIME)")]
    [InlineData(DateGrain.Month, "CAST(MAKEDATE(YEAR(`placed_at`), 1) + INTERVAL (MONTH(`placed_at`) - 1) MONTH AS DATETIME)")]
    [InlineData(DateGrain.Week, "CAST(DATE(`placed_at`) - INTERVAL WEEKDAY(`placed_at`) DAY AS DATETIME)")]
    [InlineData(DateGrain.Day, "CAST(DATE(`placed_at`) AS DATETIME)")]
    [InlineData(DateGrain.Hour, "CAST(DATE(`placed_at`) + INTERVAL HOUR(`placed_at`) HOUR AS DATETIME)")]
    public void MySql_Golden(DateGrain grain, string expected)
        => MySqlDialect.Instance.DateBucket("`placed_at`", "datetime", grain).Should().Be(expected);

    [Theory]
    [InlineData(DateGrain.Year, "strftime('%Y-01-01 00:00:00', \"placed_at\")")]
    [InlineData(DateGrain.Quarter, "printf('%s-%02d-01 00:00:00', strftime('%Y', \"placed_at\"), ((CAST(strftime('%m', \"placed_at\") AS INTEGER) - 1) / 3) * 3 + 1)")]
    [InlineData(DateGrain.Month, "strftime('%Y-%m-01 00:00:00', \"placed_at\")")]
    [InlineData(DateGrain.Week, "strftime('%Y-%m-%d 00:00:00', \"placed_at\", '-6 days', 'weekday 1')")]
    [InlineData(DateGrain.Day, "strftime('%Y-%m-%d 00:00:00', \"placed_at\")")]
    [InlineData(DateGrain.Hour, "strftime('%Y-%m-%d %H:00:00', \"placed_at\")")]
    public void Sqlite_Golden(DateGrain grain, string expected)
        => SqliteDialect.Instance.DateBucket("\"placed_at\"", "datetime", grain).Should().Be(expected);

    // Each engine's own date and date-time spellings bucket; nothing else does. SQL Server's
    // `timestamp` is its rowversion, a binary counter, never a date.
    [Theory]
    [InlineData("sqlserver", "date", true), InlineData("sqlserver", "datetime", true), InlineData("sqlserver", "datetime2", true)]
    [InlineData("sqlserver", "smalldatetime", true), InlineData("sqlserver", "datetimeoffset", true)]
    [InlineData("sqlserver", "timestamp", false), InlineData("sqlserver", "time", false), InlineData("sqlserver", "nvarchar", false)]
    [InlineData("postgres", "date", true), InlineData("postgres", "timestamp", true), InlineData("postgres", "timestamptz", true)]
    [InlineData("postgres", "timestamp with time zone", true), InlineData("postgres", "time", false), InlineData("postgres", "interval", false), InlineData("postgres", "text", false)]
    [InlineData("mysql", "date", true), InlineData("mysql", "datetime", true), InlineData("mysql", "timestamp", true)]
    [InlineData("mysql", "time", false), InlineData("mysql", "year", false)]
    [InlineData("sqlite", "date", true), InlineData("sqlite", "datetime", true), InlineData("sqlite", "timestamp", true), InlineData("sqlite", "text", false)]
    public void SupportsDateGrain_IsTheEnginesDateTypes(string engine, string dataType, bool expected)
    {
        ISqlDialect dialect = engine switch
        {
            "sqlserver" => SqlServerDialect.Instance,
            "postgres" => PostgresDialect.Instance,
            "mysql" => MySqlDialect.Instance,
            _ => SqliteDialect.Instance,
        };
        dialect.SupportsDateGrain(dataType).Should().Be(expected);
        if (expected)
            dialect.DateBucket("c", dataType, DateGrain.Day).Should().NotBeNull();
        else
            dialect.DateBucket("c", dataType, DateGrain.Day).Should().BeNull();
    }

    private static (IDbModel Model, IDbTable Orders) Model(string dateType) =>
        DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithPrimaryKey("Id")
                .WithColumn("Region", "nvarchar")
                .WithColumn("CustomerId", "int")
                .WithColumn("Amount", "decimal")
                .WithColumn("PlacedAt", dateType))
            .Build() is { } model ? (model, model.GetTableFromDbName("Orders")) : throw new InvalidOperationException();

    private static ColumnDto Col(IDbTable table, string name) => table.Columns.Single(c => c.DbName == name);

    private static string Build(ISqlDialect dialect, IDbModel model, IDbTable orders, GroupedAggregate grouped, int limit = 11)
    {
        var query = new GqlObjectQuery
        {
            DbTable = orders,
            TableName = "Orders",
            GraphQlName = "Orders",
            Path = "Orders",
            GroupedAggregate = grouped,
            Limit = limit,
        };
        var sqls = new Dictionary<string, ParameterizedSql>();
        query.AddSqlParameterized(model, dialect, sqls, new SqlParameterCollection());
        return sqls["Orders"].Sql;
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void GrainOrderAndCountDistinct_ParseForDialect_AndOrderByMeasureThenKeys(ISqlDialect dialect, SqlFlavor flavor, string dateType)
    {
        var (model, orders) = Model(dateType);
        var placedAt = Col(orders, "PlacedAt");
        var amount = Col(orders, "Amount");
        var customer = Col(orders, "CustomerId");
        var grouped = new GroupedAggregate
        {
            GroupColumns = new[]
            {
                new AggregateGroupColumn(Col(orders, "Region"), "Region"),
                new AggregateGroupColumn(placedAt, placedAt.GraphQlName, DateGrain.Quarter),
            },
            IncludeCount = true,
            ValueColumns = new[]
            {
                new AggregateValueColumn(AggregateOperationType.Sum, amount, "_sum", "_sum_Amount"),
                new AggregateValueColumn(AggregateOperationType.Count, customer, "_countDistinct", "_countDistinct_CustomerId", Distinct: true),
            },
            OrderBy = new[] { new AggregateOrder(AggregateOperationType.Sum, amount, false, Descending: true) },
        };

        var sql = Build(dialect, model, orders, grouped);

        SqlSyntax.AssertValid(sql, flavor, "grained, measure-ordered grouped aggregate SQL");
        var bucket = dialect.DateBucket(dialect.EscapeIdentifier("PlacedAt"), dateType, DateGrain.Quarter)!;
        var region = dialect.EscapeIdentifier("Region");
        var sum = $"SUM({dialect.EscapeIdentifier("Amount")})";
        sql.Should().Contain($"{bucket} AS {dialect.EscapeIdentifier("PlacedAt")}");
        sql.Should().Contain($"COUNT(DISTINCT {dialect.EscapeIdentifier("CustomerId")}) AS {dialect.EscapeIdentifier("_countDistinct_CustomerId")}");
        sql.Should().Contain($" GROUP BY {region}, {bucket}");
        // The measure first (its empty groups last), then every group key as the tiebreak.
        sql.Should().Contain($" ORDER BY CASE WHEN {sum} IS NULL THEN 1 ELSE 0 END asc, {sum} desc, {region} asc, {bucket} asc");
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void CountAndCountDistinctOrder_ParseForDialect(ISqlDialect dialect, SqlFlavor flavor, string dateType)
    {
        var (model, orders) = Model(dateType);
        var grouped = new GroupedAggregate
        {
            GroupColumns = new[] { new AggregateGroupColumn(Col(orders, "Region"), "Region") },
            IncludeCount = false,
            ValueColumns = Array.Empty<AggregateValueColumn>(),
            OrderBy = new[]
            {
                new AggregateOrder(AggregateOperationType.Count, null, false, Descending: true),
                new AggregateOrder(AggregateOperationType.Count, Col(orders, "CustomerId"), true, Descending: false),
            },
        };

        var sql = Build(dialect, model, orders, grouped);

        SqlSyntax.AssertValid(sql, flavor, "count-ordered grouped aggregate SQL");
        sql.Should().Contain("COUNT(*) desc").And.Contain($"COUNT(DISTINCT {dialect.EscapeIdentifier("CustomerId")}) asc");
    }

    [Fact]
    public void ColumnGroupedTwoWays_IsRefused()
    {
        var (_, orders) = Model("datetime2");
        var placedAt = Col(orders, "PlacedAt");
        var act = () => new GroupedAggregate
        {
            GroupColumns = new[]
            {
                new AggregateGroupColumn(placedAt, placedAt.GraphQlName),
                new AggregateGroupColumn(placedAt, placedAt.GraphQlName, DateGrain.Month),
            },
            IncludeCount = true,
            ValueColumns = Array.Empty<AggregateValueColumn>(),
        };
        act.Should().Throw<BifrostExecutionError>().WithMessage("*grouped more than one way*");

        // The same grain named twice still groups once.
        new GroupedAggregate
        {
            GroupColumns = new[]
            {
                new AggregateGroupColumn(placedAt, placedAt.GraphQlName, DateGrain.Month),
                new AggregateGroupColumn(placedAt, placedAt.GraphQlName, DateGrain.Month),
            },
            IncludeCount = true,
            ValueColumns = Array.Empty<AggregateValueColumn>(),
        }.GroupColumns.Should().ContainSingle();
    }

    [Fact]
    public void GrainOnANonDateColumn_IsRefusedBeforeSql()
    {
        var (model, orders) = Model("datetime2");
        var grouped = new GroupedAggregate
        {
            GroupColumns = new[] { new AggregateGroupColumn(Col(orders, "Region"), "Region", DateGrain.Month) },
            IncludeCount = true,
            ValueColumns = Array.Empty<AggregateValueColumn>(),
        };
        var act = () => Build(SqlServerDialect.Instance, model, orders, grouped);
        act.Should().Throw<BifrostExecutionError>().WithMessage("*'Region' is not a date or date-time column*");
    }

    [Theory]
    [InlineData("datetime2", "DateTime", "2025-04-01T00:00:00")]
    [InlineData("date", "String", "2025-04-01")]
    [InlineData("timestamp without time zone", "String", "2025-04-01T00:00:00")]
    public void BucketValue_TakesTheColumnsFieldShape(string dataType, string scalar, string expectedText)
    {
        var mapper = Substitute.For<ITypeMapper>();
        mapper.GetGraphQlType(dataType).Returns(scalar);
        var column = new ColumnDto { ColumnName = "c", GraphQlName = "c", DataType = dataType };

        var fromText = AggregateSurface.DateBucketValue("2025-04-01 00:00:00", column, mapper);
        var fromDate = AggregateSurface.DateBucketValue(new DateTime(2025, 4, 1), column, mapper);

        if (scalar == "DateTime")
        {
            fromText.Should().Be(new DateTime(2025, 4, 1));
            fromDate.Should().Be(new DateTime(2025, 4, 1));
        }
        else
        {
            fromText.Should().Be(expectedText);
            fromDate.Should().Be(expectedText);
        }
        AggregateSurface.DateBucketValue(null, column, mapper).Should().BeNull();
    }
}
