using BifrostQL.Integration.Test.Infrastructure;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.MySql;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The consumer docs publish MySQL DDL for the shared <c>__history</c> table
/// (concepts/temporal-history.md) and the CDC <c>__outbox</c> table
/// (concepts/cdc-outbound-events.md). This fixture runs that DDL exactly as the pages print it
/// (the "MySQL:" sql block is read from the page at test time, so a doc edit is re-verified),
/// loads a model over it through <c>AddBifrostQL</c>, and proves an insert and an update through
/// the GraphQL front door each write a trail row and an outbox row, and that the background
/// dispatcher drains the outbox and stamps <c>dispatched_at</c> (<c>DATETIME(6)</c>,
/// <c>TINYINT(1) dead</c>).
/// </summary>
public sealed class MySqlHistoryAndOutboxDdlTests : IAsyncLifetime
{
    private const string SkipReason = "BIFROST_TEST_MYSQL environment variable not set";

    private string? _master;
    private string _dbName = null!;
    private string _connectionString = null!;
    private IHost? _host;
    private HttpClient _client = null!;
    private readonly CapturingSink _sink = new();

    public async Task InitializeAsync()
    {
        _master = Environment.GetEnvironmentVariable("BIFROST_TEST_MYSQL");
        if (_master is null) return;
        _dbName = $"bifrost_hist_outbox_{Guid.NewGuid():N}";
        await ExecAsync(_master, $"CREATE DATABASE `{_dbName}`");
        _connectionString = new MySqlConnectionStringBuilder(_master) { Database = _dbName }.ConnectionString;

        await ExecAsync(_connectionString,
            "CREATE TABLE orders (id INT AUTO_INCREMENT PRIMARY KEY, status VARCHAR(32) NOT NULL, total DECIMAL(10,2) NOT NULL)");
        foreach (var statement in DocMySqlDdl("concepts/temporal-history.md", "__history"))
            await ExecAsync(_connectionString, statement);
        foreach (var statement in DocMySqlDdl("concepts/cdc-outbound-events.md", "__outbox"))
            await ExecAsync(_connectionString, statement);

        var metadata = new[]
        {
            $":root {{ history-table: {_dbName}.__history; outbox-table: {_dbName}.__outbox }}",
            "*.orders { history: enabled; emit-events: insert,update; event-sink: outbox; event-payload: changed }",
        };
        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        for (var i = 0; i < metadata.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                // Registered before AddBifrostQL so the dispatcher drains into it.
                services.AddSingleton<IEventSink>(_sink);
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(_connectionString)
                    .BindProvider("mysql"));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, "u-1") }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        if (_host is null) return;
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        MySqlConnection.ClearAllPools();
        await TestDatabaseDrop.MySqlAsync(_master!, _dbName);
    }

    [SkippableFact]
    public async Task DocumentedDdl_RecordsHistory_AndDrainsTheOutbox()
    {
        Skip.If(_host is null, SkipReason);

        var insert = await SendAsync("mutation { orders(insert: { status: \"packing\", total: 240.00 }) }");
        insert.RootElement.TryGetProperty("errors", out _).Should().BeFalse(insert.RootElement.GetRawText());
        var id = await ScalarAsync("SELECT id FROM orders");

        var update = await SendAsync($"mutation {{ orders(update: {{ id: {id}, status: \"shipped\" }}) }}");
        update.RootElement.TryGetProperty("errors", out _).Should().BeFalse(update.RootElement.GetRawText());

        // History: one trail row per operation, with the serialized key in the JSON column.
        (await ScalarAsync("SELECT COUNT(*) FROM __history WHERE op = 'insert'")).Should().Be("1");
        (await ScalarAsync("SELECT COUNT(*) FROM __history WHERE op = 'update'")).Should().Be("1");
        (await ScalarAsync("SELECT JSON_EXTRACT(`after`, '$.status') FROM __history WHERE op = 'update'"))
            .Should().Be("\"shipped\"");
        (await ScalarAsync("SELECT JSON_EXTRACT(`before`, '$.status') FROM __history WHERE op = 'update'"))
            .Should().Be("\"packing\"");

        // Outbox: one event row per operation, written in the same transaction.
        (await ScalarAsync("SELECT COUNT(*) FROM __outbox")).Should().Be("2");
        (await ScalarAsync("SELECT JSON_EXTRACT(payload, '$.status') FROM __outbox WHERE op = 'update'"))
            .Should().Be("\"shipped\"");

        // Dispatcher: drains both rows through the sink and stamps dispatched_at. It polls every
        // few seconds, so wait for the stamp rather than racing the first pass.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline
               && await ScalarAsync("SELECT COUNT(*) FROM __outbox WHERE dispatched_at IS NOT NULL AND dead = 0") != "2")
            await Task.Delay(TimeSpan.FromMilliseconds(250));

        (await ScalarAsync("SELECT COUNT(*) FROM __outbox WHERE dispatched_at IS NOT NULL AND dead = 0"))
            .Should().Be("2", "the dispatcher drains the documented outbox table");
        _sink.Delivered.Should().HaveCount(2);
    }

    /// <summary>
    /// The statements of the first "MySQL:" sql block after the CREATE TABLE of
    /// <paramref name="table"/>'s section on a consumer docs page.
    /// </summary>
    private static IEnumerable<string> DocMySqlDdl(string page, string table)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "site", "src", "content", "docs", page));
        var match = Regex.Match(text, @"MySQL:\s*```sql\s*(?<ddl>.*?)```", RegexOptions.Singleline);
        match.Success.Should().BeTrue($"{page} carries a MySQL DDL block");
        var ddl = match.Groups["ddl"].Value;
        ddl.Should().Contain($"CREATE TABLE {table}");
        return ddl.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private async Task<JsonDocument> SendAsync(string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
        request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class CapturingSink : IEventSink
    {
        public ConcurrentBag<JsonObject> Delivered { get; } = new();

        public ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Delivered.Add(envelope);
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }
}
