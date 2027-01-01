using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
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
/// Approving a queued change runs the whole transformer chain a second time. Under the production
/// registration, each field that queues a change stores what the second run needs, so an approved
/// change writes what the requester asked for, or is refused.
/// </summary>
public sealed class ApprovalReplayWireTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"approval-replay-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
            "CREATE TABLE invoices (id INTEGER PRIMARY KEY, customer_id INTEGER NULL REFERENCES customers(id), name TEXT NOT NULL, version INTEGER NOT NULL);" +
            "CREATE TABLE ledgers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, version BIGINT NOT NULL);" +
            "CREATE TABLE grades (id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);" +
            "CREATE TABLE tasks (id INTEGER PRIMARY KEY, title TEXT NOT NULL, grade TEXT NULL REFERENCES grades(code), total BIGINT NULL, ratio REAL NULL);" +
            "CREATE TABLE owned (id INTEGER PRIMARY KEY, title TEXT NOT NULL, secret TEXT NULL, updated_by TEXT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);" +
            "INSERT INTO customers (id, name) VALUES (1, 'acme');" +
            "INSERT INTO invoices (id, customer_id, name, version) VALUES (1, 1, 'first', 1);" +
            "INSERT INTO ledgers (id, name, version) VALUES (1, 'first', 1);" +
            "INSERT INTO grades (code) VALUES ('open'), ('on hold');" +
            "INSERT INTO tasks (id, title, grade) VALUES (1, 'first', 'open');" +
            "INSERT INTO owned (id, title) VALUES (1, 'first');");

        const string gate = "approval: enabled; approver-role: manager";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { user-audit-key: user_id }",
            ["Bifrost:Metadata:1"] = $"main.invoices {{ {gate}; concurrency-token: version }}",
            ["Bifrost:Metadata:2"] = $"main.ledgers {{ {gate}; concurrency-token: version }}",
            ["Bifrost:Metadata:3"] = "main.grades { enum: code }",
            ["Bifrost:Metadata:4"] = $"main.tasks {{ {gate} }}",
            ["Bifrost:Metadata:5"] = $"main.owned {{ {gate}; policy-actions: read, create, update, delete; policy-write-deny: secret, updated_by }}",
            ["Bifrost:Metadata:6"] = "main.owned.updated_by { populate: updated-by }",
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
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, context.Request.Headers["X-Test-User"].ToString()),
                        new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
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

    public static TheoryData<string> VersionedWrites => new()
    {
        "invoices(update: { id: 1, name: \"renamed\", version: 1 })",
        "invoices(upsert: { id: 1, name: \"renamed\", version: 1 })",
        "invoices_batch(actions: [{ update: { id: 1, name: \"renamed\", version: 1 } }])",
        "invoices_batch(actions: [{ upsert: { id: 1, name: \"renamed\", version: 1 } }])",
        "invoices(delta: { updated: [{ id: 1, name: \"renamed\", version: 1 }] })",
        "invoices(save: { id: 1, name: \"renamed\", version: 1 })",
        "customers(save: { id: 1, name: \"acme\", invoices: [{ id: 1, name: \"renamed\", version: 1 }] })",
        "invoices(sync: { id: 1, name: \"renamed\", version: 1 })",
        "ledgers(update: { id: 1, name: \"renamed\", version: 1 })",
    };

    [Theory]
    [MemberData(nameof(VersionedWrites))]
    public async Task EveryFieldThatQueuesAnUpdate_KeepsTheVersionTheRequesterRead(string field)
    {
        var table = field.StartsWith("ledgers") ? "ledgers" : "invoices";
        await QueueAsync(field);
        (await ScalarAsync("SELECT json_extract(intended_payload, '$.version') FROM pending_changes")).Should().Be(1L);

        (await ApproveAsync()).Error.Should().BeNull();

        (await ScalarAsync($"SELECT name || ':' || version FROM {table}")).Should().Be("renamed:2");
        (await ScalarAsync("SELECT state FROM pending_changes")).Should().Be("approved");
    }

    [Theory]
    [MemberData(nameof(VersionedWrites))]
    public async Task EveryFieldThatQueuesAnUpdate_LosesToAnEditMadeSince(string field)
    {
        var table = field.StartsWith("ledgers") ? "ledgers" : "invoices";
        await QueueAsync(field);
        await ExecAsync($"UPDATE {table} SET name = 'theirs', version = 2");

        (await ApproveAsync()).Code.Should().Be("CONFLICT");

        (await ScalarAsync($"SELECT name || ':' || version FROM {table}")).Should().Be("theirs:2");
        (await ScalarAsync("SELECT state FROM pending_changes")).Should().Be("pending");
    }

    [Theory]
    [InlineData("tasks(update: { id: 1, grade: on_hold })")]
    [InlineData("tasks_batch(actions: [{ update: { id: 1, grade: on_hold } }])")]
    [InlineData("tasks(save: { id: 1, grade: on_hold })")]
    public async Task AnEnumValue_IsTranslatedOnceMore_FromItsName(string field)
    {
        await QueueAsync(field.Replace("on_hold", await EnumNameAsync()));

        (await ApproveAsync()).Error.Should().BeNull();

        (await ScalarAsync("SELECT grade FROM tasks")).Should().Be("on hold");
    }

    [Fact]
    public async Task ABigInteger_IsQueuedAsItsNumber()
    {
        await QueueAsync("tasks(update: { id: 1, total: 9007199254740993 })");

        (await ApproveAsync()).Error.Should().BeNull();

        (await ScalarAsync("SELECT total FROM tasks")).Should().Be(9007199254740993L);
    }

    [Fact]
    public async Task AnInfinity_CanBeQueued()
    {
        var write = () => _host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "tasks", Action = MutationIntentAction.Update, PrimaryKey = new object?[] { 1 },
            Data = new Dictionary<string, object?> { ["ratio"] = "Infinity" },
            UserContext = new Dictionary<string, object?> { ["user_id"] = "dana", ["roles"] = new[] { "member" } },
        });
        (await write.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be("PENDING_APPROVAL");

        (await ApproveAsync()).Error.Should().BeNull();

        (await ScalarAsync("SELECT ratio FROM tasks")).Should().Be(double.PositiveInfinity);
    }

    /// <summary>The policy judges what the requester sent, on the replay as on the request.</summary>
    [Theory]
    [InlineData("owned(update: { id: 1, title: \"renamed\" })", 1)]
    [InlineData("owned(insert: { title: \"renamed\" })", 2)]
    public async Task AColumnTheServerStamps_MayBeClosedToTheRequester(string field, int id)
    {
        await QueueAsync(field);

        (await ApproveAsync()).Error.Should().BeNull();

        (await ScalarAsync($"SELECT title || ':' || updated_by FROM owned WHERE id = {id}")).Should().Be("renamed:dana");
    }

    [Fact]
    public async Task AClosedColumnTheServerDidNotStamp_IsStillRefusedOnTheReplay()
    {
        await QueueAsync("owned(update: { id: 1, title: \"renamed\" })");
        await ExecAsync("UPDATE pending_changes SET intended_payload = json_set(intended_payload, '$.secret', 'forged')");

        (await ApproveAsync()).Code.Should().Be("ACCESS_DENIED");

        (await ScalarAsync("SELECT title FROM owned")).Should().Be("first");
    }

    /// <summary>The condition a client sends with the key, beside a column the server stamps and on an enum.</summary>
    [Theory]
    [InlineData("owned(delete: { id: 1, title: \"first\" })", "owned", "title = 'theirs'")]
    [InlineData("owned_batch(actions: [{ delete: { id: 1, title: \"first\" } }])", "owned", "title = 'theirs'")]
    [InlineData("owned(delta: { deleted: [{ id: 1, title: \"first\" }] })", "owned", "title = 'theirs'")]
    [InlineData("tasks(delete: { id: 1, grade: open })", "tasks", "grade = 'on hold'")]
    public async Task ADeletesCondition_IsAskedOnTheApproval(string field, string table, string edit)
    {
        field = field.Replace("open", await EnumNameAsync("open"));
        await QueueAsync(field);
        await ExecAsync($"UPDATE {table} SET {edit}");
        (await ApproveAsync()).Code.Should().Be("CONFLICT");
        (await ScalarAsync($"SELECT COUNT(*) FROM {table}")).Should().Be(1L);
        (await ScalarAsync("SELECT state FROM pending_changes")).Should().Be("pending");

        await ExecAsync($"UPDATE {table} SET {(table == "owned" ? "title = 'first'" : "grade = 'open'")}");
        (await ApproveAsync()).Error.Should().BeNull();
        (await ScalarAsync($"SELECT COUNT(*) FROM {table}")).Should().Be(0L);
    }

    private async Task<string> EnumNameAsync(string value = "hold")
    {
        var reply = await PostAsync("{ __type(name: \"gradesValues\") { enumValues { name } } }", "dana", "member");
        return reply.GetProperty("data").GetProperty("__type").GetProperty("enumValues").EnumerateArray()
            .Select(v => v.GetProperty("name").GetString()!).Single(n => n.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private async Task QueueAsync(string field)
    {
        var (error, code) = Outcome(await PostAsync($"mutation {{ {field} }}", "dana", "member"));
        code.Should().Be("PENDING_APPROVAL", error);
        (await ScalarAsync("SELECT COUNT(*) FROM pending_changes")).Should().Be(1L);
    }

    private async Task<(string? Error, string? Code)> ApproveAsync()
        => Outcome(await PostAsync("mutation { approve(pendingChangeId: \"1\") }", "priya", "manager"));

    private static (string? Error, string? Code) Outcome(JsonElement reply)
        => reply.TryGetProperty("errors", out var errors)
            ? (errors[0].GetProperty("message").GetString(),
                errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code) ? code.GetString() : null)
            : (null, null);

    private async Task<JsonElement> PostAsync(string query, string user, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query }) };
        request.Headers.Add("X-Test-User", user);
        request.Headers.Add("X-Test-Role", role);
        var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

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
