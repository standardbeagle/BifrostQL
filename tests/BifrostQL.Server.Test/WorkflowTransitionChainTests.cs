using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Workflows;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// What a triggered workflow writes starts no other workflow, whichever trigger would match it. A
/// <c>transition</c> step still started <c>on-state-transition</c> workflows, so two that move a row back
/// and forth ran without end.
/// </summary>
public sealed class WorkflowTransitionChainTests : IAsyncLifetime
{
    private readonly string _database = $"Data Source=workflow_chain_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _keepAlive = new SqliteConnection(_database);
        await _keepAlive.OpenAsync();
        await using (var cmd = _keepAlive.CreateCommand())
        {
            cmd.CommandText =
                """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
                CREATE TABLE order_log (id INTEGER PRIMARY KEY, note TEXT NOT NULL);
                CREATE TABLE audit_log (id INTEGER PRIMARY KEY, action TEXT, entity_type TEXT, entity_id TEXT,
                    actor_user_id TEXT, summary TEXT, created_at TEXT);
                INSERT INTO orders VALUES (1, 'open'), (2, 'paid');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _database;
                    e.Provider = "sqlite";
                    e.Path = "/graphql";
                    e.DisableAuth = true;
                    e.Metadata = new[] { "main.orders { state-column: status; initial-state: open; states: open,paid,shipped; transitions: open->paid|paid->shipped }" };
                }));
                services.AddSingleton(WorkflowConfigCollector.FromJson(
                    """
                    { "workflows": [
                      { "name": "ship-when-paid", "trigger": { "type": "on-state-transition", "payload": { "table": "orders", "from": "open", "to": "paid" } }, "steps": [
                        { "name": "log", "type": "mutation", "payload": { "table": "order_log", "action": "insert", "values": { "note": "paid seen" } } },
                        { "name": "ship", "type": "transition", "payload": { "table": "orders", "id": "{{ inputs.entityKey.id }}", "stateColumn": "status", "from": "paid", "to": "shipped" } }] },
                      { "name": "on-shipped", "trigger": { "type": "on-state-transition", "payload": { "table": "orders", "from": "paid", "to": "shipped" } }, "steps": [
                        { "name": "log", "type": "mutation", "payload": { "table": "order_log", "action": "insert", "values": { "note": "shipped seen" } } }] },
                      { "name": "ship", "trigger": { "type": "manual" }, "steps": [
                        { "name": "ship", "type": "transition", "payload": { "table": "orders", "id": 2, "stateColumn": "status", "from": "paid", "to": "shipped" } }] }
                    ] }
                    """));
            });
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _keepAlive.DisposeAsync();
    }

    private async Task PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _host.GetTestClient().PostAsync("/graphql", content);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("errors");
    }

    private async Task<string[]> ColumnAsync(string sql)
    {
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));
        return values.ToArray();
    }

    private Task<string[]> LogAsync() => ColumnAsync("SELECT note FROM order_log ORDER BY id");

    [Fact]
    public async Task A_triggered_workflows_transition_starts_no_other_workflow_and_is_still_audited()
    {
        await PostAsync("""mutation { orders(update: { id: 1, status: "paid" }) }""");

        (await ColumnAsync("SELECT status FROM orders WHERE id = 1")).Should().Equal("shipped");
        (await LogAsync()).Should().Equal("paid seen");
        (await ColumnAsync("SELECT action FROM audit_log ORDER BY id")).Should()
            .Equal("main.orders.open->paid", "main.orders.paid->shipped");
    }

    [Fact]
    public async Task The_same_transition_made_by_a_client_starts_the_workflow()
    {
        await PostAsync("""mutation { orders(update: { id: 2, status: "shipped" }) }""");

        (await LogAsync()).Should().Equal("shipped seen");
    }

    [Fact]
    public async Task The_same_transition_made_by_a_manual_workflow_starts_the_workflow()
    {
        var result = await _host.Services.GetRequiredService<IWorkflowRunner>()
            .RunAsync("ship", new Dictionary<string, object?>(), new Dictionary<string, object?>());

        result.Error.Should().BeNull();
        (await LogAsync()).Should().Equal("shipped seen");
    }
}
