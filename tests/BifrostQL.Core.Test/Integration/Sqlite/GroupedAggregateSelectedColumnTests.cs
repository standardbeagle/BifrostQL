using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Finding M8: the <c>&lt;table&gt;Aggregate</c> resolver built a value column for
/// EVERY numeric column of the table whenever any op group (<c>_sum</c>/…) was
/// selected, and <c>QueryTransformerService</c> feeds all value columns to the
/// column read guard. A query aggregating only an allowed column was therefore
/// denied whenever the table had ANY policy-read-denied numeric column, and the
/// generated SQL aggregated columns the client never asked for.
///
/// The sibling guard tests (<see cref="QueryTransformerServiceReadGuardTests"/>)
/// build <c>GroupedAggregate</c> by hand, so they cannot manifest this bug — the
/// bug is in the resolver's derivation of value columns from the selection set,
/// which only exists on the wired GraphQL path.
/// </summary>
public sealed class GroupedAggregateSelectedColumnTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_grouped_aggregate_selected_test;Mode=Memory;Cache=Shared";

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    private static readonly string[] Rules =
    {
        "main.orders { policy-actions: read; policy-read-deny: salary }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS orders");
        await Exec(
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                region TEXT NOT NULL,
                amount REAL NOT NULL,
                salary INTEGER NOT NULL
            )
            """);
        await Exec(
            """
            INSERT INTO orders(id, region, amount, salary) VALUES
                (1, 'east', 100, 250000),
                (2, 'east', 200, 260000)
            """);

        var factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(factory, new MetadataLoader(Rules)).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<ExecutionResult> AggregateAsync(string query, List<string>? sqlLog = null)
    {
        var schema = DbSchema.FromModel(_model);
        IDbConnFactory factory = new SqliteDbConnFactory(ConnString);
        if (sqlLog != null)
            factory = new SqlLoggingConnFactory(factory, sqlLog);
        var transformerService = new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[]
            {
                new PolicyFilterTransformer(),
            },
        });

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.UserContext = new Dictionary<string, object?>
            {
                ["user_id"] = "test-user",
                ["roles"] = new[] { "bifrost-admin" },
            };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, transformerService),
            });
        });
    }

    private const string PolicyReadDeniedMessage =
        "The query references a field that is not permitted by authorization policy.";

    [Fact]
    public async Task GroupedAggregate_SumOfAllowedColumn_DeniedSiblingNotAggregated_Succeeds()
    {
        // salary is policy-read-denied for this caller, but the query never selects
        // it. The resolver must not load (and the guard must not see) a column the
        // client did not ask to aggregate.
        var result = await AggregateAsync(
            "{ ordersAggregate(groupBy: [region]) { region _count _sum { amount } } }");

        result.Errors.Should().BeNullOrEmpty();
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var east = doc.RootElement.GetProperty("data").GetProperty("ordersAggregate")
            .EnumerateArray().Single(g => g.GetProperty("region").GetString() == "east");
        east.GetProperty("_sum").GetProperty("amount").GetDouble().Should().Be(300);
    }

    [Fact]
    public async Task GroupedAggregate_SumOfDeniedColumn_IsRejected()
    {
        // Over-correction fence: deriving value columns from the selection must not
        // weaken the guard for a denied column the client DID select.
        var result = await AggregateAsync(
            "{ ordersAggregate(groupBy: [region]) { region _sum { salary } } }");

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors![0].InnerException.Should().BeOfType<BifrostExecutionError>()
            .Which.Message.Should().Be(PolicyReadDeniedMessage);
        new GraphQLSerializer().Serialize(result).Should().NotContain("250000");
    }

    // _countDistinct and an orderBy measure read a column's values as surely as _sum does
    // (a distinct count of salaries, a top-N by salary), so a denied column is refused the same way.
    [Theory]
    [InlineData("{ ordersAggregate(groupBy: [region]) { region _countDistinct { salary } } }")]
    [InlineData("{ ordersAggregate(groupBy: [region], orderBy: [{ measure: sum, column: salary, direction: desc }]) { region _count } }")]
    [InlineData("{ ordersAggregate(groupBy: [region], orderBy: [{ measure: countDistinct, column: salary }]) { region _count } }")]
    public async Task GroupedAggregate_CountDistinctOrOrderByOfDeniedColumn_IsRejectedLikeSum(string query)
    {
        var result = await AggregateAsync(query);

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors![0].InnerException.Should().BeOfType<BifrostExecutionError>()
            .Which.Message.Should().Be(PolicyReadDeniedMessage);
        new GraphQLSerializer().Serialize(result).Should().NotContain("250000");
    }

    [Fact]
    public async Task GroupedAggregate_CountDistinctOfAllowedColumn_CountsOnlyIt()
    {
        var sql = new List<string>();
        var result = await AggregateAsync(
            "{ ordersAggregate(orderBy: [{ measure: sum, column: amount, direction: desc }]) { _countDistinct { __typename region amount } } }", sql);

        result.Errors.Should().BeNullOrEmpty();
        var statement = sql.Should().ContainSingle().Which;
        statement.Should().Contain("COUNT(DISTINCT \"region\")").And.Contain("COUNT(DISTINCT \"amount\")").And.NotContain("salary");
        var whole = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement
            .GetProperty("data").GetProperty("ordersAggregate").EnumerateArray().Single();
        whole.GetProperty("_countDistinct").GetProperty("region").GetInt32().Should().Be(1);
        whole.GetProperty("_countDistinct").GetProperty("amount").GetInt32().Should().Be(2);
    }

    [Theory]
    [InlineData("{ ordersAggregate(groupBy: [region], orderBy: [{ measure: count, column: amount }]) { region } }", "takes no column")]
    [InlineData("{ ordersAggregate(groupBy: [region], orderBy: [{ measure: sum, column: region }]) { region } }", "needs a numeric column")]
    [InlineData("{ ordersAggregate(groupBy: [region], orderBy: [{ measure: avg }]) { region } }", "needs a column")]
    public async Task GroupedAggregate_MalformedOrderBy_IsRefusedBeforeSql(string query, string message)
    {
        var sql = new List<string>();
        var result = await AggregateAsync(query, sql);

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain(message);
        sql.Should().BeEmpty();
    }

    // One request fault, so one error: not one per group row, and nothing runs.
    [Theory]
    [InlineData("{ ordersAggregate(groupBy: [region]) { region amount _count } }")]
    [InlineData("{ ordersAggregate(groupBy: [region]) { ...Row } } fragment Row on orders_aggregate { region total: amount }")]
    [InlineData("{ ordersAggregate { amount _count } }")]
    public async Task GroupedAggregate_SelectingAColumnNotInGroupBy_IsRefusedOnceBeforeSql(string query)
    {
        var sql = new List<string>();
        var result = await AggregateAsync(query, sql);

        result.Errors.Should().ContainSingle().Which.Message.Should().Be(
            "Aggregate field 'amount' is not in groupBy; only grouped columns, _count, and selected _sum/_avg/_min/_max/_countDistinct may be read on a group row.");
        sql.Should().BeEmpty();
    }

    [Fact]
    public async Task GroupedAggregate_MultipleOpGroups_SqlAggregatesOnlySelectedColumns()
    {
        // Acceptance: the generated SQL aggregates only the selected columns — the
        // union over op groups, each op restricted to its own sub-fields. Asserted
        // on the SQL text, not only via the policy outcome.
        var sql = new List<string>();
        var result = await AggregateAsync(
            "{ ordersAggregate(groupBy: [region]) { region _sum { amount } _avg { amount } _max { id } } }", sql);

        result.Errors.Should().BeNullOrEmpty();
        var statement = sql.Should().ContainSingle().Which;
        statement.Should().Contain("SUM(\"amount\")");
        statement.Should().Contain("AVG(\"amount\")");
        statement.Should().Contain("MAX(\"id\")");
        statement.Should().NotContain("salary");
        statement.Should().NotContain("MIN(");
        statement.Should().NotContain("SUM(\"id\")");
        statement.Should().NotContain("AVG(\"id\")");
        statement.Should().NotContain("MAX(\"amount\")");
    }

    [Fact]
    public async Task GroupedAggregate_FragmentWrappedSelection_ResolvesSameColumns()
    {
        // A named fragment spread and an inline fragment under an op group must
        // aggregate exactly the columns they select — and nothing else.
        var sql = new List<string>();
        var result = await AggregateAsync(
            """
            query { ordersAggregate(groupBy: [region]) { region _sum { ...Amount } _avg { ... on orders_aggregateFields { amount } } } }
            fragment Amount on orders_aggregateFields { amount }
            """, sql);

        result.Errors.Should().BeNullOrEmpty();
        var statement = sql.Should().ContainSingle().Which;
        statement.Should().Contain("SUM(\"amount\")");
        statement.Should().Contain("AVG(\"amount\")");
        statement.Should().NotContain("salary");
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var east = doc.RootElement.GetProperty("data").GetProperty("ordersAggregate")
            .EnumerateArray().Single(g => g.GetProperty("region").GetString() == "east");
        east.GetProperty("_sum").GetProperty("amount").GetDouble().Should().Be(300);
        east.GetProperty("_avg").GetProperty("amount").GetDouble().Should().Be(150);
    }

    [Fact]
    public async Task GroupedAggregate_TypenameInsideOpGroup_IsNotAnAggregateColumn()
    {
        // __typename is a legal selection on every object type; it is not a column
        // and must be skipped, not rejected.
        var result = await AggregateAsync(
            "{ ordersAggregate(groupBy: [region]) { region _sum { __typename amount } } }");

        result.Errors.Should().BeNullOrEmpty();
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var east = doc.RootElement.GetProperty("data").GetProperty("ordersAggregate")
            .EnumerateArray().Single(g => g.GetProperty("region").GetString() == "east");
        east.GetProperty("_sum").GetProperty("__typename").GetString().Should().Be("orders_aggregateFields");
        east.GetProperty("_sum").GetProperty("amount").GetDouble().Should().Be(300);
    }

    [Fact]
    public async Task GroupedAggregate_AliasedDuplicateSelection_ProjectsColumnOnce()
    {
        // `total: amount` and `amount` are the same schema field selected twice
        // (aliases and fragment overlap both produce this). The SQL must project
        // SUM(amount) once — a duplicate alias breaks the reader's column index.
        var sql = new List<string>();
        var result = await AggregateAsync(
            "{ ordersAggregate(groupBy: [region]) { region _sum { total: amount amount } } }", sql);

        result.Errors.Should().BeNullOrEmpty();
        var statement = sql.Should().ContainSingle().Which;
        statement.Split("SUM(\"amount\")").Should().HaveCount(2, "SUM(amount) must be projected exactly once");
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var east = doc.RootElement.GetProperty("data").GetProperty("ordersAggregate")
            .EnumerateArray().Single(g => g.GetProperty("region").GetString() == "east");
        east.GetProperty("_sum").GetProperty("total").GetDouble().Should().Be(300);
        east.GetProperty("_sum").GetProperty("amount").GetDouble().Should().Be(300);
    }

    [Fact]
    public async Task GroupedAggregate_AliasedOpGroups_UnionSelectedColumns()
    {
        // The same op group selected under two aliases (or split across a fragment
        // and a flat selection) is two AST nodes for one schema field; every node's
        // sub-fields must be projected, not only the last one seen.
        var result = await AggregateAsync(
            """
            query { ordersAggregate(groupBy: [region]) { region s1: _sum { amount } s2: _sum { id } _sum { ...Id } _sum { amount } } }
            fragment Id on orders_aggregateFields { id }
            """);

        result.Errors.Should().BeNullOrEmpty();
        var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var east = doc.RootElement.GetProperty("data").GetProperty("ordersAggregate")
            .EnumerateArray().Single(g => g.GetProperty("region").GetString() == "east");
        east.GetProperty("s1").GetProperty("amount").GetDouble().Should().Be(300);
        east.GetProperty("s2").GetProperty("id").GetDouble().Should().Be(3);
        east.GetProperty("_sum").GetProperty("id").GetDouble().Should().Be(3);
        east.GetProperty("_sum").GetProperty("amount").GetDouble().Should().Be(300);
    }
}
