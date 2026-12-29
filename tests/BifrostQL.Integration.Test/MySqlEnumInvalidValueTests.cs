using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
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
/// A label a MySQL <c>ENUM</c> column does not list is refused under strict mode with error 1265
/// (SQLSTATE <c>01000</c>), which answered the sanitized <c>DATABASE_ERROR</c> where PostgreSQL's
/// enum answers <c>INVALID_VALUE</c>. It is now <c>INVALID_VALUE</c>, and a batch at or above
/// <c>bulk-batch-threshold</c> whose set-based statement it refuses runs again on the per-row path,
/// so the error names the action (<c>extensions.actionIndex</c>) as a constraint refusal does.
/// </summary>
public sealed class MySqlEnumInvalidValueTests : IAsyncLifetime
{
    private const string SkipReason = "BIFROST_TEST_MYSQL environment variable not set";

    private TestDatabase? _db;
    private IHost? _host;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql)) return;
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "enum invalid value");
        await _db.ExecuteAsync("CREATE TABLE orders (id INT PRIMARY KEY, side ENUM('buy', 'sell') NOT NULL, qty INT NOT NULL)");
        await _db.ExecuteAsync("INSERT INTO orders VALUES (1, 'buy', 1), (2, 'buy', 1)");

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $"{_db.Name}.orders {{ bulk-batch-threshold: 50 }}",
        }).Build();
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(_db.ConnectionString)
                    .BindProvider("mysql"));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            MySqlConnection.ClearAllPools();
        }
        if (_db is not null) await _db.DisposeAsync();
    }

    [Fact]
    public async Task An_insert_with_a_label_the_enum_lacks_is_an_invalid_value()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var error = FirstError(await PostAsync("""mutation { orders(insert: { id: 3, side: "hold", qty: 1 }) }"""));

        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        // Server validation refuses it first, from the ENUM's own members (H-54), so the message
        // names what the column accepts; the code is the one MySQL's own refusal maps to.
        error.GetProperty("message").GetString().Should().Be("side must be one of: buy, sell.");
        error.GetRawText().Should().NotContain("hold", "the refused value stays off the wire");
        (await CountAsync("SELECT count(*) FROM orders")).Should().Be(2);
    }

    [Fact]
    public async Task A_bulk_sized_batch_names_the_action_with_the_label_the_enum_lacks()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        // 58 inserts and two updates: 60 actions, above the threshold, with the bad label at 37.
        var actions = Enumerable.Range(0, 58)
            .Select(i => $"{{ insert: {{ id: {100 + i}, side: \"{(i == 37 ? "hold" : "sell")}\", qty: {i + 1} }} }}")
            .Concat(new[] { "{ update: { id: 1, side: \"sell\" } }", "{ update: { id: 2, qty: 9 } }" });
        var reply = await PostAsync($"mutation {{ orders_batch(actions: [{string.Join(", ", actions)}]) }}");

        var error = FirstError(reply);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(37);
        (await CountAsync("SELECT count(*) FROM orders")).Should().Be(2, "the batch rolled back whole");
        (await CountAsync("SELECT count(*) FROM orders WHERE side = 'buy' AND qty = 1")).Should().Be(2);
    }

    [Fact]
    public async Task Control_the_same_batch_with_listed_labels_commits()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var actions = Enumerable.Range(0, 58).Select(i => $"{{ insert: {{ id: {100 + i}, side: \"sell\", qty: {i + 1} }} }}");
        var reply = await PostAsync($"mutation {{ orders_batch(actions: [{string.Join(", ", actions)}]) }}");

        reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());
        (await CountAsync("SELECT count(*) FROM orders WHERE side = 'sell'")).Should().Be(58);
    }

    private static JsonElement FirstError(JsonDocument reply)
    {
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(reply.RootElement.GetRawText());
        return errors[0];
    }

    private async Task<JsonDocument> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new MySqlConnection(_db!.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
