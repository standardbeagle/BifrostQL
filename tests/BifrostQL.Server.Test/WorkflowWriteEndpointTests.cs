using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Workflows;
using BifrostQL.Model;
using BifrostQL.Server.Resp;
using BifrostQL.Server.Test.Resp;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// What a write starts (an <c>on-mutation</c> or <c>on-state-transition</c> run, the transition's
/// audit row) stays on the database of the write, whatever door the write came through. Two
/// endpoints over two SQLite files with the same tables, <c>Workflows:Endpoint</c> naming the one
/// that is not written, behind the production registrar.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WorkflowWriteEndpointTests : IAsyncLifetime
{
    private const string Written = "/graphql/sales";
    private const string Configured = "/graphql/stock";
    private const string Profile = "narrow";

    private readonly string[] _files = { "sales", "stock" };
    private readonly List<SqliteConnection> _connections = new();
    private readonly FakeLogger _log = new();
    private ILogger? _previousLog;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _previousLog = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = _log;
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        for (var i = 0; i < _files.Length; i++)
        {
            _files[i] = Path.Combine(Path.GetTempPath(), $"workflow-write-{_files[i]}-{Guid.NewGuid():N}.db");
            var connection = new SqliteConnection($"Data Source={_files[i]}");
            await connection.OpenAsync();
            _connections.Add(connection);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
                CREATE TABLE notes (id INTEGER PRIMARY KEY, note TEXT NOT NULL);
                CREATE TABLE audit_log (audit_id INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT NOT NULL,
                    entity_type TEXT, entity_id TEXT, actor_user_id TEXT, summary TEXT, created_at TEXT);
                INSERT INTO orders VALUES (1, 'open');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        _host = await new HostBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new FakeLoggerProvider(_log.Collector)))
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Workflows:Endpoint"] = Configured }))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o =>
                    {
                        // A profile's model is its own instance, derived from the endpoint's.
                        o.AddProfile(new BifrostProfile
                        {
                            Name = Profile,
                            Metadata = new[] { "main.orders { policy-actions: read,update }" },
                        });
                        foreach (var (path, file) in new[] { (Written, _files[0]), (Configured, _files[1]) })
                            o.AddEndpoint(e =>
                            {
                                e.ConnectionString = $"Data Source={file}";
                                e.Provider = "sqlite";
                                e.Path = path;
                                e.PlaygroundPath = path + "/playground";
                                e.DisableAuth = true;
                                e.Metadata = new[] { "main.orders { state-column: status; initial-state: open; states: open,paid; transitions: open->paid }" };
                            });
                    });
                    services.AddSingleton(WorkflowConfigCollector.FromJson(
                        """
                        { "workflows": [
                          { "name": "written", "trigger": { "type": "on-mutation", "payload": { "table": "orders", "action": "update" } }, "steps": [
                            { "name": "note", "type": "mutation", "payload": { "table": "notes", "action": "insert", "values": { "note": "mutation" } } }] },
                          { "name": "moved", "trigger": { "type": "on-state-transition", "payload": { "table": "orders", "from": "open", "to": "paid" } }, "steps": [
                            { "name": "note", "type": "mutation", "payload": { "table": "notes", "action": "insert", "values": { "note": "transition" } } }] }
                        ] }
                        """));
                });
                web.Configure(app =>
                {
                    app.UseBifrostEndpoints();
                    // A route of the host's own that writes, as an HTTP front door with its own paths does.
                    app.Run(async context =>
                    {
                        await PayByIntentAsync(context.RequestServices, new Dictionary<string, object?>());
                        context.Response.StatusCode = StatusCodes.Status200OK;
                    });
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousLog;
        await _host.StopAsync();
        _host.Dispose();
        foreach (var connection in _connections)
        {
            SqliteConnection.ClearPool(connection);
            await connection.DisposeAsync();
        }
        foreach (var file in _files)
            File.Delete(file);
    }

    private static Task<MutationIntentResult> PayByIntentAsync(IServiceProvider services, IDictionary<string, object?> userContext)
        => services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["id"] = 1, ["status"] = "paid" },
            Endpoint = Written,
            UserContext = userContext,
        });

    /// <summary>Pays order 1 of the written database through one front door.</summary>
    private async Task PayAsync(string door)
    {
        switch (door)
        {
            case "graphql":
                var response = await _host.GetTestClient().PostAsJsonAsync(Written,
                    new { query = "mutation { orders(update: { id: 1, status: \"paid\" }) }" });
                (await response.Content.ReadAsStringAsync()).Should().NotContain("errors");
                break;
            case "resp":
                await PayByRespAsync();
                break;
            case "route":
                (await _host.GetTestClient().PostAsync("/orders/1/pay", null)).EnsureSuccessStatusCode();
                break;
            case "profile":
                await PayByIntentAsync(_host.Services, new Dictionary<string, object?>
                {
                    [BifrostProfile.UserContextKey] = _host.Services.GetRequiredService<BifrostProfileRegistry>().Get(Profile),
                });
                break;
        }
        (await ColumnAsync("SELECT status FROM orders")).Should().Equal(new[] { "paid", "open" }, "the write itself");
    }

    /// <summary>A real RESP session, with no HTTP request anywhere.</summary>
    private async Task PayByRespAsync()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "payer") }, authenticationType: "resp"));
        var options = new RespWireOptions
        {
            RequireAuthentication = true,
            EnableWrites = true,
            Endpoint = Written,
            AllowCleartextAuth = true,
        };
        await using var services = new ServiceCollection()
            .AddSingleton(_host.Services.GetRequiredService<IQueryIntentExecutor>())
            .AddSingleton(_host.Services.GetRequiredService<IMutationIntentExecutor>())
            .AddSingleton(options)
            .AddSingleton(RespScanCursorKey.Resolve(options, NullLogger.Instance))
            .BuildServiceProvider();
        await using var fixture = await RespFixture.StartAsync(
            new FakeRespCredentialStore().Add("u", "pw", principal), services, options, RespDataHandlers.All());
        await RespWire.AuthenticateAsync(fixture.Client, "u", "pw");
        await RespWire.HSetAsync(fixture.Client, "orders:1", new Dictionary<string, object?> { ["status"] = "paid" });
    }

    private async Task<string[]> ColumnAsync(string sql)
    {
        var values = new List<string>();
        foreach (var connection in _connections)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            values.Add(Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "");
        }
        return values.ToArray();
    }

    private const string Notes = "SELECT group_concat(note) FROM (SELECT note FROM notes ORDER BY note)";

    [Theory]
    [InlineData("graphql")]
    [InlineData("resp")]
    [InlineData("route")]
    [InlineData("profile")]
    public async Task The_triggered_runs_write_the_database_of_the_write(string door)
    {
        await PayAsync(door);

        var problems = string.Join(" / ", _log.Collector.GetSnapshot()
            .Where(r => r.Level >= LogLevel.Warning || r.Message.Contains("orkflow") || r.Exception is not null)
            .Select(r => $"{r.Message} {r.Exception?.Message}"));
        (await ColumnAsync(Notes)).Should().Equal(new[] { "mutation,transition", "" }, "the log says: {0}", problems);
    }

    [Theory]
    [InlineData("graphql")]
    [InlineData("resp")]
    [InlineData("route")]
    [InlineData("profile")]
    public async Task The_audit_row_is_written_in_the_database_of_the_write(string door)
    {
        await PayAsync(door);

        (await ColumnAsync("SELECT count(*) FROM audit_log")).Should().Equal("1", "0");
    }

    // A model no endpoint built, as a host's own PathCache loader would serve.
    private async Task<(IDbModel Model, IDbTable Orders)> UnknownEndpointModelAsync()
    {
        var factory = new SqliteDbConnFactory($"Data Source={_files[0]}");
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        return (model, model.GetTableFromDbName("orders"));
    }

    [Fact]
    public async Task A_write_whose_endpoint_is_unknown_starts_no_run()
    {
        var (model, orders) = await UnknownEndpointModelAsync();

        await _host.Services.GetRequiredService<WorkflowTriggerHost>().OnMutationAsync(new MutationObserverContext
        {
            Model = model,
            Table = orders,
            MutationType = MutationType.Update,
            Data = new Dictionary<string, object?> { ["id"] = 1 },
            Result = 1,
            AffectedRows = 1,
            UserContext = new Dictionary<string, object?>(),
            MutationState = MutationObserverContext.NewMutationState(),
        });

        var record = _log.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Warning && r.Exception != null).Subject;
        record.Exception!.Message.Should().Contain("could not tell which of the 2 endpoints the write happened on");
        TestContext.Current.TestOutputHelper!.WriteLine($"{record.Message} | {record.Exception.GetType().Name}: {record.Exception.Message}");
        (await ColumnAsync("SELECT count(*) FROM notes")).Should().Equal("0", "0");
    }

    [Fact]
    public async Task A_write_whose_endpoint_is_unknown_gets_no_audit_row_anywhere()
    {
        var (model, orders) = await UnknownEndpointModelAsync();
        var observer = new StateTransitionAuditObserver(_host.Services.GetRequiredService<IBifrostWorkflowExecutor>());

        var act = async () => await observer.OnTransitionAsync(
            new StateTransitionInfo(model, orders, new Dictionary<string, object?> { ["id"] = 1 }, "open", "paid", null, null),
            new Dictionary<string, object?>());

        (await act.Should().ThrowAsync<Exception>()).WithMessage("*could not tell which of the 2 endpoints*");
        (await ColumnAsync("SELECT count(*) FROM audit_log")).Should().Equal("0", "0");
    }
}
