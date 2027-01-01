using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// A declarative tool document that cannot work stops the host at start, naming the tool and the
/// mistake, instead of a healthy host whose <c>initialize</c>, <c>tools/list</c> or call then fails
/// for every caller. Also: a call carrying an argument the tool does not declare is refused.
/// </summary>
public sealed class DeclarativeToolStartupTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string OtherPath = "/other";

    private readonly string _connString = $"Data Source=mcp_toolstart_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly string _otherConnString = $"Data Source=mcp_toolstart_b_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly List<IHost> _hosts = new();
    private SqliteConnection _keepAlive = null!;
    private SqliteConnection _otherKeepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await ExecAsync(_keepAlive,
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id), " +
            "status TEXT NOT NULL, total REAL NOT NULL, region TEXT NOT NULL DEFAULT 'west');" +
            "INSERT INTO customers(id, name) VALUES (1, 'Acme Corp');" +
            "INSERT INTO orders(id, customer_id, status, total) VALUES (1, 1, 'open', 10.0);" +
            "CREATE TABLE students (tenant_id INTEGER NOT NULL, id INTEGER NOT NULL, PRIMARY KEY (tenant_id, id));" +
            "CREATE TABLE courses (tenant_id INTEGER NOT NULL, id INTEGER NOT NULL, PRIMARY KEY (tenant_id, id));" +
            "CREATE TABLE enrollments (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, student_id INTEGER NOT NULL, course_id INTEGER NOT NULL, " +
            "FOREIGN KEY (tenant_id, student_id) REFERENCES students(tenant_id, id), " +
            "FOREIGN KEY (tenant_id, course_id) REFERENCES courses(tenant_id, id));");
        _otherKeepAlive = new SqliteConnection(_otherConnString);
        await _otherKeepAlive.OpenAsync();
        await ExecAsync(_otherKeepAlive, "CREATE TABLE gadgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL);");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        await _keepAlive.DisposeAsync();
        await _otherKeepAlive.DisposeAsync();
    }

    // ---- documents ---------------------------------------------------------

    private static string Document(params string[] tools) =>
        $$"""{ "version": 1, "tools": [{{string.Join(",", tools)}}] }""";

    private static string ReadTool(
        string name = "get_customer", string idType = "id", string? include = null,
        string paramDescription = "\"description\": \"Customer primary key.\"") => $$"""
        {
          "name": "{{name}}", "description": "One customer with their orders.",
          "params": { "customerId": { "type": "{{idType}}", {{paramDescription}} } },
          "root": { "table": "main.customers", "byId": "customerId", "fields": ["id", "name"] }
          {{(include is null ? "" : $", \"include\": [{include}]")}}
        }
        """;

    private const string CreateOrder = """
        {
          "name": "create_order", "description": "Open a new order for a customer.",
          "params": { "customerId": { "type": "int", "description": "Customer of the order." } },
          "mutation": { "table": "main.orders", "action": "insert",
                        "values": { "customer_id": "$customerId", "status": "open", "total": 1 } }
        }
        """;

    private static string Include(string body) => $$"""{ "relation": "orders", "as": "orders", {{body}} }""";

    // ---- the document is refused at start -----------------------------------

    [Theory]
    [InlineData("\"Full\"")]
    [InlineData("\"summary\"")]
    [InlineData("\"\"")]
    [InlineData("true")]
    public async Task A_detailGate_that_is_not_full_stops_the_host(string gate)
    {
        await RefusesToStart(Document(ReadTool(include: Include($"\"fields\": [\"id\"], \"detailGate\": {gate}"))),
            "get_customer", "detailGate", "\"full\"");
    }

    [Theory]
    [InlineData("int")]
    [InlineData("string")]
    public async Task A_byId_parameter_that_is_not_an_id_stops_the_host(string type)
    {
        await RefusesToStart(Document(ReadTool(idType: type)), "get_customer", "root.byId", "must have type 'id'");
    }

    [Theory]
    [InlineData("\"fields\": [\"id\"], \"sort\": \"-idd\"", "include[0].sort", "idd")]
    [InlineData("\"fields\": [\"id\"], \"filter\": { \"status\": { \"_equals\": \"open\" } }", "include[0].filter", "_equals")]
    [InlineData("\"fields\": [\"id\"], \"filter\": { \"status\": \"open\" }", "include[0].filter", "operator object")]
    [InlineData("\"fields\": [\"id\"], \"filter\": {}", "include[0].filter", "empty")]
    [InlineData("\"fields\": [\"id\"], \"filter\": \"status\"", "include[0].filter", "JSON object")]
    [InlineData("\"fields\": [\"id\"], \"filter\": { \"total\": { \"_between\": [1] } }", "include[0].filter", "_between")]
    [InlineData("\"aggregate\": { \"count\": true }, \"filter\": { \"status\": { \"_in\": \"open\" } }", "include[0].filter", "_in")]
    public async Task An_include_that_does_not_compile_stops_the_host(string body, string path, string mistake)
    {
        await RefusesToStart(Document(ReadTool(include: Include(body))), "get_customer", path, mistake);
    }

    [Theory]
    [InlineData("\"limit\": 3", "neither")]
    [InlineData("\"aggregate\": {}", "neither")]
    [InlineData("\"aggregate\": { \"count\": false }", "neither")]
    [InlineData("\"fields\": []", "at least one column")]
    public async Task An_include_that_returns_nothing_stops_the_host(string body, string mistake)
    {
        await RefusesToStart(Document(ReadTool(include: Include(body))), "get_customer", "include", mistake);
    }

    [Theory]
    [InlineData("orders", "\"fields\": [\"id\"]", "orders", "\"fields\": [\"status\"]", "'orders'")]
    [InlineData("name", "\"fields\": [\"id\"]", "other", "\"fields\": [\"status\"]", "'name'")]
    [InlineData("a", "\"aggregate\": { \"count\": true }", "a_count", "\"fields\": [\"status\"]", "'a_count'")]
    public async Task Two_results_under_one_name_stop_the_host(
        string first, string firstBody, string second, string secondBody, string clash)
    {
        var include = $$"""{ "relation": "orders", "as": "{{first}}", {{firstBody}} }, { "relation": "orders", "as": "{{second}}", {{secondBody}} }""";

        await RefusesToStart(Document(ReadTool(include: include)), "get_customer", "more than once", clash);
    }

    [Fact]
    public async Task A_duplicate_tool_name_stops_the_host()
    {
        await RefusesToStart(Document(ReadTool(), ReadTool()), "get_customer", "more than once");
    }

    [Fact]
    public async Task A_built_in_tool_name_stops_the_host()
    {
        await RefusesToStart(Document(ReadTool("bifrost_query")), "bifrost_query", "built-in");
    }

    [Fact]
    public async Task A_surface_past_the_hard_cap_stops_the_host()
    {
        var auth = Auth(hardCap: 7);

        await RefusesToStart(Document(ReadTool("get_one"), ReadTool("get_two")), auth, "8 tools", "hard cap of 7");
    }

    [Fact]
    public async Task A_hard_cap_below_the_built_in_tools_stops_the_host_without_a_document()
    {
        var start = () => StartAsync(document: null, Auth(hardCap: 5));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*hard cap of 5*");
    }

    [Fact]
    public async Task Write_tools_count_against_the_cap_only_with_writes_on()
    {
        // 6 built-ins + 1 read tool; writes on adds 3 built-ins and the declared write tool.
        var document = Document(ReadTool(), CreateOrder);
        await StartAsync(document, Auth(hardCap: 7));

        await RefusesToStart(document, Auth(hardCap: 10, writes: true), "11 tools", "hard cap of 10");
    }

    [Fact]
    public async Task A_valid_document_starts_and_lists_and_answers()
    {
        var include = Include("\"fields\": [\"id\", \"status\"], \"sort\": \"-id\", \"filter\": { \"total\": { \"_between\": [1, 100] } }, \"detailGate\": \"full\"");
        var host = await StartAsync(Document(ReadTool(include: include)), Auth());
        await using var client = await ConnectAsync(host);

        (await client.ListToolsAsync()).Select(t => t.Name).Should().Contain("get_customer");
        var result = await client.CallToolAsync("get_customer",
            new Dictionary<string, object?> { ["customerId"] = 1, ["detail"] = "full" });

        result.IsError.Should().NotBe(true, Text(result));
        result.StructuredContent!.Value.GetProperty("data").GetProperty("orders").GetArrayLength().Should().Be(1);
    }

    // ---- the model of the endpoint and profile served -------------------------

    [Fact]
    public async Task On_a_multi_endpoint_host_the_document_is_checked_against_the_endpoint_the_mount_serves()
    {
        const string gadgets = """
            {
              "name": "get_gadget", "description": "One gadget by primary key.",
              "params": { "gadgetId": { "type": "id", "description": "Gadget primary key." } },
              "root": { "table": "main.gadgets", "byId": "gadgetId", "fields": ["id", "name"] }
            }
            """;

        var host = await StartAsync(Document(gadgets), Auth(), endpoint: OtherPath, twoEndpoints: true);

        await using var client = await ConnectAsync(host);
        (await client.ListToolsAsync()).Select(t => t.Name).Should().Contain("get_gadget");

        // A reload of the endpoint the tools are not served from is none of their business.
        var reload = await host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(EndpointPath);
        reload.Succeeded.Should().BeTrue();

        var wrong = () => StartAsync(Document(ReadTool()), Auth(), endpoint: OtherPath, twoEndpoints: true);
        await wrong.Should().ThrowAsync<InvalidOperationException>().WithMessage("*get_customer*main.customers*");
    }

    [Fact]
    public async Task The_stdio_adapters_endpoint_is_the_one_checked()
    {
        var wrong = () => StartAsync(Document(ReadTool()), mcpHttp: null, twoEndpoints: true,
            configure: services =>
            {
                services.AddSingleton(new McpAuthOptions { Endpoint = OtherPath });
                services.AddSingleton<BifrostMcpAdapter>();
            });

        await wrong.Should().ThrowAsync<InvalidOperationException>().WithMessage("*get_customer*main.customers*");
    }

    [Fact]
    public async Task The_document_is_checked_against_the_pinned_profiles_model()
    {
        var registry = new BifrostProfileRegistry();
        registry.Add(new BifrostProfile { Name = "narrow" });
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton(registry);
            services.AddSingleton<IQueryIntentExecutor>(new ProfileModelExecutor(
                baseModel: Model("id", "name"), profileModel: Model("id")));
            services.AddBifrostMcpTools(_ => Task.FromResult<Stream>(
                new MemoryStream(Encoding.UTF8.GetBytes(Document(ReadTool())))), "profile document");
            services.AddBifrostMcpHttp(new McpAuthOptions { Profile = "narrow" });
        }).Build();

        var start = () => host.StartAsync();

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*get_customer*'name'*");
    }

    // ---- a later model --------------------------------------------------------

    [Fact]
    public async Task A_reload_that_drops_a_sort_column_fails()
    {
        var include = Include("\"fields\": [\"id\"], \"sort\": \"total\"");
        var host = await StartAsync(Document(ReadTool(include: include)), Auth());
        var executor = host.Services.GetRequiredService<IQueryIntentExecutor>();
        await executor.GetModelAsync(EndpointPath);
        await ExecAsync(_keepAlive, "ALTER TABLE orders DROP COLUMN total");

        var result = await host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync(EndpointPath);

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task After_a_reset_that_drops_a_sort_column_only_that_tool_is_withheld()
    {
        var include = Include("\"fields\": [\"id\"], \"sort\": \"total\"");
        var host = await StartAsync(Document(ReadTool("get_sorted", include: include), ReadTool()), Auth());
        await ExecAsync(_keepAlive, "ALTER TABLE orders DROP COLUMN total");
        host.Services.GetRequiredService<PathCache<Inputs>>().Reset(EndpointPath);

        await using var client = await ConnectAsync(host);
        var listed = (await client.ListToolsAsync()).Select(t => t.Name);

        listed.Should().Contain("get_customer").And.NotContain("get_sorted");
    }

    [Fact]
    public async Task A_table_the_caller_may_not_read_does_not_break_the_list_for_the_other_tools()
    {
        const string orders = """
            {
              "name": "get_order", "description": "One order by primary key.",
              "params": { "orderId": { "type": "id", "description": "Order primary key." } },
              "root": { "table": "main.orders", "byId": "orderId", "fields": ["id", "status"] }
            }
            """;
        var host = await StartAsync(Document(orders, ReadTool()), Auth(),
            metadata: new[] { "*.orders { policy-actions: create }" });
        await using var client = await ConnectAsync(host);

        (await client.ListToolsAsync()).Select(t => t.Name).Should().Contain("get_customer");
        var served = await client.CallToolAsync("get_customer", new Dictionary<string, object?> { ["customerId"] = 1 });
        served.IsError.Should().NotBe(true, Text(served));
        var denied = await client.CallToolAsync("get_order", new Dictionary<string, object?> { ["orderId"] = 1 });
        denied.IsError.Should().BeTrue();
        Text(denied).Should().StartWith("access_denied:").And.NotContain("orders");
    }

    // ---- warnings reach the application's log, once ----------------------------

    [Fact]
    public async Task Document_and_budget_warnings_are_logged_once_at_start()
    {
        var host = await StartAsync(Document(ReadTool(paramDescription: "\"table\": \"main.customers\"")), Auth(warnAt: 5));
        for (var connection = 0; connection < 2; connection++)
        {
            await using var client = await ConnectAsync(host);
            await client.ListToolsAsync();
        }

        var warnings = host.Services.GetFakeLogCollector().GetSnapshot()
            .Where(r => r.Level == LogLevel.Warning).Select(r => r.Message).ToList();

        warnings.Should().ContainSingle(m => m.Contains("has no description"))
            .Which.Should().Contain("get_customer").And.Contain("customerId");
        warnings.Should().ContainSingle(m => m.Contains("over the warn threshold"));
    }

    // ---- an argument the tool does not declare --------------------------------

    [Fact]
    public async Task A_declared_write_tool_refuses_an_unknown_argument_and_writes_nothing()
    {
        var host = await StartAsync(Document(CreateOrder), Auth(writes: true));
        await using var client = await ConnectAsync(host);

        var result = await client.CallToolAsync("create_order",
            new Dictionary<string, object?> { ["customerId"] = 1, ["region"] = "east" });

        result.IsError.Should().BeTrue();
        Text(result).Should().Be(
            "Tool 'create_order' does not take the argument 'region'. It takes: customerId. Nothing was run.");
        (await ScalarAsync("SELECT COUNT(*) FROM orders")).Should().Be(1);
    }

    [Theory]
    [InlineData("get_customer", "region", "region", "customerId")]
    [InlineData("get_customer", "detail", "detail", "customerId")]
    [InlineData("bifrost_query", "where", "where", "table, filter, fields, sort, page, detail")]
    [InlineData("bifrost_row_context", "depth", "depth", "table, id")]
    [InlineData("bifrost_schema_overview", "table", "table", "detail")]
    public async Task A_read_tool_refuses_an_unknown_argument(string tool, string argument, string named, string takes)
    {
        var host = await StartAsync(Document(ReadTool()), Auth());
        await using var client = await ConnectAsync(host);
        var arguments = new Dictionary<string, object?> { [argument] = "x" };
        if (tool == "get_customer") arguments["customerId"] = 1;
        if (tool is "bifrost_query" or "bifrost_row_context") arguments["table"] = "customers";
        if (tool == "bifrost_row_context") arguments["id"] = 1;

        var result = await client.CallToolAsync(tool, arguments);

        result.IsError.Should().BeTrue();
        Text(result).Should().Be(
            $"Tool '{tool}' does not take the argument '{named}'. It takes: {takes}. Nothing was run.");
    }

    [Fact]
    public async Task A_built_in_write_tool_refuses_an_unknown_argument_and_writes_nothing()
    {
        var host = await StartAsync(document: null, Auth(writes: true));
        await using var client = await ConnectAsync(host);

        var result = await client.CallToolAsync("bifrost_insert", new Dictionary<string, object?>
        {
            ["table"] = "customers",
            ["values"] = new Dictionary<string, object?> { ["id"] = 2, ["name"] = "Globex" },
            ["dryRun"] = true,
        });

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain("does not take the argument 'dryRun'");
        (await ScalarAsync("SELECT COUNT(*) FROM customers")).Should().Be(1);
    }

    [Fact]
    public async Task An_unknown_property_inside_an_argument_object_is_refused()
    {
        var host = await StartAsync(document: null, Auth());
        await using var client = await ConnectAsync(host);

        var result = await client.CallToolAsync("bifrost_query", new Dictionary<string, object?>
        {
            ["table"] = "customers",
            ["page"] = new Dictionary<string, object?> { ["size"] = 1 },
        });

        result.IsError.Should().BeTrue();
        Text(result).Should().Be(
            "Tool 'bifrost_query' does not take the argument 'page.size'. It takes: page.limit, page.cursor. Nothing was run.");
    }

    [Fact]
    public async Task A_detail_argument_that_is_not_a_string_is_refused()
    {
        var include = Include("\"fields\": [\"id\"], \"detailGate\": \"full\"");
        var host = await StartAsync(Document(ReadTool(include: include)), Auth());
        await using var client = await ConnectAsync(host);

        var result = await client.CallToolAsync("get_customer",
            new Dictionary<string, object?> { ["customerId"] = 1, ["detail"] = true });

        result.IsError.Should().BeTrue();
        Text(result).Should().StartWith("Invalid detail");
    }

    // ---- host -------------------------------------------------------------------

    private static McpAuthOptions Auth(int hardCap = 24, int warnAt = 12, bool writes = false) => new()
    {
        Mode = McpAuthMode.AnonymousDev,
        EnableWrites = writes,
        ToolPolicy = new McpToolPolicyOptions
        {
            Budget = new McpToolBudgetOptions { HardCap = hardCap, WarnThreshold = warnAt },
        },
    };

    // The rule the include needs is refused when the model loads, before any tool is read.
    [Fact]
    public async Task A_many_to_many_include_over_a_composite_key_stops_the_host()
    {
        const string tool = """
            {
              "name": "get_student", "description": "One student with their courses.",
              "params": { "key": { "type": "id", "description": "Primary key." } },
              "root": { "table": "main.students", "byId": "key", "fields": ["id"] },
              "include": [ { "relation": "courses", "as": "courses", "aggregate": { "count": true } } ]
            }
            """;
        var start = () => StartAsync(Document(tool), Auth(),
            metadata: ["main.students { many-to-many: courses:enrollments }"]);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().ContainAll("main.students [many-to-many]", "enrollments", "composite foreign key");
    }

    private Task RefusesToStart(string document, params string[] named) => RefusesToStart(document, Auth(), named);

    [Theory]
    [InlineData("\"region\": { \"type\": \"string\", \"description\": \"Region.\" }", "region")]
    [InlineData("\"detail\": { \"type\": \"enum\", \"values\": [\"summary\", \"full\"], \"description\": \"Detail.\" }", "detail")]
    public async Task A_parameter_that_is_declared_and_never_used_stops_the_host(string parameter, string name)
    {
        var read = ReadTool().Replace("\"params\": {", "\"params\": { " + parameter + ",");
        await RefusesToStart(Document(read), "get_customer", $"params.{name}", "never used");
    }

    [Fact]
    public async Task A_write_parameter_that_is_declared_and_never_used_stops_the_host()
    {
        var write = CreateOrder.Replace("\"params\": {",
            "\"params\": { \"region\": { \"type\": \"string\", \"description\": \"Region.\" },");
        await RefusesToStart(Document(write), "create_order", "params.region", "never used");
    }

    [Theory]
    [InlineData("int", "\"5\"")]
    [InlineData("int", "1.5")]
    [InlineData("number", "true")]
    [InlineData("bool", "\"true\"")]
    [InlineData("string", "5")]
    public async Task A_default_that_is_not_of_the_declared_type_stops_the_host(string type, string value)
    {
        var write = CreateOrder.Replace("\"type\": \"int\",", $"\"type\": \"{type}\", \"default\": {value},");
        await RefusesToStart(Document(write), "create_order", "params.customerId.default", $"'{type}'");
    }

    [Fact]
    public async Task A_default_on_the_byId_parameter_of_a_read_stops_the_host()
    {
        var read = ReadTool().Replace("\"type\": \"id\",", "\"type\": \"id\", \"default\": 1,");
        await RefusesToStart(Document(read), "get_customer", "params.customerId.default", "byId");
    }

    [Fact]
    public async Task A_default_on_the_byId_parameter_of_a_write_stops_the_host()
    {
        const string delete = """
            {
              "name": "delete_order", "description": "Delete an order.",
              "params": { "orderId": { "type": "id", "default": 1, "description": "Order." } },
              "mutation": { "table": "main.orders", "action": "delete", "byId": "orderId" }
            }
            """;
        await RefusesToStart(Document(delete), "delete_order", "params.orderId.default", "byId");
    }

    [Theory]
    [InlineData("sum", "status")]
    [InlineData("avg", "region")]
    public async Task A_sum_or_avg_of_a_column_that_is_not_numeric_stops_the_host(string operation, string column)
    {
        await RefusesToStart(
            Document(ReadTool(include: Include($"\"aggregate\": {{ \"{operation}\": \"{column}\" }}"))),
            "get_customer", $"include[0].aggregate.{operation}", column, "not numeric");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_limit_below_one_stops_the_host(int limit)
    {
        await RefusesToStart(Document(ReadTool(include: Include($"\"fields\": [\"id\"], \"limit\": {limit}"))),
            "get_customer", "limit", "at least 1");
    }

    [Theory]
    [InlineData("{ \"status\": { \"_eq\": \"$customerId\" } }")]
    [InlineData("{ \"status\": { \"_in\": [\"open\", \"$customerId\"] } }")]
    [InlineData("{ \"and\": [ { \"status\": { \"_neq\": \"$customerId\" } } ] }")]
    public async Task A_parameter_reference_in_an_include_filter_stops_the_host(string filter)
    {
        await RefusesToStart(
            Document(ReadTool(include: Include($"\"fields\": [\"id\"], \"filter\": {filter}"))),
            "get_customer", "include[0].filter", "$customerId");
    }

    [Fact]
    public async Task A_dollar_text_that_names_no_parameter_is_a_literal()
    {
        await StartAsync(
            Document(ReadTool(include: Include("\"fields\": [\"id\"], \"filter\": { \"status\": { \"_eq\": \"$open\" } }"))),
            Auth());
    }

    private async Task RefusesToStart(string document, McpAuthOptions auth, params string[] named)
    {
        var start = () => StartAsync(document, auth);

        var thrown = (await start.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().ContainAll(named);
    }

    private async Task<IHost> StartAsync(
        string? document, McpAuthOptions? mcpHttp, string endpoint = EndpointPath, bool twoEndpoints = false,
        string[]? metadata = null, Action<IServiceCollection>? configure = null)
    {
        var host = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddLogging(logging => logging.AddFakeLogging());
                services.AddBifrostEndpoints(o =>
                {
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = _connString;
                        e.Provider = "sqlite";
                        e.Path = EndpointPath;
                        e.Metadata = metadata ?? Array.Empty<string>();
                        e.DisableAuth = true;
                    });
                    if (twoEndpoints)
                        o.AddEndpoint(e =>
                        {
                            e.ConnectionString = _otherConnString;
                            e.Provider = "sqlite";
                            e.Path = OtherPath;
                            e.DisableAuth = true;
                        });
                });
                services.AddRouting();
                if (document is not null)
                    services.AddBifrostMcpTools(
                        _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(document))), "startup");
                if (mcpHttp is not null)
                    services.AddBifrostMcpHttp(mcpHttp, endpoint);
                configure?.Invoke(services);
            });
            web.Configure(app =>
            {
                if (mcpHttp is null)
                    return;
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapBifrostMcp("/mcp"));
            });
        }).Build();
        _hosts.Add(host);
        await host.StartAsync();
        return host;
    }

    private static Task<McpClient> ConnectAsync(IHost host)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, host.GetTestClient());
        return McpClient.CreateAsync(transport, new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan });
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static async Task ExecAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = new SqliteCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static IDbModel Model(params string[] columnNames)
    {
        var columns = columnNames.Select((column, index) => new ColumnDto
        {
            TableCatalog = "test", TableSchema = "main", TableName = "customers",
            ColumnName = column, GraphQlName = column, NormalizedName = column,
            ColumnRef = new ColumnRef("test", "main", "customers", column), DataType = "text",
            OrdinalPosition = index + 1, IsPrimaryKey = column == "id",
        }).ToArray();
        var table = new DbTable
        {
            DbName = "customers", GraphQlName = "customers", NormalizedName = "customers",
            TableSchema = "main", TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(column => column.ColumnName, StringComparer.OrdinalIgnoreCase),
            GraphQlLookup = columns.ToDictionary(column => column.GraphQlName, StringComparer.OrdinalIgnoreCase),
        };
        return new DbModel { Tables = [table], Metadata = new Dictionary<string, object?>() };
    }

    private sealed class ProfileModelExecutor(IDbModel baseModel, IDbModel profileModel) : IQueryIntentExecutor
    {
        public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(baseModel);

        public Task<IDbModel> GetModelAsync(string? endpoint, IDictionary<string, object?>? userContext) =>
            Task.FromResult(userContext is not null && BifrostProfile.FromUserContext(userContext) is not null
                ? profileModel
                : baseModel);

        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
