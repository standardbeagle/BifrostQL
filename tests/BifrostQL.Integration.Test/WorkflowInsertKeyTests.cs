using BifrostQL.Core.Model;
using BifrostQL.Core.Workflows;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The key a workflow's insert step hands to the steps after it, on each server database: one the
/// database numbered (0 included), and the numbered part of a composite key.
/// </summary>
public sealed class WorkflowInsertKeyTests
{
    private const string Workflow =
        """
        { "workflows": [{ "name": "place", "trigger": { "type": "manual" }, "steps": [
          { "name": "order", "type": "mutation", "output": "order", "payload": { "table": "orders", "action": "insert", "values": { "note": "first" } } },
          { "name": "ticket", "type": "mutation", "output": "ticket", "payload": { "table": "tickets", "action": "insert", "values": { "shop": 3, "note": "t" } } },
          { "name": "line", "type": "mutation", "payload": { "table": "order_lines", "action": "insert",
            "values": { "id": 1, "order_id": "{{ steps.order.id }}", "shop": "{{ steps.ticket.shop }}", "ticket": "{{ steps.ticket.ticket }}" } } }
        ] }] }
        """;

    private const string Lines =
        "CREATE TABLE order_lines (id int NOT NULL PRIMARY KEY, order_id int NOT NULL, shop int NOT NULL, ticket int NOT NULL, " +
        "FOREIGN KEY (order_id) REFERENCES orders (id), FOREIGN KEY (shop, ticket) REFERENCES tickets (shop, ticket))";

    [Fact]
    public Task SqlServer_hands_on_an_identity_that_starts_at_zero_and_one_in_a_composite_key()
        => RunAsync(TestEngine.SqlServer, "sqlserver", orderId: 0,
            "CREATE TABLE orders (id int IDENTITY(0,1) PRIMARY KEY, note varchar(20) NOT NULL)",
            "CREATE TABLE tickets (shop int NOT NULL, ticket int IDENTITY(40,1) NOT NULL, note varchar(20) NOT NULL, PRIMARY KEY (shop, ticket))",
            Lines);

    [Fact]
    public Task Postgres_hands_on_an_identity_that_starts_at_zero_and_one_in_a_composite_key()
        => RunAsync(TestEngine.Postgres, "postgres", orderId: 0,
            "CREATE TABLE orders (id int GENERATED ALWAYS AS IDENTITY (MINVALUE 0 START 0) PRIMARY KEY, note varchar(20) NOT NULL)",
            "CREATE TABLE tickets (shop int NOT NULL, ticket int GENERATED ALWAYS AS IDENTITY (START 40), note varchar(20) NOT NULL, PRIMARY KEY (shop, ticket))",
            Lines);

    [Fact]
    public Task MySql_hands_on_an_auto_increment_and_one_in_a_composite_key()
        => RunAsync(TestEngine.MySql, "mysql", orderId: 1,
            "CREATE TABLE orders (id int AUTO_INCREMENT PRIMARY KEY, note varchar(20) NOT NULL)",
            "CREATE TABLE tickets (shop int NOT NULL, ticket int NOT NULL AUTO_INCREMENT, note varchar(20) NOT NULL, PRIMARY KEY (shop, ticket), KEY (ticket)) AUTO_INCREMENT = 40",
            Lines);

    private static async Task RunAsync(TestEngine engine, string provider, int orderId, params string[] ddl)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var database = await TestDatabases.CreateAsync(engine, "workflow insert key");
        foreach (var statement in ddl)
            await database.ExecuteAsync(statement);
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        using var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = database.ConnectionString;
                    e.Provider = provider;
                    e.Path = "/graphql";
                    e.DisableAuth = true;
                }));
                services.AddSingleton(WorkflowConfigCollector.FromJson(Workflow));
            });
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();

        var result = await host.Services.GetRequiredService<IWorkflowRunner>()
            .RunAsync("place", new Dictionary<string, object?>(), new Dictionary<string, object?>());

        Output(result, "order").Should().Be($"id={orderId} note=first");
        Output(result, "ticket").Should().Be("note=t shop=3 ticket=40");
        result.Error.Should().BeNull("the line's foreign keys name both rows");
        await host.StopAsync();
    }

    // The output from the trace, which a failed run keeps too.
    private static string Output(WorkflowRunResult result, string step)
        => string.Join(' ', ((IDictionary<string, object?>)result.Trace.Single(t => t.StepName == step).Output!)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
}
