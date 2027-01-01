using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A workflow started from a route of the host's own, whose path names no GraphQL endpoint, on a
/// host with several: it uses <c>Workflows:Endpoint</c>, as the caller of that request. Behind the
/// production registrar.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WorkflowManualRouteTests : IAsyncLifetime
{
    private static readonly string[] Paths = { "/graphql/sales", "/graphql/stock" };

    private readonly string[] _databases = Paths
        .Select(_ => $"Data Source=workflow_manual_route_{Guid.NewGuid():N};Mode=Memory;Cache=Shared").ToArray();
    private readonly List<SqliteConnection> _keepAlive = new();
    private readonly FakeLogger _log = new();
    private ILogger? _previousLog;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _previousLog = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = _log;
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        foreach (var database in _databases)
        {
            var connection = new SqliteConnection(database);
            await connection.OpenAsync();
            _keepAlive.Add(connection);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, status TEXT NOT NULL);
                CREATE TABLE notes (id INTEGER PRIMARY KEY, note TEXT NOT NULL);
                INSERT INTO orders VALUES (1, 1, 'open'), (2, 2, 'open');
                """;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousLog;
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        foreach (var connection in _keepAlive)
            await connection.DisposeAsync();
    }

    private async Task<HttpClient> StartAsync(int endpoints, string? workflowsEndpoint, string[]? policies = null)
    {
        _host = await new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Workflows:Endpoint"] = workflowsEndpoint }))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o =>
                    {
                        for (var i = 0; i < endpoints; i++)
                        {
                            var (index, path, database) = (i, Paths[i], _databases[i]);
                            o.AddEndpoint(e =>
                            {
                                e.ConnectionString = database;
                                e.Provider = "sqlite";
                                e.Path = path;
                                e.DisableAuth = true;
                                e.Metadata = new[] { "main.orders { tenant-filter: tenant_id" + (policies is null ? "" : $"; policy-actions: {policies[index]}") + " }" };
                            });
                        }
                    });
                    services.AddSingleton(WorkflowConfigCollector.FromJson(
                        """
                        { "workflows": [
                          { "name": "pay", "trigger": { "type": "manual" }, "steps": [
                            { "name": "pay", "type": "mutation", "payload": { "table": "orders", "action": "update", "values": { "id": "{{ inputs.id }}", "status": "paid" }, "required": true } }] },
                          { "name": "noted", "trigger": { "type": "on-mutation", "payload": { "table": "orders", "action": "update" } }, "steps": [
                            { "name": "note", "type": "mutation", "payload": { "table": "notes", "action": "insert", "values": { "note": "noted" } } }] }
                        ] }
                        """));
                });
                web.Configure(app =>
                {
                    // The host's sign-in: the tenant header stands for its authentication scheme.
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Tenant", out var tenant))
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(new Claim[]
                            {
                                new(ClaimTypes.NameIdentifier, "user-1"),
                                new(LocalAuthClaims.Provider, "local"),
                                new(LocalAuthClaims.Tenant, tenant.ToString()),
                            }, authenticationType: "Test"));
                        return next();
                    });
                    app.UseBifrostEndpoints();
                    // A GraphQL mount on a path that no endpoint is registered under.
                    app.Map("/unrouted", branch => branch.UseMiddleware<BifrostHttpMiddleware>());
                    app.Run(async context =>
                    {
                        if (context.Request.Path == "/orders/may-pay")
                        {
                            try
                            {
                                var gate = await context.RequestServices.GetRequiredService<IPolicyGateAccessor>().GetAsync();
                                await context.Response.WriteAsync(gate.CanAct("main.orders", PolicyAction.Update).Allowed ? "yes" : "no");
                            }
                            catch (InvalidOperationException ex)
                            {
                                await context.Response.WriteAsync(ex.Message);
                            }
                            return;
                        }
                        var result = await context.RequestServices.GetRequiredService<IWorkflowRunner>().RunAsync(
                            "pay",
                            new Dictionary<string, object?> { ["id"] = int.Parse(context.Request.Query["id"]!) },
                            await context.GetBifrostUserContextAsync(),
                            context.RequestAborted);
                        await context.Response.WriteAsJsonAsync(new { code = result.Error?.Code, message = result.Error?.Message });
                    });
                });
            }).StartAsync();
        var client = _host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Tenant", "1");
        return client;
    }

    private static async Task<(string? Code, string? Message)> PayAsync(HttpClient client, int id, string path = "/orders/pay")
    {
        var response = await client.PostAsync($"{path}?id={id}", null);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("code").GetString(), body.GetProperty("message").GetString());
    }

    private async Task<string[]> ColumnAsync(string sql)
    {
        var values = new List<string>();
        foreach (var connection in _keepAlive)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            values.Add(Convert.ToString(await cmd.ExecuteScalarAsync())!);
        }
        return values.ToArray();
    }

    private Task<string[]> StatusAsync(int id) => ColumnAsync($"SELECT status FROM orders WHERE id = {id}");

    private FakeLogRecord Refusal()
        => _log.Collector.GetSnapshot().Should().ContainSingle(r => r.Message.StartsWith("Workflow 'pay'")).Subject;

    [Fact]
    public async Task The_route_runs_on_the_named_endpoint_as_the_requests_caller()
    {
        var client = await StartAsync(endpoints: 2, "/graphql/stock");

        var own = await PayAsync(client, 1);
        var others = await PayAsync(client, 2);

        own.Should().Be(((string?)null, (string?)null));
        others.Code.Should().Be("not_found", "the request is tenant 1 and order 2 is tenant 2's");
        (await StatusAsync(1)).Should().Equal("open", "paid");
        (await StatusAsync(2)).Should().Equal("open", "open");
    }

    [Theory]
    [InlineData(2, null, "set Workflows:Endpoint")]
    [InlineData(2, "/graphql/none", "Workflows:Endpoint '/graphql/none' is not a registered")]
    [InlineData(1, "/graphql/none", "Workflows:Endpoint '/graphql/none' is not a registered")]
    public async Task Without_a_known_endpoint_the_route_is_refused(int endpoints, string? endpoint, string reason)
    {
        var client = await StartAsync(endpoints, endpoint);

        var answer = await PayAsync(client, 1);

        answer.Should().Be(("step_failed", "Workflow could not be started."));
        var record = Refusal();
        record.Exception!.Message.Should().Contain(reason);
        TestContext.Current.TestOutputHelper!.WriteLine($"{record.Message} | {record.Exception.GetType().Name}: {record.Exception.Message}");
        (await StatusAsync(1)).Should().Equal("open", "open");
    }

    [Theory]
    [InlineData("/graphql/stock", "yes")]
    [InlineData("/graphql/sales", "no")]
    [InlineData(null, "set Workflows:Endpoint")]
    public async Task The_policy_gate_on_the_route_judges_the_database_the_route_writes(string? endpoint, string answer)
    {
        // Only stock lets an order be updated.
        var client = await StartAsync(endpoints: 2, endpoint, policies: new[] { "read", "read,update" });

        var body = await client.GetStringAsync("/orders/may-pay");

        body.Should().Contain(answer);
    }

    [Fact]
    public async Task The_refused_path_is_logged_on_one_line()
    {
        var client = await StartAsync(endpoints: 2, workflowsEndpoint: null);

        await PayAsync(client, 1, "/orders/%0AFORGED");

        Refusal().Exception!.Message.Should().ContainEquivalentOf("\\u000Aforged").And.NotContain("\n");
    }

    [Fact]
    public async Task A_request_whose_path_names_an_endpoint_keeps_it()
    {
        var client = await StartAsync(endpoints: 2, "/graphql/stock");

        var response = await client.PostAsJsonAsync("/graphql/sales", new { query = "mutation { orders(update: { id: 1, status: \"sent\" }) }" });

        response.EnsureSuccessStatusCode();
        (await ColumnAsync("SELECT count(*) FROM notes")).Should().Equal("1", "0");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/graphql/stock")]
    public async Task A_graphql_request_on_an_unmatched_path_stays_refused(string? workflowsEndpoint)
    {
        var client = await StartAsync(endpoints: 2, workflowsEndpoint);

        var response = await client.PostAsJsonAsync("/unrouted", new { query = "{ orders { data { id } } }" });

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("No BifrostQL endpoint is configured for this path.").And.NotContain("\"data\"");
    }
}
