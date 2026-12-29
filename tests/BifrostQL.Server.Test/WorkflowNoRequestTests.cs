using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Workflows;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Workflows a hosted service starts, with no HTTP request to say which GraphQL endpoint they use:
/// the only registered one, or the one <c>Workflows:Endpoint</c> names. Behind the production registrar.
/// </summary>
public sealed class WorkflowNoRequestTests : IAsyncLifetime
{
    private static readonly string[] Paths = { "/graphql/sales", "/graphql/stock" };

    private readonly string[] _databases = Paths
        .Select(_ => $"Data Source=workflow_no_request_{Guid.NewGuid():N};Mode=Memory;Cache=Shared").ToArray();
    private readonly List<SqliteConnection> _keepAlive = new();
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        foreach (var database in _databases)
        {
            var connection = new SqliteConnection(database);
            await connection.OpenAsync();
            _keepAlive.Add(connection);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "CREATE TABLE ticks (id INTEGER PRIMARY KEY, note TEXT NOT NULL); INSERT INTO ticks VALUES (1, 'seed')";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        foreach (var connection in _keepAlive)
            await connection.DisposeAsync();
    }

    private async Task<IServiceProvider> StartAsync(int endpoints, string? workflowsEndpoint = null)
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
                            var (path, database) = (Paths[i], _databases[i]);
                            o.AddEndpoint(e =>
                            {
                                e.ConnectionString = database;
                                e.Provider = "sqlite";
                                e.Path = path;
                                e.DisableAuth = true;
                            });
                        }
                    });
                    services.AddSingleton(WorkflowConfigCollector.FromJson(
                        """
                        { "workflows": [{ "name": "tick", "trigger": { "type": "scheduled", "payload": { "runOnTick": true } }, "steps": [
                            { "name": "read", "type": "query", "payload": { "table": "ticks", "id": 1, "required": true } },
                            { "name": "write", "type": "mutation", "payload": { "table": "ticks", "action": "insert", "values": { "note": "ticked" } } }] }] }
                        """));
                });
                web.Configure(app => app.UseBifrostEndpoints());
            }).StartAsync();
        return _host.Services;
    }

    private async Task<long[]> TicksAsync()
    {
        var counts = new List<long>();
        foreach (var connection in _keepAlive)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM ticks WHERE note = 'ticked'";
            counts.Add((long)(await cmd.ExecuteScalarAsync())!);
        }
        return counts.ToArray();
    }

    private static Task<WorkflowRunResult> RunAsync(IServiceProvider services)
        => services.GetRequiredService<IWorkflowRunner>().RunAsync("tick", new Dictionary<string, object?>(), new Dictionary<string, object?>());

    [Fact]
    public async Task The_scheduler_ticks_against_the_only_endpoint()
    {
        var services = await StartAsync(endpoints: 1);

        await services.GetRequiredService<WorkflowScheduler>().TickAsync(DateTimeOffset.UtcNow);

        (await TicksAsync()).Should().Equal(1, 0);
    }

    [Fact]
    public async Task A_run_uses_the_only_endpoint()
    {
        var result = await RunAsync(await StartAsync(endpoints: 1));

        result.Error.Should().BeNull();
        (await TicksAsync()).Should().Equal(1, 0);
    }

    [Theory]
    [InlineData("/graphql/stock")]
    [InlineData("/GraphQL/Stock")]
    public async Task With_several_endpoints_the_named_one_is_used(string endpoint)
    {
        var result = await RunAsync(await StartAsync(endpoints: 2, endpoint));

        result.Error.Should().BeNull();
        (await TicksAsync()).Should().Equal(0, 1);
    }

    [Theory]
    [InlineData(2, null, "set Workflows:Endpoint")]
    [InlineData(2, "/graphql/none", "'/graphql/none' is not a registered")]
    [InlineData(1, "/graphql/none", "'/graphql/none' is not a registered")]
    public async Task Without_a_known_endpoint_nothing_runs(int endpoints, string? endpoint, string reason)
    {
        var services = await StartAsync(endpoints, endpoint);

        var result = await RunAsync(services);
        var direct = () => services.GetRequiredService<IBifrostWorkflowExecutor>().InsertAsync("ticks", new { note = "ticked" }, new Dictionary<string, object?>());

        result.Error.Should().Be(new WorkflowRunError("step_failed", "Workflow could not be started."));
        (await direct.Should().ThrowAsync<UnknownBifrostEndpointException>()).WithMessage($"*{reason}*");
        (await TicksAsync()).Should().Equal(0, 0);
    }
}
