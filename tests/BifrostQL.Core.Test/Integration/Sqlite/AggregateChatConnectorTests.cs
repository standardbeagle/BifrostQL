using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The chat aggregate tool (<c>aggregate_&lt;table&gt;</c>, slice C1) over SQLite, through the real
/// <see cref="QueryIntentExecutor"/> with the tenant and soft-delete transformers: the model gets
/// a GROUP BY the database ran under the caller's scope, not a sum of explore rows.
/// <para>Seed (orders, tenant 1, live): 2025-02 north 100 and 50, south 30; 2025-05 north 400,
/// south 70, east 900; 2025-08 west 10, south 5 (total 1565). Tenant 1 also holds a soft-deleted
/// north order of 50000 in 2025-02; tenant 2 holds one north order of 77777. Tenant 3 has 101
/// distinct customers and tenant 4 exactly 100. <c>unit_cost</c> is <c>visibility: hidden</c>.</para>
/// </summary>
public sealed class AggregateChatConnectorTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Tool = "aggregate_orders";
    private const string DeletedTotal = "50000";
    private const string ForeignTotal = "77777";

    private readonly string _connString = $"Data Source=bifrost_aggregate_chat_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "main.orders { chat-connector: explore; tenant-filter: tenant_id; soft-delete: deleted_at }",
        "main.orders.unit_cost { visibility: hidden }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec(
            """
            CREATE TABLE orders (
                id          INTEGER PRIMARY KEY,
                tenant_id   INTEGER NOT NULL,
                region      TEXT NOT NULL,
                customer_id INTEGER NOT NULL,
                total       REAL NOT NULL,
                unit_cost   REAL NULL,
                order_date  DATETIME NOT NULL,
                deleted_at  DATETIME NULL
            )
            """);
        await Exec(
            """
            INSERT INTO orders (id, tenant_id, region, customer_id, total, unit_cost, order_date, deleted_at) VALUES
                (1, 1, 'north', 11, 100, 1, '2025-02-03 10:00:00', NULL),
                (2, 1, 'north', 12, 50,  1, '2025-02-20 10:00:00', NULL),
                (3, 1, 'south', 11, 30,  1, '2025-03-01 10:00:00', NULL),
                (4, 1, 'north', 13, 400, 1, '2025-05-14 10:00:00', NULL),
                (5, 1, 'south', 11, 70,  1, '2025-06-30 10:00:00', NULL),
                (6, 1, 'east',  14, 900, 1, '2025-04-01 00:00:00', NULL),
                (7, 1, 'west',  15, 10,  1, '2025-08-08 10:00:00', NULL),
                (8, 1, 'south', 16, 5,   1, '2025-09-30 23:00:00', NULL),
                (9, 1, 'north', 17, 50000, 1, '2025-02-10 10:00:00', '2025-03-01 00:00:00'),
                (10, 2, 'north', 21, 77777, 1, '2025-05-01 10:00:00', NULL)
            """);
        for (var i = 0; i < 101; i++)
            await Exec($"INSERT INTO orders (tenant_id, region, customer_id, total, order_date) VALUES (3, 'r', {1000 + i}, 1, '2025-01-01')");
        for (var i = 0; i < 100; i++)
            await Exec($"INSERT INTO orders (tenant_id, region, customer_id, total, order_date) VALUES (4, 'r', {2000 + i}, 1, '2025-01-01')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private IQueryIntentExecutor Reads(params IFilterTransformer[] transformers)
    {
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, async () =>
        {
            var factory = new SqliteDbConnFactory(_connString);
            var model = await new DbModelLoader(factory, new MetadataLoader(Rules)).LoadAsync();
            return new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["dbSchema"] = DbSchema.FromModel(model),
                ["connFactory"] = factory,
            });
        });
        return new QueryIntentExecutor(
            pathCache,
            new QueryTransformerService(new FilterTransformersWrap { Transformers = transformers }),
            observers: null);
    }

    /// <summary>The production transformer set for this table: tenant isolation and soft-delete.</summary>
    private IQueryIntentExecutor ScopedReads() =>
        Reads(new TenantFilterTransformer(), new SoftDeleteFilterTransformer());

    private static IDictionary<string, object?> Tenant(int tenantId) =>
        new Dictionary<string, object?> { ["tenant_id"] = tenantId };

    private static async Task<JsonElement> RunAsync(IQueryIntentExecutor reads, string input, int tenantId)
    {
        var result = await new AggregateChatConnector(reads)
            .ExecuteAsync(Tool, input, EndpointPath, Tenant(tenantId), CancellationToken.None);
        result.IsError.Should().BeFalse();
        return JsonDocument.Parse(result.TextPayload).RootElement.Clone();
    }

    private static Dictionary<string, double> SumByRegion(JsonElement payload) =>
        payload.GetProperty("groups").EnumerateArray().ToDictionary(
            g => g.GetProperty("group").GetProperty("region").GetString()!,
            g => g.GetProperty("measures").GetProperty("sum_total").GetDouble());

    private const string SumByRegionInput =
        """{"groupBy":["region"],"measures":[{"fn":"sum","column":"total"},{"fn":"count"}]}""";

    // ---- tenant and soft-delete scope ------------------------------------------------

    [Fact]
    public async Task Sum_by_region_sees_only_the_callers_tenant_and_no_soft_deleted_order()
    {
        var payload = await RunAsync(ScopedReads(), SumByRegionInput, tenantId: 1);

        SumByRegion(payload).Should().Equal(new Dictionary<string, double>
        {
            ["east"] = 900, ["north"] = 550, ["south"] = 105, ["west"] = 10,
        });
        payload.GetProperty("truncated").GetBoolean().Should().BeFalse();
        var text = payload.GetRawText();
        text.Should().NotContain(ForeignTotal, "tenant 2's order must not enter tenant 1's sums");
        text.Should().NotContain(DeletedTotal, "the soft-deleted order must not enter the sums");
    }

    [Fact]
    public async Task Whole_table_sum_is_the_callers_live_total()
    {
        var payload = await RunAsync(ScopedReads(), """{"measures":[{"fn":"sum","column":"total"}]}""", tenantId: 1);

        var group = payload.GetProperty("groups").EnumerateArray().Should().ContainSingle().Subject;
        group.GetProperty("measures").GetProperty("sum_total").GetDouble().Should().Be(1565);
    }

    [Fact]
    public async Task Control_the_other_tenant_and_the_deleted_order_are_otherwise_produced()
    {
        // Paired control for the absence facts above: the same tool reads tenant 2's 77777 for
        // tenant 2, and without the soft-delete transformer tenant 1's north sum carries 50000.
        SumByRegion(await RunAsync(ScopedReads(), SumByRegionInput, tenantId: 2))
            .Should().Equal(new Dictionary<string, double> { ["north"] = 77777 });
        SumByRegion(await RunAsync(Reads(new TenantFilterTransformer()), SumByRegionInput, tenantId: 1))["north"]
            .Should().Be(50550);
    }

    // ---- hidden column ---------------------------------------------------------------

    [Fact]
    public async Task A_hidden_column_in_groupBy_is_refused_naming_only_the_valid_columns()
    {
        var act = () => new AggregateChatConnector(ScopedReads()).ExecuteAsync(
            Tool, """{"groupBy":["unit_cost"],"measures":[{"fn":"count"}]}""", EndpointPath, Tenant(1), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<ChatToolInputException>()).Which.Message;
        refusal.Should().Be(
            "Unknown column 'unit_cost' in 'groupBy' on orders. " +
            "Valid columns: id, tenant_id, region, customer_id, total, order_date, deleted_at.");
    }

    [Fact]
    public async Task The_tool_schema_offers_no_hidden_column()
    {
        var reads = ScopedReads();
        var model = await reads.GetModelAsync(EndpointPath);
        var binding = ChatConnectorConfig.FromModel(model).Should().ContainSingle().Subject;

        var definition = new AggregateChatConnector(reads).GetToolDefinitions(model, binding).Should().ContainSingle().Subject;

        definition.Name.Should().Be(Tool);
        using var schema = JsonDocument.Parse(definition.InputSchemaJson);
        var groupBy = schema.RootElement.GetProperty("properties").GetProperty("groupBy").GetProperty("items").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        groupBy.Should().Equal("id", "tenant_id", "region", "customer_id", "total", "order_date", "deleted_at");
        definition.InputSchemaJson.Should().NotContain("unit_cost");
        definition.Description.Should().NotContain("unit_cost");
    }

    // ---- row ceiling -----------------------------------------------------------------

    [Fact]
    public async Task One_hundred_and_one_groups_return_one_hundred_flagged_truncated()
    {
        var payload = await RunAsync(ScopedReads(), """{"groupBy":["customer_id"],"measures":[{"fn":"count"}]}""", tenantId: 3);

        payload.GetProperty("groups").GetArrayLength().Should().Be(100);
        payload.GetProperty("returnedCount").GetInt32().Should().Be(100);
        payload.GetProperty("truncated").GetBoolean().Should().BeTrue();
        payload.GetProperty("message").GetString().Should().Contain("showing the first 100");
        payload.GetProperty("groups").EnumerateArray()
            .Select(g => g.GetProperty("group").GetProperty("customer_id").GetInt64())
            .Should().Equal(Enumerable.Range(1000, 100).Select(i => (long)i), "the window is ordered by the group key");
    }

    [Fact]
    public async Task The_cap_rides_on_the_query_not_on_the_rows_read_back()
    {
        // The payload alone cannot tell a capped query from an uncapped one cut after the
        // read: both show 100 groups and truncated. The row-ceiling rule is about the query,
        // so pin the limit the database receives: the page plus the sentinel.
        var recording = new LimitRecordingReads(ScopedReads());
        var connector = new AggregateChatConnector(recording);

        await connector.ExecuteAsync(Tool, """{"groupBy":["customer_id"],"measures":[{"fn":"count"}]}""",
            EndpointPath, Tenant(3), CancellationToken.None);
        await connector.ExecuteAsync(Tool, """{"groupBy":["customer_id"],"measures":[{"fn":"count"}],"limit":3}""",
            EndpointPath, Tenant(3), CancellationToken.None);

        recording.Limits.Should().Equal(101, 4);
    }

    private sealed class LimitRecordingReads : IQueryIntentExecutor
    {
        private readonly IQueryIntentExecutor _inner;
        public LimitRecordingReads(IQueryIntentExecutor inner) => _inner = inner;
        public List<int?> Limits { get; } = new();
        public Task<IDbModel> GetModelAsync(string? endpoint = null) => _inner.GetModelAsync(endpoint);
        public Task<IDbModel> GetModelAsync(string? endpoint, IDictionary<string, object?>? userContext) =>
            _inner.GetModelAsync(endpoint, userContext);
        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
        {
            Limits.Add(intent.Query.Limit);
            return _inner.ExecuteAsync(intent, cancellationToken);
        }
    }

    [Fact]
    public async Task Exactly_one_hundred_groups_are_complete()
    {
        var payload = await RunAsync(ScopedReads(), """{"groupBy":["customer_id"],"measures":[{"fn":"count"}]}""", tenantId: 4);

        payload.GetProperty("groups").GetArrayLength().Should().Be(100);
        payload.GetProperty("truncated").GetBoolean().Should().BeFalse("100 groups fit the cap; only the 101st is the sentinel");
        payload.TryGetProperty("message", out _).Should().BeFalse();
    }

    // ---- grain, orderBy and countDistinct ---------------------------------------------

    [Fact]
    public async Task Grain_quarter_ordered_by_sum_desc_limit_3_returns_the_seeded_top_3()
    {
        var payload = await RunAsync(ScopedReads(),
            """
            {"groupBy":["region"],
             "groupByGrain":[{"column":"order_date","grain":"quarter"}],
             "measures":[{"fn":"sum","column":"total"},{"fn":"countDistinct","column":"customer_id"}],
             "orderBy":[{"fn":"sum","column":"total","direction":"desc"}],
             "limit":3}
            """, tenantId: 1);

        var top = payload.GetProperty("groups").EnumerateArray().Select(g => (
            Region: g.GetProperty("group").GetProperty("region").GetString(),
            Quarter: g.GetProperty("group").GetProperty("order_date").GetString(),
            Sum: g.GetProperty("measures").GetProperty("sum_total").GetDouble(),
            Customers: g.GetProperty("measures").GetProperty("countDistinct_customer_id").GetInt32())).ToList();

        top.Should().Equal(
            ("east", "2025-04-01T00:00:00", 900d, 1),
            ("north", "2025-04-01T00:00:00", 400d, 1),
            ("north", "2025-01-01T00:00:00", 150d, 2));
        payload.GetProperty("truncated").GetBoolean().Should().BeTrue("Q2 south (70) and three more groups exist past the limit");
        payload.GetProperty("message").GetString().Should().Contain("raise limit");
    }

    [Fact]
    public async Task A_grain_on_a_non_date_column_is_refused_naming_the_date_columns()
    {
        var act = () => new AggregateChatConnector(ScopedReads()).ExecuteAsync(
            Tool, """{"groupByGrain":[{"column":"region","grain":"month"}],"measures":[{"fn":"count"}]}""",
            EndpointPath, Tenant(1), CancellationToken.None);

        (await act.Should().ThrowAsync<ChatToolInputException>()).Which.Message.Should().Be(
            "Column 'region' is not a date or date-time column, so it has no grain. " +
            "Date columns on 'orders': order_date, deleted_at.");
    }

    [Fact]
    public async Task A_pipeline_refusal_is_not_relabelled_model_visible()
    {
        // A tenant-less caller is refused by the tenant transformer with a message naming the
        // table and the context key. It must reach the tool loop as its own type, which feeds
        // the model only the type name; wrapping it in a ChatToolInputException would send that
        // text off-box.
        var act = () => new AggregateChatConnector(ScopedReads()).ExecuteAsync(
            Tool, """{"measures":[{"fn":"count"}]}""", EndpointPath, new Dictionary<string, object?>(), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.Should().NotBeOfType<ChatToolInputException>();
        thrown.Should().BeOfType<BifrostExecutionError>();
    }

    [Fact]
    public async Task An_unknown_argument_is_refused_with_the_valid_arguments()
    {
        var act = () => new AggregateChatConnector(ScopedReads()).ExecuteAsync(
            Tool, """{"measures":[{"fn":"count"}],"having":{}}""", EndpointPath, Tenant(1), CancellationToken.None);

        (await act.Should().ThrowAsync<ChatToolInputException>()).Which.Message.Should().Be(
            "Unknown argument 'having'. Valid arguments: groupBy, groupByGrain, measures, orderBy, filters, limit.");
    }
}
