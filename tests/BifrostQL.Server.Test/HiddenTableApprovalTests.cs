using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A <c>ttl</c> purge of a hidden table that requires approval queues its deletes like any other. Its
/// approver finds and decides them over HTTP, and nobody else learns that the table is there.
/// </summary>
public sealed class HiddenTableApprovalTests : IAsyncDisposable
{
    private const string Unavailable = "The approval target table is unavailable.";

    private readonly LogLines _log = new();
    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    /// <param name="exposedGate">Whether an exposed table requires approval too; the schema had both fields only then.</param>
    private async Task StartAsync(bool exposedGate)
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"hidden-approval-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "CREATE TABLE sessions (id INTEGER PRIMARY KEY, seen DATETIME NULL);" +
            "INSERT INTO sessions (id, seen) VALUES (1, '2000-01-01 00:00:00');" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);");

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] =
                "main.sessions { visibility: hidden; approval: enabled; approver-role: manager; ttl: 1d after seen }",
        };
        if (exposedGate)
            settings["Bifrost:Metadata:1"] = "main.notes { approval: enabled; approver-role: editor }";
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        _host = await new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_log))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(o => o
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString($"Data Source={_dbPath}")
                        .BindProvider("sqlite"));
                    // The host's own purge loop would race the sweeps of the test.
                    services.RemoveAll<IHostedService>();
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, "dana"),
                            new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                        }, "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
        _client = _host.GetTestClient();

        await new RetentionPurgeEngine(
            _host.Services.GetRequiredService<IQueryIntentExecutor>(),
            _host.Services.GetRequiredService<IMutationIntentExecutor>(),
            _host.Services.GetRequiredService<PathCache<Inputs>>()).PurgeEndpointsOnceAsync(CancellationToken.None);
        (await ScalarAsync("SELECT COUNT(*) FROM pending_changes WHERE state = 'pending'")).Should().Be(1L);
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
    [InlineData(true, "approve(pendingChangeId: \"1\")", "approved", 0)]
    [InlineData(true, "reject(pendingChangeId: \"1\", reason: \"keep it\")", "rejected", 1)]
    [InlineData(false, "approve(pendingChangeId: \"1\")", "approved", 0)]
    [InlineData(false, "reject(pendingChangeId: \"1\", reason: \"keep it\")", "rejected", 1)]
    public async Task ItsApprover_DecidesTheChange(bool exposedGate, string field, string state, long rowsLeft)
    {
        await StartAsync(exposedGate);
        (await MutateAsync(field, "manager")).Should().BeNull();

        (await ScalarAsync("SELECT state FROM pending_changes")).Should().Be(state);
        (await ScalarAsync("SELECT COUNT(*) FROM sessions")).Should().Be(rowsLeft);
    }

    [Theory]
    [InlineData("approve(pendingChangeId: \"1\")", "clerk")]
    [InlineData("reject(pendingChangeId: \"1\", reason: \"no\")", "clerk")]
    [InlineData("approve(pendingChangeId: \"1\")", "editor")]
    public async Task AnyoneElse_IsAnsweredAsForATableThatIsNotThere(string field, string role)
    {
        await StartAsync(exposedGate: true);
        _log.Lines.Clear();
        var hidden = await MutateAsync(field, role);
        var logged = _log.Lines.ToArray();
        await ExecAsync("UPDATE pending_changes SET \"table\" = 'main.nowhere'");
        var missing = await MutateAsync(field, role);

        hidden.Should().Be(Unavailable).And.Be(missing);
        logged.Should().NotContain(line => line.Contains("sessions", StringComparison.OrdinalIgnoreCase));
        (await ScalarAsync("SELECT state FROM pending_changes")).Should().Be("pending");
        (await ScalarAsync("SELECT COUNT(*) FROM sessions")).Should().Be(1L);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ItsApprover_FindsTheChangeInTheList(bool exposedGate)
    {
        await StartAsync(exposedGate);
        var change = (await ListedAsync("manager")).Should().ContainSingle().Subject;
        change.Should().Be("main.sessions|delete|pending");
    }

    // The queue also holds a change to the table whose approver is "editor", and one that the caller requested.
    [Theory]
    [InlineData("manager", "main.sessions|delete|pending", "main.sessions|update|pending")]
    [InlineData("editor", "main.notes|insert|pending", "main.sessions|update|pending")]
    [InlineData("clerk", "main.sessions|update|pending")]
    public async Task EachCaller_SeesOnlyTheChangesTheyMayDecideOrRequested(string role, params string[] listed)
    {
        await StartAsync(exposedGate: true);
        await ExecAsync(
            "INSERT INTO pending_changes (\"table\", op, intended_payload, requester, \"state\") VALUES " +
            "('main.notes', 'insert', '{}', 'carl', 'pending'), ('main.sessions', 'update', '{}', 'dana', 'pending')");

        (await ListedAsync(role)).Should().BeEquivalentTo(listed);
    }

    [Fact]
    public async Task TheTable_StaysOutOfTheSchema()
    {
        await StartAsync(exposedGate: true);
        (await SendAsync("{ sessions { data { id } } }", "manager")).TryGetProperty("errors", out _).Should().BeTrue();
        (await SendAsync("{ __schema { types { name } } }", "manager")).GetProperty("data").ToString()
            .Should().Contain("\"notes\"").And.NotContain("sessions");
        (await MutateAsync("sessions(delete: { id: 1 })", "manager")).Should().Contain("sessions");
        (await ScalarAsync("SELECT COUNT(*) FROM sessions")).Should().Be(1L);
    }

    /// <summary>Sends one mutation field; returns the error message, or null.</summary>
    private async Task<string?> MutateAsync(string field, string role)
    {
        var reply = await SendAsync($"mutation {{ {field} }}", role);
        return reply.TryGetProperty("errors", out var errors) ? errors[0].GetProperty("message").GetString() : null;
    }

    /// <summary>The changes <c>pending_changes</c> lists, each as table, operation and state.</summary>
    private async Task<IReadOnlyList<string>> ListedAsync(string role)
        => (await SendAsync("{ pending_changes { data { table op state } } }", role))
            .GetProperty("data").GetProperty("pending_changes").GetProperty("data").EnumerateArray()
            .Select(row => $"{row.GetProperty("table")}|{row.GetProperty("op")}|{row.GetProperty("state")}").ToArray();

    private async Task<JsonElement> SendAsync(string query, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query }) };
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

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }
}
