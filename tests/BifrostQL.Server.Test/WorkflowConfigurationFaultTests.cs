using System.Text;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Workflow definitions that cannot be loaded, behind the production registrar and the registration the
/// workflows guide shows. They were first read after a write had committed, so every write answered an
/// error although its row was stored.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WorkflowConfigurationFaultTests : IAsyncLifetime
{
    private const string Refusal =
        "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.";

    private const string TwoOfOneName =
        """
        { "workflows": [
          { "name": "stamp", "trigger": { "type": "manual" }, "steps": [{ "name": "a", "type": "query", "payload": { "table": "notes", "id": 1 } }] },
          { "name": "Stamp", "trigger": { "type": "manual" }, "steps": [{ "name": "a", "type": "query", "payload": { "table": "notes", "id": 1 } }] }
        ] }
        """;

    private readonly string _database = $"Data Source=workflow_config_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly FakeLogger _log = new();
    private ILogger? _previousLog;
    private SqliteConnection _keepAlive = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _previousLog = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = _log;
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _keepAlive = new SqliteConnection(_database);
        await _keepAlive.OpenAsync();
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE notes (id INTEGER PRIMARY KEY, note TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'open');
            INSERT INTO notes (id, note) VALUES (1, 'seed'), (2, 'other');
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousLog;
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _keepAlive.DisposeAsync();
    }

    private async Task StartAsync(Action<IServiceCollection> register)
        => _host = await new HostBuilder().ConfigureWebHost(web =>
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
                    e.Metadata = new[] { "main.notes { state-column: status; initial-state: open; states: open,paid; transitions: open->paid; batch-max-size: 10 }" };
                }));
                register(services);
            });
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();

    private Task StartWithWorkflowsAsync(string json)
        => StartAsync(services => services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(
            _ => WorkflowConfigCollector.FromJson(json)));

    private async Task<JsonElement> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _host!.GetTestClient().PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<string> NotesAsync()
    {
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "SELECT group_concat(id || ':' || note || ':' || status, ' ') FROM (SELECT * FROM notes ORDER BY id)";
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("mutation { notes(insert: { note: \"w\" }) }")]
    [InlineData("mutation { notes(update: { id: 1, status: \"paid\" }) }")]
    [InlineData("{ notes { data { id } } }")]
    public async Task Two_workflows_of_one_name_refuse_every_request_and_write_nothing(string query)
    {
        await StartWithWorkflowsAsync(TwoOfOneName);

        var answer = await PostAsync(query);

        (await NotesAsync()).Should().Be("1:seed:open 2:other:open", "a write that answers an error must not be stored");
        answer.GetProperty("errors")[0].GetProperty("message").GetString().Should().Be(Refusal);
        _log.Collector.GetSnapshot().Should().Contain(r => r.Level == LogLevel.Error && r.Message.Contains("'Stamp'"),
            "the log names the workflow an operator has to rename");
    }

    [Fact]
    public async Task Two_workflows_of_one_name_refuse_a_manual_run()
    {
        await StartWithWorkflowsAsync(TwoOfOneName);

        var result = await _host!.Services.GetRequiredService<IWorkflowRunner>()
            .RunAsync("stamp", new Dictionary<string, object?>(), new Dictionary<string, object?>());

        result.Succeeded.Should().BeFalse();
        result.Error!.Message.Should().Be(Refusal);
        _log.Collector.GetSnapshot().Should().Contain(r => r.Level == LogLevel.Error && r.Message.Contains("'Stamp'"));
    }

    [Fact]
    public async Task Two_workflows_of_one_name_refuse_a_protocol_adapters_read_and_write()
    {
        await StartWithWorkflowsAsync(TwoOfOneName);

        var write = () => _host!.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["note"] = "w" },
            UserContext = new Dictionary<string, object?>(),
        });
        var read = () => _host!.Services.GetRequiredService<IQueryIntentExecutor>().GetModelAsync();

        (await write.Should().ThrowAsync<ModelConfigValidationException>()).WithMessage("*'Stamp'*");
        await read.Should().ThrowAsync<ModelConfigValidationException>();
        (await NotesAsync()).Should().Be("1:seed:open 2:other:open");
    }

    /// <summary>
    /// Whatever else keeps the observers of a committed write from being built (here a host's own observer
    /// whose constructor throws) costs the notification, never the answer.
    /// </summary>
    [Theory]
    [InlineData("mutation { notes(insert: { note: \"w\" }) }", "1:seed:open 2:other:open 3:w:open")]
    [InlineData("mutation { notes(update: { id: 1, status: \"paid\" }) }", "1:seed:paid 2:other:open")]
    [InlineData("mutation { notes(delete: { id: 1 }) }", "2:other:open")]
    [InlineData("mutation { notes_batch(actions: [{ update: { id: 1, status: \"paid\" } }]) }", "1:seed:paid 2:other:open")]
    [InlineData("mutation { notes(sync: { id: 1, note: \"n\", status: \"paid\" }) }", "1:n:paid 2:other:open")]
    public async Task A_committed_write_is_reported_as_written_when_its_observers_cannot_be_built(string mutation, string stored)
    {
        await StartAsync(services =>
        {
            services.AddSingleton<IMutationObserver>(_ => throw new InvalidOperationException("observer down"));
            services.AddSingleton<StateTransitionObservers>(_ => throw new InvalidOperationException("observer down"));
        });

        var answer = await PostAsync(mutation);

        (await NotesAsync()).Should().Be(stored);
        answer.TryGetProperty("errors", out var errors).Should().BeFalse("the write committed: {0}", errors);
        _log.Collector.GetSnapshot().Should().Contain(r => r.Exception != null && r.Exception.Message == "observer down");
    }
}
