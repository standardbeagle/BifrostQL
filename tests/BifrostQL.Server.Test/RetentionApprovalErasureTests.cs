using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// An approved retention purge erases what an unattended one erases: the row, and its values in the
/// history and in the undo store. The retention rule has to hold for the row at the approval.
/// </summary>
public sealed class RetentionApprovalErasureTests : IAsyncLifetime
{
    private const string NotDue =
        "The retention rule does not purge this row now, so the change was not applied and is still pending. Reject the change.";

    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retention-erasure-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        const string row = "(id INTEGER PRIMARY KEY, email TEXT NOT NULL, seen DATETIME NOT NULL, version INTEGER NOT NULL DEFAULT 1);";
        await ExecAsync(
            $"CREATE TABLE sessions {row} CREATE TABLE visits {row} CREATE TABLE members {row}" +
            "CREATE TABLE rentals (id INTEGER PRIMARY KEY, email TEXT NOT NULL, seen DATETIME NOT NULL, version INTEGER NOT NULL DEFAULT 1, account_id TEXT NOT NULL DEFAULT 'acme');" +
            "CREATE TABLE logins (id INTEGER PRIMARY KEY, session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE, email TEXT NOT NULL);" +
            "CREATE TABLE history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, " +
            "changed_at TEXT NOT NULL, \"before\" TEXT NULL, \"after\" TEXT NULL, changed_columns TEXT NULL, account_id TEXT NULL);" +
            "CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at DATETIME NOT NULL, requester TEXT NULL, " +
            "tenant TEXT NULL, tables TEXT NOT NULL, created_at DATETIME NOT NULL, applied_at DATETIME NULL, reversed_at DATETIME NULL);" +
            "CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id BIGINT NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, " +
            "op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at DATETIME NOT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);");

