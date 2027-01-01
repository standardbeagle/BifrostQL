using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// A declared include reads the rows its relation names: every column of a composite key, and
/// the right direction on a table that references itself.
/// </summary>
public sealed class DeclarativeToolRelationTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";

    private readonly string _connString = $"Data Source=mcp_toolrel_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        foreach (var sql in new[]
        {
            "CREATE TABLE customers (tenant_id INTEGER NOT NULL, id INTEGER NOT NULL, name TEXT NOT NULL, PRIMARY KEY (tenant_id, id))",
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, customer_id INTEGER NOT NULL, total INTEGER NOT NULL,
                FOREIGN KEY (tenant_id, customer_id) REFERENCES customers(tenant_id, id))
            """,
            "CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT NOT NULL, manager_id INTEGER NULL REFERENCES employees(id), salary INTEGER NOT NULL)",
            "INSERT INTO customers (tenant_id, id, name) VALUES (1, 1, 'a'), (1, 2, 'b'), (2, 1, 'c')",
            "INSERT INTO orders (id, tenant_id, customer_id, total) VALUES (10, 1, 1, 5), (11, 1, 2, 7), (12, 2, 1, 11)",
            "INSERT INTO employees (id, name, manager_id, salary) VALUES (1, 'boss', NULL, 100), (2, 'lead', 1, 70), (3, 'dev', 2, 50)",
        })
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }

        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.ConnectionString = _connString;
                e.Provider = "sqlite";
                e.Path = EndpointPath;
                e.DisableAuth = true;
            })));
            web.Configure(_ => { });
        }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _keepAlive.DisposeAsync();
    }

    [Fact]
    public async Task An_aggregate_over_a_composite_key_counts_only_that_rows_relations()
    {
        var model = await ModelAsync();
        var relation = model.GetTableFromDbName("customers").MultiLinks.Single().Key;

        var data = await CallAsync(
            Tool("main.customers", "\"id\"", $$"""{ "relation": "{{relation}}", "as": "orders", "aggregate": { "count": true, "sum": "total" } }"""),
            new object[] { 1, 1 });

        data.GetProperty("orders_count").GetInt64().Should().Be(1);
        data.GetProperty("orders_sum").GetDouble().Should().Be(5);
    }

    [Fact]
    public async Task A_to_one_include_on_a_self_reference_reads_the_referenced_row()
    {
        var model = await ModelAsync();
        var manager = model.GetTableFromDbName("employees").SingleLinks.Single().Key;

        var data = await CallAsync(
            Tool("main.employees", "\"id\"", $$"""{ "relation": "{{manager}}", "as": "manager", "fields": ["name"], "aggregate": { "sum": "salary" } }"""),
            2);

        data.GetProperty("manager").EnumerateArray().Select(row => row.GetProperty("name").GetString())
            .Should().Equal("boss");
        data.GetProperty("manager_sum").GetDouble().Should().Be(100);
    }

    private Task<IDbModel> ModelAsync() =>
        new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(Array.Empty<string>())).LoadAsync();

    private static string Tool(string table, string field, string include) => $$"""
        { "version": 1, "tools": [ {
          "name": "get_row", "description": "One row with its relations.",
          "params": { "key": { "type": "id", "description": "Primary key." } },
          "root": { "table": "{{table}}", "byId": "key", "fields": [{{field}}] },
          "include": [ {{include}} ]
        } ] }
        """;

    private async Task<JsonElement> CallAsync(string document, object key)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(document));
        var declared = await new DeclarativeToolDocumentLoader(
            new StreamDeclarativeToolDocumentSource(_ => Task.FromResult<Stream>(stream), "relations"))
            .LoadAsync(CancellationToken.None);
        var options = BifrostMcpServerFactory.CreateServerOptions(
            _host.Services.GetRequiredService<IQueryIntentExecutor>(), EndpointPath,
            userContextProvider: () => new Dictionary<string, object?>(),
            declarativeTools: declared);

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var transport = new StreamServerTransport(
            clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-relations");
        await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
        using var stop = new CancellationTokenSource();
        var run = server.RunAsync(stop.Token);
        var client = await McpClient.CreateAsync(new StreamClientTransport(
            serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
        try
        {
            var result = await client.CallToolAsync("get_row", new Dictionary<string, object?> { ["key"] = key });
            result.IsError.Should().NotBe(true,
                string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
            return result.StructuredContent!.Value.GetProperty("data").Clone();
        }
        finally
        {
            await client.DisposeAsync();
            await stop.CancelAsync();
            try { await run; } catch (OperationCanceledException) { }
        }
    }
}
