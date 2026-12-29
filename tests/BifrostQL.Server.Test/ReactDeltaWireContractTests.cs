using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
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
/// Runs the exact HTTP bodies <c>useBifrostDelta</c> sends (<c>buildDeltaMutation</c> +
/// <c>buildDeltaVariables</c>) against a real server. The vitest suite pins the hook to
/// <c>delta-wire-contract.json</c>; this suite pins the server to the same file, so a builder
/// change the server would refuse fails one side or the other. The table has a composite key
/// with a <c>0</c> component, and its surviving <c>(1, 2)</c> row shows a delete by
/// <c>(1, 1)</c> did not widen to every row sharing <c>order_id = 1</c>.
/// </summary>
public sealed class ReactDeltaWireContractTests : IAsyncLifetime
{
    private static readonly string ContractPath = Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "delta-wire-contract.json");

    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"react-delta-contract-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            """
            CREATE TABLE lines (
                order_id INTEGER NOT NULL,
                line_no INTEGER NOT NULL,
                note TEXT NOT NULL,
                PRIMARY KEY (order_id, line_no));
            INSERT INTO lines (order_id, line_no, note) VALUES (1, 0, 'zero'), (1, 1, 'one-one'), (1, 2, 'one-two');
            """);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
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
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task MixedDelta_AppliesEveryList_ByCompositeKey_AndRepliesWithTheAffectedRowCount()
    {
        // Arrange
        using var contract = JsonDocument.Parse(await File.ReadAllTextAsync(ContractPath));
        var mixed = contract.RootElement.GetProperty("mixed");

        // Act
        using var reply = await PostAsync(mixed.GetProperty("request"));

        // Assert: the reply is the one the hook's tests are fed.
        reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());
        reply.RootElement.GetProperty("data").GetProperty("lines").GetInt32()
            .Should().Be(mixed.GetProperty("reply").GetProperty("data").GetProperty("lines").GetInt32());
        (await RowsAsync()).Should().Equal(
            "1|0|renamed",
            "1|2|one-two",
            "2|0|new");
    }

    [Fact]
    public async Task FailingDelta_WritesNothing_AndRepliesWithTheShapeTheHookReads()
    {
        // Arrange: the first insert has already run when the duplicate key fails.
        using var contract = JsonDocument.Parse(await File.ReadAllTextAsync(ContractPath));
        var failing = contract.RootElement.GetProperty("failing");
        var before = await RowsAsync();

        // Act
        using var reply = await PostAsync(failing.GetProperty("request"));

        // Assert
        reply.RootElement.GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0, reply.RootElement.GetRawText());
        var error = reply.RootElement.GetProperty("errors")[0];
        var expected = failing.GetProperty("reply").GetProperty("errors")[0];
        error.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
        error.GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be(expected.GetProperty("extensions").GetProperty("code").GetString(), "the hook hands this code to the application");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32()
            .Should().Be(expected.GetProperty("extensions").GetProperty("actionIndex").GetInt32());
        error.GetProperty("path")[0].GetString().Should().Be(expected.GetProperty("path")[0].GetString());
        reply.RootElement.GetProperty("data").GetProperty("lines").ValueKind.Should().Be(JsonValueKind.Null);
        (await RowsAsync()).Should().Equal(before, "one transaction: the rows ahead of the failure roll back");
    }

    private async Task<JsonDocument> PostAsync(JsonElement requestBody)
    {
        using var content = new StringContent(requestBody.GetRawText(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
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

    private async Task<List<string>> RowsAsync()
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT order_id, line_no, note FROM lines ORDER BY order_id, line_no";
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add($"{reader.GetInt64(0)}|{reader.GetInt64(1)}|{reader.GetString(2)}");
        return rows;
    }
}
