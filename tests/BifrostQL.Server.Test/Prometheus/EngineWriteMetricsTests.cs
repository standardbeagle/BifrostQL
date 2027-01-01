using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Observers;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Prometheus;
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

namespace BifrostQL.Server.Test.Prometheus;

/// <summary>
/// The engine counts every write request once, with its outcome and durations, whichever entry
/// point carries it: each generated mutation form, a server operation, and the mutation intent
/// executor every protocol adapter writes through.
/// </summary>
public sealed class EngineWriteMetricsTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"engine-write-metrics-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE ledger (id INTEGER PRIMARY KEY, title TEXT NOT NULL UNIQUE);" +
            "CREATE TABLE locked (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "CREATE TABLE gated (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);" +
            "CREATE TABLE operation_ids (tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL, " +
            "table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL, " +
            "result TEXT NULL, created_at TEXT NOT NULL, PRIMARY KEY (tenant, caller, operation_id, field_name));" +
            "INSERT INTO ledger (id, title) VALUES (1, 'seed');");

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { operation-id-store: main.operation_ids; operations: addNote[writer] }",
            ["Bifrost:Metadata:1"] = "main.operation_ids { visibility: hidden }",
            ["Bifrost:Metadata:2"] = "main.ledger { operation-id: optional; filtered-update: enabled }",
            ["Bifrost:Metadata:3"] = "main.locked { policy-actions: read }",
            ["Bifrost:Metadata:4"] = "main.gated { approval: enabled; approver-role: writer; self-approve: true }",
        }).Build();

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostPrometheus(_ => { });
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite")
                    .AddOperation<AddNote>());
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "u-1"),
                        new Claim(ClaimTypes.Role, "writer"),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("""mutation { ledger(insert: { title: "new" }) }""")]
    [InlineData("""mutation { ledger(update: { id: 1, title: "changed" }) }""")]
    [InlineData("""mutation { ledger(upsert: { id: 1, title: "changed" }) }""")]
    [InlineData("""mutation { ledger(upsert: { id: 2, title: "fresh" }) }""")]
    [InlineData("""mutation { ledger(delete: { id: 1 }) }""")]
    [InlineData("""mutation { ledger_batch(actions: [{ insert: { title: "a" } }, { insert: { title: "b" } }, { update: { id: 1, title: "c" } }]) }""")]
    [InlineData("""mutation { ledger(delta: { inserted: [{ title: "a" }], updated: [{ id: 1, title: "b" }] }) }""")]
    [InlineData("""mutation { ledger(save: { id: 1, title: "changed" }) }""")]
    [InlineData("""mutation { ledger(sync: { id: 1, title: "changed" }) }""")]
    [InlineData("""mutation { ledger(updateWhere: { set: { title: "changed" }, where: { id: { _eq: 1 } } }) }""")]
    [InlineData("""mutation { ledger(insert: { title: "kept" }, _operationId: "op-1") }""")]
    [InlineData("""mutation { addNote(body: "hello") }""")]
    public async Task A_successful_write_is_counted_once_with_its_durations(string mutation)
    {
        await SucceedsAsync(mutation);

        Writes().Should().Be((1, 0, 0));
        SqlDurations().Should().Be(1);
        TransformerDurations().Should().Be(1);
    }

    [Theory]
    [InlineData("""mutation { ledger(update: { id: 999, title: "nobody" }) }""")]
    [InlineData("""mutation { ledger(delete: { id: 999 }) }""")]
    public async Task A_write_that_matches_no_row_is_a_success(string mutation)
    {
        await SucceedsAsync(mutation);

        Writes().Should().Be((1, 0, 0));
    }

    [Theory]
    [InlineData("""mutation { ledger(insert: { title: "seed" }) }""")]
    [InlineData("""mutation { ledger_batch(actions: [{ insert: { title: "a" } }, { insert: { title: "seed" } }]) }""")]
    public async Task A_failed_write_is_counted_as_an_error(string mutation)
    {
        await FailsAsync(mutation);

        Writes().Should().Be((0, 1, 0));
        SqlDurations().Should().Be(0);
    }

    [Theory]
    [InlineData("""mutation { locked(insert: { title: "no" }) }""")]
    [InlineData("""mutation { locked_batch(actions: [{ insert: { title: "no" } }]) }""")]
    public async Task A_refused_write_is_counted_as_denied(string mutation)
    {
        await FailsAsync(mutation);

        Writes().Should().Be((0, 0, 1));
    }

    [Fact]
    public async Task A_replayed_operation_id_is_not_another_write()
    {
        const string mutation = """mutation { ledger(insert: { title: "once" }, _operationId: "op-replay") }""";

        await SucceedsAsync(mutation);
        await SucceedsAsync(mutation);

        Writes().Should().Be((1, 0, 0));
        SqlDurations().Should().Be(1);
        TransformerDurations().Should().Be(1);
    }

    [Fact]
    public async Task A_reused_operation_id_is_counted_as_an_error()
    {
        await SucceedsAsync("""mutation { ledger(insert: { title: "first" }, _operationId: "op-reused") }""");
        await FailsAsync("""mutation { ledger(insert: { title: "second" }, _operationId: "op-reused") }""");

        Writes().Should().Be((1, 1, 0));
    }

    [Fact]
    public async Task A_queued_change_and_its_approval_are_one_write_each()
    {
        // The queued write answers PENDING_APPROVAL; a deferral is not a failure.
        await FailsAsync("""mutation { gated(insert: { title: "queued" }) }""");
        Writes().Should().Be((1, 0, 0));

        // The approval replays the change through the intent executor: still one write request.
        await SucceedsAsync("""mutation { approve(pendingChangeId: 1) }""");

        Writes().Should().Be((2, 0, 0));
    }

    [Fact]
    public async Task Adapter_writes_through_the_intent_executor_are_counted_once_each()
    {
        await IntentAsync("ledger", MutationIntentAction.Insert, new() { ["title"] = "a" });
        await IntentAsync("ledger", MutationIntentAction.Delete, new() { ["id"] = 999 });
        Writes().Should().Be((2, 0, 0));
        SqlDurations().Should().Be(2);
        TransformerDurations().Should().Be(2);

        var duplicate = () => IntentAsync("ledger", MutationIntentAction.Insert, new() { ["title"] = "seed" });
        await duplicate.Should().ThrowAsync<BifrostExecutionError>();
        var unknown = () => IntentAsync("no_such_table", MutationIntentAction.Insert, new() { ["title"] = "d" });
        await unknown.Should().ThrowAsync<BifrostExecutionError>();
        var denied = () => IntentAsync("locked", MutationIntentAction.Insert, new() { ["title"] = "d" });
        await denied.Should().ThrowAsync<BifrostExecutionError>();

        Writes().Should().Be((2, 2, 1));
    }

    [Fact]
    public async Task An_adapter_batch_is_one_write_and_its_replayed_id_is_none()
    {
        var writes = _host.Services.GetRequiredService<IMutationIntentExecutor>();
        await writes.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "ledger",
            Actions = new[] { "a", "b" }.Select(title => new MutationBatchAction(
                MutationIntentAction.Insert, new Dictionary<string, object?> { ["title"] = title })).ToArray(),
            UserContext = Caller(),
        });
        Writes().Should().Be((1, 0, 0));

        for (var attempt = 0; attempt < 2; attempt++)
            await IntentAsync("ledger", MutationIntentAction.Insert, new() { ["title"] = "once" }, "op-intent");

        Writes().Should().Be((2, 0, 0));
    }

    [Fact]
    public async Task Nothing_is_recorded_while_metrics_are_off()
    {
        Metrics.Enabled = false;

        await SucceedsAsync("""mutation { ledger(insert: { title: "quiet" }) }""");
        await FailsAsync("""mutation { ledger(insert: { title: "seed" }) }""");

        Writes().Should().Be((0, 0, 0));
        SqlDurations().Should().Be(0);
        TransformerDurations().Should().Be(0);
    }

    private EngineMetrics Metrics => _host.Services.GetRequiredService<EngineMetrics>();

    private (long Success, long Error, long Denied) Writes()
    {
        var requests = Metrics.Snapshot().Requests.Where(r => r.Operation == EngineOperation.Write).ToList();
        long Count(EngineRequestOutcome outcome) => requests.Single(r => r.Outcome == outcome).Count;
        return (Count(EngineRequestOutcome.Success), Count(EngineRequestOutcome.Error), Count(EngineRequestOutcome.Denied));
    }

    private long SqlDurations()
        => Metrics.Snapshot().SqlDurations.Single(h => h.Operation == EngineOperation.Write).Count;

    private long TransformerDurations()
        => Metrics.Snapshot().TransformerDurations.Single(h => h.Operation == EngineOperation.Write).Count;

    private static Dictionary<string, object?> Caller()
        => new() { ["user_id"] = "u-1", ["roles"] = new[] { "writer" } };

    private Task<MutationIntentResult> IntentAsync(
        string table, MutationIntentAction action, Dictionary<string, object?> data, string? operationId = null)
        => _host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = table,
            Action = action,
            Data = data,
            UserContext = Caller(),
            OperationId = operationId,
        });

    private async Task SucceedsAsync(string query)
    {
        using var reply = await SendAsync(query);
        reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());
    }

    private async Task FailsAsync(string query)
    {
        using var reply = await SendAsync(query);
        reply.RootElement.TryGetProperty("errors", out _).Should().BeTrue(reply.RootElement.GetRawText());
    }

    private async Task<JsonDocument> SendAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class AddNote : IBifrostOperation
    {
        public string Name => "addNote";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => "(body: String!): Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
            => Convert.ToInt64(await context.InsertAsync("ledger",
                new Dictionary<string, object?> { ["title"] = context.GetArgument<string>("body") }));
    }
}
