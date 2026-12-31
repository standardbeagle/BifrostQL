using System.Text.Json;
using System.Text.Json.Nodes;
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
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The chat view tools (slice C2) over SQLite, through the real <see cref="QueryIntentExecutor"/>
/// with the tenant and soft-delete transformers: each <c>show_*</c> tool returns a view whose
/// spec is the shared fixture's (<c>tests/Shared/chat-view-spec</c>, the shape the SSE relay and
/// <c>@bifrostql/react</c> pin), a summary equal to the seeded aggregate, and a filter the client
/// can send back through GraphQL to read the same groups the model saw.
/// <para>Seed, tenant 1 live order lines: product 7 on 2025-04-10 (4000, sku "MUG-RED") and
/// 2025-06-01 (120.5, "MUG-BLUE"), product 3 on 2025-05-05 (2980.25, "TEE-L"); outside Q2,
/// product 7 on 2025-07-15 (9999). Tenant 1 also holds a soft-deleted product 3 line of 50000 in
/// Q2, and tenant 2 a product 7 line of 77777 in Q2. <c>unit_cost</c> and
/// <c>customer.email</c> are <c>visibility: hidden</c>. Sales orders, tenant 1: West Q1 1200,
/// East Q1 800.75, East Q2 310; tenant 2 West Q1 77777; tenant 3 has 21 regions.</para>
/// </summary>
public sealed class ViewChatConnectorTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string ForeignTotal = "77777";
    private const string DeletedTotal = "50000";
    private const string OutsideQ2Total = "9999";

    private readonly string _connString = $"Data Source=bifrost_view_chat_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "main.order_line { chat-connector: explore; tenant-filter: tenant_id; soft-delete: deleted_at }",
        "main.order_line.unit_cost { visibility: hidden }",
        "main.sales_order { chat-connector: explore; tenant-filter: tenant_id }",
        "main.customer { chat-connector: explore; tenant-filter: tenant_id }",
        "main.customer.email { visibility: hidden }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec(
            """
            CREATE TABLE order_line (
                id         INTEGER PRIMARY KEY,
                tenant_id  INTEGER NOT NULL,
                product_id INTEGER NOT NULL,
                sku        TEXT NOT NULL,
                line_total REAL NOT NULL,
                unit_cost  REAL NULL,
                order_date DATE NOT NULL,
                deleted_at DATETIME NULL
            )
            """);
        await Exec(
            """
            INSERT INTO order_line (id, tenant_id, product_id, sku, line_total, unit_cost, order_date, deleted_at) VALUES
                (1, 1, 7, 'MUG-RED',  4000,    3, '2025-04-10', NULL),
                (2, 1, 7, 'MUG-BLUE', 120.5,   3, '2025-06-01', NULL),
                (3, 1, 3, 'TEE-L',    2980.25, 9, '2025-05-05', NULL),
                (4, 1, 7, 'MUG-RED',  9999,    3, '2025-07-15', NULL),
                (5, 1, 3, 'TEE-L',    50000,   9, '2025-05-20', '2025-05-21 00:00:00'),
                (6, 2, 7, 'MUG-RED',  77777,   3, '2025-05-01', NULL)
            """);
        await Exec(
            """
            CREATE TABLE sales_order (
                id        INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                region    TEXT NOT NULL,
                quarter   TEXT NOT NULL,
                total     REAL NOT NULL
            )
            """);
        await Exec(
            """
            INSERT INTO sales_order (tenant_id, region, quarter, total) VALUES
                (1, 'West', 'Q1', 1200), (1, 'East', 'Q1', 800.75), (1, 'East', 'Q2', 310),
                (2, 'West', 'Q1', 77777)
            """);
        for (var i = 0; i < 21; i++)
            await Exec($"INSERT INTO sales_order (tenant_id, region, quarter, total) VALUES (3, 'r{i:D2}', 'Q1', 1)");
        await Exec("CREATE TABLE customer (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT NOT NULL, email TEXT NULL)");
        await Exec("INSERT INTO customer (id, tenant_id, name, email) VALUES (1, 1, 'Ada', 'ada@example.com'), (2, 2, 'Bob', 'bob@example.com')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private static IFilterTransformer[] Scope() => new IFilterTransformer[] { new TenantFilterTransformer(), new SoftDeleteFilterTransformer() };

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

    private static IDictionary<string, object?> Tenant(int tenantId) =>
        new Dictionary<string, object?> { ["tenant_id"] = tenantId };

    private static async Task<ChatToolResult> RunAsync(IQueryIntentExecutor reads, string tool, string input, int tenantId = 1)
    {
        var result = await new ViewChatConnector(reads).ExecuteAsync(tool, input, EndpointPath, Tenant(tenantId), CancellationToken.None);
        result.IsError.Should().BeFalse();
        return result;
    }

    private static JsonObject Payload(ChatToolResult result) => (JsonObject)JsonNode.Parse(result.TextPayload)!;

    private static JsonNode Fixture(string name) => JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-view-spec", name)))!;

    private static JsonNode? Node(JsonElement element) => JsonNode.Parse(element.GetRawText());

    // Web defaults: camelCase, as the SSE view event writes the preview (columns, rows, truncated).
    private static JsonNode? Node(object? value) => JsonSerializer.SerializeToNode(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private const string RevenueByProductQ2 =
        """
        {"table":"order_line","title":"Revenue by product, Q2 2025","chartType":"bar",
         "dimension":{"column":"product_id"},
         "measures":[{"fn":"sum","column":"line_total"}],
         "orderBy":{"measure":0,"direction":"desc"},"topN":10,
         "filters":{"order_date":{"_between":["2025-04-01","2025-06-30"]}}}
        """;

    // ---- show_chart: the fixture, the summary, the parity ------------------------------

    [Fact]
    public async Task Show_chart_returns_the_fixture_spec_and_preview()
    {
        var result = await RunAsync(Reads(Scope()), ChatViewTools.ShowChart, RevenueByProductQ2);

        var fixture = Fixture("chart.view.json");
        var view = result.View!;
        view.Kind.Should().Be(ChatViewKinds.Chart);
        view.Title.Should().Be(fixture["title"]!.GetValue<string>());
        JsonNode.DeepEquals(Node(view.Spec), fixture["spec"]).Should().BeTrue(
            $"the spec must be the fixture's; it was {view.Spec.GetRawText()}");
        JsonNode.DeepEquals(Node(view.Preview), fixture["preview"]).Should().BeTrue(
            $"the preview must be the fixture's; it was {JsonSerializer.Serialize(view.Preview)}");
    }

    [Fact]
    public async Task Show_chart_summary_is_the_callers_seeded_q2_revenue_by_product()
    {
        var payload = Payload(await RunAsync(Reads(Scope()), ChatViewTools.ShowChart, RevenueByProductQ2));

        Groups(payload).Should().Equal(new Dictionary<long, double> { [7] = 4120.5, [3] = 2980.25 });
        payload["truncated"]!.GetValue<bool>().Should().BeFalse();
        payload["viewId"]!.GetValue<string>().Should().MatchRegex("^v_[0-9a-f]{32}$");
        var text = payload.ToJsonString();
        text.Should().NotContain(ForeignTotal, "tenant 2's line must not enter tenant 1's sums");
        text.Should().NotContain(DeletedTotal, "the soft-deleted line must not enter the sums");
        text.Should().NotContain("14119", "the July line is outside the Q2 filter");
    }

    private static Dictionary<long, double> Groups(JsonObject payload) =>
        payload["groups"]!.AsArray().ToDictionary(
            g => g!["group"]!["product_id"]!.GetValue<long>(),
            g => g!["measures"]!["sum_line_total"]!.GetValue<double>());

    public static IEnumerable<object[]> ParityFilters() => new[]
    {
        new object[] { """{"order_date":{"_between":["2025-04-01","2025-06-30"]}}""" },
        new object[] { """{"line_total":{"_gte":100,"_lt":5000},"order_date":{"_gte":"2025-04-01"}}""" },
        new object[] { """{"sku":{"_contains":"MUG"}}""" },
        // Both bounds land exactly on a seeded date (2025-04-10, 2025-06-01).
        new object[] { """{"order_date":{"_between":["2025-04-10","2025-06-01"]}}""" },
        new object[] { """{"order_date":{"_eq":"2025-05-05"}}""" },
    };

    [Theory]
    [MemberData(nameof(ParityFilters))]
    public async Task The_specs_filter_through_GraphQL_Aggregate_returns_the_groups_the_model_saw(string filters)
    {
        var reads = Reads(Scope());
        var input = $$"""
            {"table":"order_line","chartType":"bar","dimension":{"column":"product_id"},
             "measures":[{"fn":"sum","column":"line_total"}],"filters":{{filters}}}
            """;
        var result = await RunAsync(reads, ChatViewTools.ShowChart, input);
        var modelSaw = Groups(Payload(result));
        modelSaw.Should().NotBeEmpty();

        // The client's request: the spec's filter as a variable of the spec's filter type.
        var source = result.View!.Spec.GetProperty("source");
        var filterType = source.GetProperty("filterType").GetString();
        var variables = new Inputs(new Dictionary<string, object?>
        {
            ["filter"] = new GraphQLSerializer().Deserialize<Inputs>(
                $$"""{"filter":{{source.GetProperty("filter").GetRawText()}}}""")!["filter"],
        });
        using var graphQl = await GraphQlAsync(reads,
            $"query($filter: {filterType}) {{ order_lineAggregate(filter: $filter, groupBy: [product_id]) {{ product_id _sum {{ line_total }} }} }}",
            variables);

        var clientSees = graphQl.RootElement.GetProperty("data").GetProperty("order_lineAggregate").EnumerateArray()
            .ToDictionary(g => g.GetProperty("product_id").GetInt64(), g => g.GetProperty("_sum").GetProperty("line_total").GetDouble());
        clientSees.Should().Equal(modelSaw);
    }

    [Fact]
    public async Task Control_without_the_filter_GraphQL_reads_the_july_line()
    {
        // Paired control for the parity facts: the filter is what keeps the July 9999 out, so a
        // spec that dropped it would read a different product 7 total.
        using var graphQl = await GraphQlAsync(Reads(Scope()),
            "{ order_lineAggregate(groupBy: [product_id]) { product_id _sum { line_total } } }", null);

        graphQl.RootElement.GetProperty("data").GetProperty("order_lineAggregate").EnumerateArray()
            .Single(g => g.GetProperty("product_id").GetInt64() == 7)
            .GetProperty("_sum").GetProperty("line_total").GetDouble().Should().Be(14119.5);
    }

    private async Task<JsonDocument> GraphQlAsync(IQueryIntentExecutor reads, string query, Inputs? variables)
    {
        var model = await reads.GetModelAsync(EndpointPath);
        var schema = DbSchema.FromModel(model);
        var transformers = new QueryTransformerService(new FilterTransformersWrap { Transformers = Scope() });
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Variables = variables;
            options.UserContext = Tenant(1);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, transformers),
            });
        });
        execution.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
    }

    // ---- show_grid --------------------------------------------------------------------

    [Fact]
    public async Task Show_grid_returns_the_fixture_spec_and_the_callers_first_rows()
    {
        var result = await RunAsync(Reads(Scope()), ChatViewTools.ShowGrid,
            """
            {"table":"order_line","title":"Order lines for product 7",
             "columns":["id","order_date","product_id","line_total"],
             "filters":{"product_id":{"_eq":7}},
             "sort":{"column":"order_date","direction":"desc"}}
            """);

        var fixture = Fixture("grid.view.json");
        result.View!.Kind.Should().Be(ChatViewKinds.Grid);
        JsonNode.DeepEquals(Node(result.View.Spec), fixture["spec"]).Should().BeTrue(
            $"the spec must be the fixture's; it was {result.View.Spec.GetRawText()}");

        var payload = Payload(result);
        payload["rows"]!.AsArray().Select(r => r!["line_total"]!.GetValue<double>())
            .Should().Equal(new[] { 9999d, 120.5, 4000 }, "tenant 1's live product 7 lines, newest first");
        payload["truncated"]!.GetValue<bool>().Should().BeFalse();
        payload.ToJsonString().Should().NotContain(ForeignTotal);
        result.View.Preview!.Columns.Should().Equal("id", "order_date", "product_id", "line_total");
        result.View.Preview.Rows.Should().HaveCount(3);
    }

    // ---- show_pivot -------------------------------------------------------------------

    [Fact]
    public async Task Show_pivot_returns_the_fixture_spec_and_the_callers_matrix()
    {
        var result = await RunAsync(Reads(Scope()), ChatViewTools.ShowPivot,
            """
            {"table":"sales_order","title":"Revenue by region and quarter",
             "rowKeys":["region"],"pivotColumn":"quarter","valueColumn":"total","aggregate":"sum"}
            """);

        var fixture = Fixture("pivot.view.json");
        JsonNode.DeepEquals(Node(result.View!.Spec), fixture["spec"]).Should().BeTrue(
            $"the spec must be the fixture's; it was {result.View.Spec.GetRawText()}");

        var payload = Payload(result);
        payload["columns"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("Q1", "Q2");
        var rows = payload["rows"]!.AsArray().ToDictionary(r => r!["region"]!.GetValue<string>(), r => r!["cells"]!);
        rows.Keys.Should().BeEquivalentTo(new[] { "East", "West" });
        rows["East"]["Q1"]!.GetValue<double>().Should().Be(800.75);
        rows["East"]["Q2"]!.GetValue<double>().Should().Be(310);
        rows["West"]["Q1"]!.GetValue<double>().Should().Be(1200);
        payload.ToJsonString().Should().NotContain(ForeignTotal);
        payload["truncated"]!.GetValue<bool>().Should().BeFalse();
        result.View.Preview!.Columns.Should().Equal("region", "Q1", "Q2");
    }

    [Fact]
    public async Task A_pivot_past_twenty_rows_returns_twenty_flagged_truncated()
    {
        var payload = Payload(await RunAsync(Reads(Scope()), ChatViewTools.ShowPivot,
            """{"table":"sales_order","rowKeys":["region"],"pivotColumn":"quarter","valueColumn":"total"}""", tenantId: 3));

        payload["rows"]!.AsArray().Select(r => r!["region"]!.GetValue<string>())
            .Should().Equal(Enumerable.Range(0, 20).Select(i => $"r{i:D2}"), "the first twenty regions, in key order");
        payload["truncated"]!.GetValue<bool>().Should().BeTrue("a 21st region exists");
    }

    [Fact]
    public async Task Control_twenty_pivot_rows_are_complete()
    {
        await Exec("DELETE FROM sales_order WHERE tenant_id = 3 AND region = 'r20'");
        var payload = Payload(await RunAsync(Reads(Scope()), ChatViewTools.ShowPivot,
            """{"table":"sales_order","rowKeys":["region"],"pivotColumn":"quarter","valueColumn":"total"}""", tenantId: 3));

        payload["rows"]!.AsArray().Should().HaveCount(20);
        payload["truncated"]!.GetValue<bool>().Should().BeFalse();
    }

    // ---- build_dashboard --------------------------------------------------------------

    [Fact]
    public async Task Build_dashboard_returns_the_fixture_spec_and_each_tiles_summary()
    {
        var result = await RunAsync(Reads(Scope()), ChatViewTools.BuildDashboard,
            """
            {"title":"Q2 review","tiles":[
              {"kind":"chart","args":{"table":"sales_order","chartType":"bar","dimension":{"column":"region"},
                                      "measures":[{"fn":"sum","column":"total"}]}},
              {"kind":"table","args":{"table":"customer","columns":["id","name"]}}]}
            """);

        var fixture = Fixture("dashboard.view.json");
        result.View!.Kind.Should().Be(ChatViewKinds.Dashboard);
        JsonNode.DeepEquals(Node(result.View.Spec), fixture["spec"]).Should().BeTrue(
            $"the spec must be the fixture's; it was {result.View.Spec.GetRawText()}");

        var tiles = Payload(result)["tiles"]!.AsArray();
        tiles[0]!["result"]!["groups"]!.AsArray().ToDictionary(
                g => g!["group"]!["region"]!.GetValue<string>(), g => g!["measures"]!["sum_total"]!.GetValue<double>())
            .Should().Equal(new Dictionary<string, double> { ["East"] = 1110.75, ["West"] = 1200 });
        tiles[1]!["result"]!["rows"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).Should().Equal("Ada");
        Payload(result).ToJsonString().Should().NotContain(ForeignTotal).And.NotContain("Bob");
    }

    [Fact]
    public async Task Nine_dashboard_tiles_are_refused_and_eight_are_built()
    {
        static string Tiles(int n) => "{\"title\":\"Many\",\"tiles\":[" + string.Join(",", Enumerable.Repeat(
            """{"kind":"chart","args":{"table":"sales_order","chartType":"bar","dimension":{"column":"region"},"measures":[{"fn":"count"}]}}""",
            n)) + "]}";

        var nine = () => new ViewChatConnector(Reads(Scope())).ExecuteAsync(
            ChatViewTools.BuildDashboard, Tiles(9), EndpointPath, Tenant(1), CancellationToken.None);
        (await nine.Should().ThrowAsync<ChatToolInputException>()).Which.Message.Should().Be(
            "A dashboard holds at most 8 tiles; this one has 9. Drop or combine tiles.");

        var eight = await RunAsync(Reads(Scope()), ChatViewTools.BuildDashboard, Tiles(8));
        eight.View!.Spec.GetProperty("tiles").GetArrayLength().Should().Be(8);
    }

    // ---- refusals the model reads ------------------------------------------------------

    private static async Task<string> RefusalAsync(IQueryIntentExecutor reads, string tool, string input)
    {
        var act = () => new ViewChatConnector(reads).ExecuteAsync(tool, input, EndpointPath, Tenant(1), CancellationToken.None);
        return (await act.Should().ThrowAsync<ChatToolInputException>()).Which.Message;
    }

    [Fact]
    public async Task An_unknown_table_is_refused_naming_the_tables_the_tools_serve()
    {
        (await RefusalAsync(Reads(Scope()), ChatViewTools.ShowGrid, """{"table":"secrets"}"""))
            .Should().Be("Unknown table 'secrets'. Tables: customer, order_line, sales_order.");
    }

    [Fact]
    public async Task A_hidden_column_is_refused_like_a_missing_one_and_the_choices_name_no_hidden_column()
    {
        var reads = Reads(Scope());
        (await RefusalAsync(reads, ChatViewTools.ShowGrid, """{"table":"order_line","columns":["id","unit_cost"]}"""))
            .Should().Be("Unknown column 'unit_cost' in 'columns' on order_line. " +
                         "Valid columns: id, tenant_id, product_id, sku, line_total, order_date, deleted_at.");
        (await RefusalAsync(reads, ChatViewTools.ShowChart,
                """{"table":"customer","chartType":"bar","dimension":{"column":"email"},"measures":[{"fn":"count"}]}"""))
            .Should().Be("Unknown column 'email' in 'dimension' on customer. Valid columns: id, tenant_id, name.");
        (await RefusalAsync(reads, ChatViewTools.ShowPivot,
                """{"table":"order_line","rowKeys":["product_id"],"pivotColumn":"sku","valueColumn":"unit_cost"}"""))
            .Should().Be("Unknown column 'unit_cost' in 'valueColumn' on order_line. " +
                         "Valid columns: id, tenant_id, product_id, sku, line_total, order_date, deleted_at.");
    }

    [Fact]
    public async Task An_unknown_chart_type_is_refused_with_the_chart_types()
    {
        (await RefusalAsync(Reads(Scope()), ChatViewTools.ShowChart,
                """{"table":"sales_order","chartType":"radar","dimension":{"column":"region"},"measures":[{"fn":"count"}]}"""))
            .Should().Be("Unknown chart type 'radar'. Chart types: bar, bar-stacked, bar-100, line, area, area-stacked, " +
                         "combo, pie, sankey, treemap, scatter, funnel, waterfall, kpi, gauge.");
    }

    [Fact]
    public async Task A_measure_on_a_non_numeric_column_is_refused_naming_the_numeric_columns()
    {
        var reads = Reads(Scope());
        var chart = await RefusalAsync(reads, ChatViewTools.ShowChart,
            """{"table":"order_line","chartType":"bar","dimension":{"column":"product_id"},"measures":[{"fn":"sum","column":"sku"}]}""");
        chart.Should().StartWith("Column 'sku' (").And.Contain("is not numeric, so 'sum' cannot aggregate it.");
        chart.Should().Contain("line_total").And.NotContain("unit_cost");

        var pivot = await RefusalAsync(reads, ChatViewTools.ShowPivot,
            """{"table":"order_line","rowKeys":["product_id"],"pivotColumn":"order_date","valueColumn":"sku","aggregate":"avg"}""");
        pivot.Should().StartWith("Column 'sku' (").And.Contain("is not numeric, so 'avg' cannot aggregate it.");
        pivot.Should().Contain("line_total").And.NotContain("unit_cost");
    }

    [Fact]
    public async Task A_bad_tile_is_refused_naming_the_tile()
    {
        (await RefusalAsync(Reads(Scope()), ChatViewTools.BuildDashboard,
                """{"title":"T","tiles":[{"kind":"chart","args":{"table":"sales_order","chartType":"radar","measures":[{"fn":"count"}]}}]}"""))
            .Should().StartWith("Tile 1: Unknown chart type 'radar'.");
    }

    [Fact]
    public async Task A_pipeline_refusal_reaches_the_tool_loop_as_its_own_type()
    {
        // A tenant-less caller is refused by the tenant transformer with text naming the table and
        // context key. It must not be relabelled model-visible: the loop feeds the model its type name.
        var act = () => new ViewChatConnector(Reads(Scope())).ExecuteAsync(
            ChatViewTools.ShowChart, RevenueByProductQ2, EndpointPath, new Dictionary<string, object?>(), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.Should().NotBeOfType<ChatToolInputException>();
        thrown.Should().BeOfType<BifrostExecutionError>();
    }

    // ---- the pivot intent seam --------------------------------------------------------

    private static async Task<IReadOnlyDictionary<string, object?>> PivotIntentAsync(
        IQueryIntentExecutor reads, string valueColumn, int tenantId)
    {
        var model = await reads.GetModelAsync(EndpointPath, Tenant(tenantId));
        var table = model.GetTableFromDbName("main", "order_line");
        var request = PivotRequest.Create(
            new[] { table.ColumnLookup["product_id"] }, table.ColumnLookup["sku"],
            table.ColumnLookup[valueColumn], "sum", filter: null);
        return await reads.ExecutePivotAsync(new PivotIntent
        {
            Table = table,
            Request = request,
            UserContext = Tenant(tenantId),
            Endpoint = EndpointPath,
        });
    }

    [Fact]
    public async Task The_pivot_intent_refuses_a_hidden_column_itself()
    {
        // The view validator never builds this request; another host caller of the seam can, so
        // the seam refuses the hidden column on its own, as a query intent does.
        var reads = Reads(Scope());
        var act = () => PivotIntentAsync(reads, "unit_cost", tenantId: 1);

        var thrown = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        thrown.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        thrown.Message.Should().NotContain("unit_cost");
    }

    [Fact]
    public async Task Control_the_pivot_intent_reads_a_visible_column_under_the_callers_scope()
    {
        var payload = await PivotIntentAsync(Reads(Scope()), "line_total", tenantId: 1);

        var json = JsonSerializer.Serialize(payload);
        // Tenant 1's live lines: product 7 MUG-RED 4000 + 9999, MUG-BLUE 120.5; product 3 TEE-L 2980.25.
        json.Should().Contain("\"MUG-RED\":13999").And.Contain("\"MUG-BLUE\":120.5").And.Contain("\"TEE-L\":2980.25");
        json.Should().NotContain("77777", "tenant 2's line is filtered out").And.NotContain("50000", "the soft-deleted line is filtered out");
    }

    // ---- the tool set -----------------------------------------------------------------

    [Fact]
    public async Task The_view_tools_are_model_scoped_and_name_no_hidden_column()
    {
        var reads = Reads(Scope());
        var model = await reads.GetModelAsync(EndpointPath);
        var tools = new ChatConnectorRegistry(new IChatConnector[] { new ViewChatConnector(reads) }).BuildToolSet(model);

        tools.Definitions.Select(d => d.Name).Should().Equal(
            "show_grid", "show_chart", "show_pivot", "build_dashboard", "pin_to_dashboard");
        foreach (var definition in tools.Definitions)
        {
            (definition.Description + definition.InputSchemaJson).Should().NotContain("unit_cost").And.NotContain("email");
        }
        // Paired control: the visible columns are named, so the absence above is the hidden rule.
        var chart = tools.Definitions.Single(d => d.Name == "show_chart");
        chart.Description.Should().Contain("order_line (columns: id, tenant_id, product_id, sku, line_total, order_date, deleted_at;");
        chart.Description.Should().Contain("customer (columns: id, tenant_id, name;");
        using var schema = JsonDocument.Parse(chart.InputSchemaJson);
        schema.RootElement.GetProperty("properties").GetProperty("table").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()).Should().Equal("customer", "order_line", "sales_order");
    }

    [Fact]
    public void A_model_without_explore_tables_gets_no_view_tools()
    {
        var model = Substitute.For<IDbModel>();
        new ViewChatConnector(Substitute.For<IQueryIntentExecutor>())
            .GetModelToolDefinitions(model, Array.Empty<ChatConnectorBinding>()).Should().BeEmpty();
    }

    // ---- pin_to_dashboard writes nothing ------------------------------------------------

    [Fact]
    public async Task Pin_to_dashboard_returns_a_proposal_and_reads_and_writes_nothing()
    {
        var before = await RowCountsAsync();
        var reads = new CountingReads(Reads(Scope()));
        var connector = new ViewChatConnector(reads);
        var viewId = (await connector.ExecuteAsync(ChatViewTools.ShowGrid, """{"table":"customer"}""",
            EndpointPath, Tenant(1), CancellationToken.None)).View!.ViewId;
        var shown = reads.Calls;
        shown.Should().BeGreaterThan(0, "control: the counter sees a view tool's reads");

        var result = await connector.ExecuteAsync(ChatViewTools.PinToDashboard,
            $$"""{"viewId":"{{viewId}}","dashboard":"Q2 review","title":"Top products"}""",
            EndpointPath, Tenant(1), CancellationToken.None);

        result.PinProposal!.ViewId.Should().Be(viewId);
        result.PinProposal.Dashboard.Should().Be("Q2 review");
        result.PinProposal.Title.Should().Be("Top products");
        result.View.Should().BeNull();
        Payload(result)["proposed"]!.GetValue<bool>().Should().BeTrue();
        reads.Calls.Should().Be(shown, "a pin proposal touches no data");
        (await RowCountsAsync()).Should().Equal(before, "a pin proposal writes nothing");
    }

    [Fact]
    public void The_shown_views_forget_the_oldest_past_their_capacity()
    {
        var views = new ShownChatViews();
        var conversation = new ShownChatViews.Conversation(EndpointPath, "7");
        for (var i = 0; i <= ShownChatViews.Capacity; i++)
            views.Add($"v{i}", conversation);

        views.Contains("v0", conversation).Should().BeFalse();
        views.Contains("v1", conversation).Should().BeTrue();
        views.Contains($"v{ShownChatViews.Capacity}", conversation).Should().BeTrue();
    }

    [Fact]
    public async Task A_pin_with_a_malformed_view_id_is_refused()
    {
        (await RefusalAsync(Reads(Scope()), ChatViewTools.PinToDashboard, """{"viewId":"latest","dashboard":"Q2"}"""))
            .Should().Be("'viewId' must be the viewId of a view shown earlier in this conversation ('v_' and 32 hex digits).");
    }

    private async Task<Dictionary<string, long>> RowCountsAsync()
    {
        var counts = new Dictionary<string, long>();
        var tables = new List<string>();
        await using (var list = new SqliteCommand("SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name", _keepAlive))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        tables.Should().Contain("order_line");
        foreach (var table in tables)
        {
            await using var count = new SqliteCommand($"SELECT COUNT(*) FROM \"{table}\"", _keepAlive);
            counts[table] = (long)(await count.ExecuteScalarAsync())!;
        }
        return counts;
    }

    private sealed class CountingReads : IQueryIntentExecutor
    {
        private readonly IQueryIntentExecutor _inner;
        public CountingReads(IQueryIntentExecutor inner) => _inner = inner;
        public int Calls { get; private set; }
        public Task<IDbModel> GetModelAsync(string? endpoint = null) { Calls++; return _inner.GetModelAsync(endpoint); }
        public Task<IDbModel> GetModelAsync(string? endpoint, IDictionary<string, object?>? userContext)
        {
            Calls++;
            return _inner.GetModelAsync(endpoint, userContext);
        }
        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _inner.ExecuteAsync(intent, cancellationToken);
        }
        public Task<IReadOnlyDictionary<string, object?>> ExecutePivotAsync(PivotIntent intent, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _inner.ExecutePivotAsync(intent, cancellationToken);
        }
    }
}