        const string gate = "approval: enabled; approver-role: manager; self-approve: true; history: enabled; concurrency-token: version";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $"main.sessions {{ {gate}; ttl: 1d after seen }}",
            ["Bifrost:Metadata:1"] = $"main.visits {{ {gate}; ttl: 1d after seen; deferrable: enabled; undo-window: 90d }}",
            ["Bifrost:Metadata:2"] = $"main.members {{ {gate} }}",
            ["Bifrost:Metadata:3"] = "main.logins { history: enabled }",
            ["Bifrost:Metadata:4"] = ":root { history-table: main.history }",
            ["Bifrost:Metadata:5"] = $"main.rentals {{ {gate}; ttl: 1d after seen; deferrable: enabled; undo-window: 90d; tenant-filter: account_id }}",
        }).Build();

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite"));
                // The host's own purge loop would race the sweeps below.
                services.RemoveAll<IHostedService>();
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "dana"),
                        new Claim(ClaimTypes.Role, "manager"),
                        new Claim(Auth.LocalAuthClaims.Tenant, "acme"),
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
        await _host.StopAsync();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    [Theory]
    [InlineData("sessions", 0)]
    [InlineData("visits", 1)]
    public async Task AnApprovedPurge_ErasesTheRowsValues(string table, long changeSets)
    {
        await AddRowWithATrailAsync(table);
        (await KeptInUndoAsync()).Should().Be(changeSets, "control: the undo store holds the row's values where the table has one");
        await SweepAsync();

        (await DecideAsync("approve")).Should().Be((null, null));

        (await CountAsync(table, "1=1")).Should().Be(0);
        (await KeptInHistoryAsync()).Should().Be(0);
        (await KeptInUndoAsync()).Should().Be(0);
        (await CountAsync("history", "op = 'erase'")).Should().Be(1);
        (await CountAsync("change_sets", "1=1")).Should().Be(changeSets, "a purge cannot be undone");
    }

    [Fact]
    public async Task AnApprovedPurge_ClearsTheUndoRecordsOfItsRowsTenant()
    {
        await ExecAsync(
            "INSERT INTO change_set_deltas (change_set_id, \"table\", pk, op, inverse_op, before_image, created_at) VALUES " +
            "(0, 'main.rentals', '{\"id\":1}', 'delete', 'restore', '{\"id\":1,\"email\":\"zoe@old\",\"account_id\":\"zenith\"}', '2026-01-01')");
        await AddRowWithATrailAsync("rentals");
        (await KeptInUndoAsync()).Should().Be(1, "control");
        await SweepAsync();

        (await DecideAsync("approve")).Should().Be((null, null));

        (await CountAsync("rentals", "1=1")).Should().Be(0);
        (await KeptInUndoAsync()).Should().Be(0);
        (await CountAsync("change_set_deltas", "before_image LIKE '%zoe%'")).Should().Be(1);
    }

    [Fact]
    public async Task AnApprovedPurge_ErasesTheRowsThatGoWithItsRow()
    {
        await AddRowWithATrailAsync("sessions");
        (await MutateAsync("logins(insert: { session_id: 1, email: \"ann@login\" })")).Should().Be((null, null));
        (await KeptInHistoryAsync()).Should().Be(2, "control: history holds the login's values too");
        await SweepAsync();
        (await CountAsync("logins", "1=1")).Should().Be(1, "nothing goes before the approval");

        (await DecideAsync("approve")).Should().Be((null, null));

        (await CountAsync("logins", "1=1")).Should().Be(0);
        (await KeptInHistoryAsync()).Should().Be(0);
        (await CountAsync("history", "op = 'erase'")).Should().Be(2);
    }

    [Fact]
    public async Task ARowRenewedSinceTheSweep_IsKept()
    {
        await AddRowWithATrailAsync("sessions");
        await SweepAsync();
        await ExecAsync("UPDATE sessions SET seen = '2100-01-01 00:00:00'");

        await ApprovalIsRefusedAsync("sessions");

        (await DecideAsync("reject")).Should().Be((null, null));
    }

    [Theory]
    [InlineData("sessions", "a row that is not expired")]
    [InlineData("members", "a table without the rule")]
    public async Task TheMarkAlone_ErasesNothing(string table, string because)
    {
        await AddRowWithATrailAsync(table);
        await ExecAsync($"UPDATE {table} SET seen = '2100-01-01 00:00:00'");
        await ExecAsync(
            "INSERT INTO pending_changes (\"table\", op, intended_payload, requester, requester_context, \"state\") VALUES " +
            $"('main.{table}', 'delete', '{{\"id\":1}}', 'anonymous', " +
            "'{\"bifrost.approval.retention-purge\":true,\"bifrost.approval.stamped-columns\":[]}', 'pending')");

        await ApprovalIsRefusedAsync(table, because);
    }

    [Fact]
    public async Task ADeleteThatACallerSent_IsRecordedAsBefore()
    {
        await AddRowWithATrailAsync("sessions");
        (await MutateAsync("sessions(delete: { id: 1, version: 2 })")).Code.Should().Be("PENDING_APPROVAL");

        (await DecideAsync("approve")).Should().Be((null, null));

        (await CountAsync("sessions", "1=1")).Should().Be(0);
        (await CountAsync("history", "op = 'delete' AND \"before\" LIKE '%ann%'")).Should().Be(1);
    }

    [Theory]
    [InlineData("pending_changes(insert: { table: \"main.sessions\", op: \"delete\", intended_payload: \"{}\", state: \"pending\" })")]
    [InlineData("pending_changes(update: { id: 1, requester_context: \"{}\" })")]
    [InlineData("pending_changes(upsert: { id: 1, table: \"main.sessions\", op: \"delete\", intended_payload: \"{}\", state: \"pending\", requester_context: \"{}\" })")]
    [InlineData("pending_changes(delete: { id: 1 })")]
    [InlineData("pending_changes(sync: { id: 1, requester_context: \"{}\" })")]
    [InlineData("pending_changes(save: { _op: update, id: 1, requester_context: \"{}\" })")]
    [InlineData("pending_changes(delta: { updated: [{ id: 1, requester_context: \"{}\" }] })")]
    [InlineData("pending_changes_batch(actions: [{ update: { id: 1, requester_context: \"{}\" } }])")]
    public async Task ACaller_CannotWriteTheQueue(string field)
    {
        await AddRowWithATrailAsync("sessions");
        await SweepAsync();
        var before = await QueueAsync();

        (await MutateAsync(field)).Code.Should().Be("ACCESS_DENIED");

        (await QueueAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData(MutationIntentAction.Insert)]
    [InlineData(MutationIntentAction.Update)]
    [InlineData(MutationIntentAction.Delete)]
    public async Task AnAdapter_CannotWriteTheQueue(MutationIntentAction action)
    {
        var writer = _host.Services.GetRequiredService<IMutationIntentExecutor>();
        var data = new Dictionary<string, object?> { ["table"] = "main.sessions", ["requester_context"] = "{}" };
        if (action != MutationIntentAction.Insert)
            data["id"] = 1;
        var user = new Dictionary<string, object?> { ["user_id"] = "dana", ["roles"] = new[] { "manager" } };

        var single = () => writer.ExecuteAsync(new MutationIntent { Table = "main.pending_changes", Action = action, Data = data, UserContext = user });
        var batch = () => writer.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "main.pending_changes", Actions = new[] { new MutationBatchAction(action, data) }, UserContext = user,
        });

        (await single.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be("ACCESS_DENIED");
        (await batch.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be("ACCESS_DENIED");
    }

    private async Task ApprovalIsRefusedAsync(string table, string because = "")
    {
        var trail = await KeptInHistoryAsync();

        (await DecideAsync("approve")).Should().Be((NotDue, "CONFLICT"), because);

        (await CountAsync(table, "1=1")).Should().Be(1);
        (await KeptInHistoryAsync()).Should().Be(trail);
        (await CountAsync("pending_changes", "state = 'pending'")).Should().Be(1);
    }

    /// <summary>A row that expired long ago, and an approved update of it, which history records.</summary>
    private async Task AddRowWithATrailAsync(string table)
    {
        await ExecAsync($"INSERT INTO {table} (id, email, seen) VALUES (1, 'ann@old', '2000-01-01 00:00:00')");
        (await MutateAsync($"{table}(update: {{ id: 1, version: 1, email: \"ann@new\" }})")).Code.Should().Be("PENDING_APPROVAL");
        (await DecideAsync("approve")).Should().Be((null, null));
        (await KeptInHistoryAsync()).Should().Be(1, "control: history holds the row's values");
    }

    private async Task SweepAsync()
    {
        await _host.Services.GetRequiredService<RetentionPurgeEngine>().PurgeEndpointsOnceAsync(CancellationToken.None);
        (await CountAsync("pending_changes", "state = 'pending'")).Should().Be(1);
    }

    private Task<long> KeptInHistoryAsync() => CountAsync("history", "\"before\" LIKE '%ann%' OR \"after\" LIKE '%ann%'");

    private Task<long> KeptInUndoAsync() => CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'");

    private async Task<(string? Message, string? Code)> DecideAsync(string decision)
    {
        var id = await ScalarAsync("SELECT id FROM pending_changes WHERE state = 'pending'");
        return await MutateAsync($"{decision}(pendingChangeId: \"{id}\"{(decision == "reject" ? ", reason: \"renewed\"" : "")})");
    }

    private async Task<(string? Message, string? Code)> MutateAsync(string field)
    {
        var response = await _client.PostAsJsonAsync("/graphql", new { query = $"mutation {{ {field} }}" });
        var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        if (!reply.TryGetProperty("errors", out var errors))
            return (null, null);
        return (errors[0].GetProperty("message").GetString(),
            errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private async Task<string?> QueueAsync()
        => (string?)await ScalarAsync("SELECT group_concat(id || \"state\" || requester_context || intended_payload) FROM pending_changes");

    private async Task<long> CountAsync(string table, string where)
        => (long)(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"))!;

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }
}
