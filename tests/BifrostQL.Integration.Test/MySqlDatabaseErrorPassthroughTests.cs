using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.Infrastructure;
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
/// MySQL over GraphQL: a <c>CHECK</c> refusal (error 3819) answers <c>CHECK_VIOLATION</c> naming the
/// constraint, and a trigger's <c>SIGNAL SQLSTATE '45000'</c>, listed in
/// <c>:root { db-error-passthrough: 45000 }</c>, answers <c>VALIDATION_FAILED</c> with its
/// <c>MESSAGE_TEXT</c>, on a single insert and in a <c>_batch</c>. A <c>SIGNAL</c> with an unlisted
/// SQLSTATE keeps the sanitized <c>DATABASE_ERROR</c>.
/// </summary>
public sealed class MySqlDatabaseErrorPassthroughTests : IAsyncLifetime
{
    private const string SkipReason = "BIFROST_TEST_MYSQL environment variable not set";
    private const string Locked = "This week is locked. Ask an administrator to unlock it.";

    private static readonly string[] Ddl =
    {
        "CREATE TABLE weeks (id INT PRIMARY KEY, locked BOOLEAN NOT NULL)",
        """
        CREATE TABLE entries (
            id INT AUTO_INCREMENT PRIMARY KEY,
            week_id INT NOT NULL,
            hours INT NOT NULL,
            note VARCHAR(50) NULL,
            CONSTRAINT entries_hours_range CHECK (hours BETWEEN 0 AND 24))
        """,
        $"""
        CREATE TRIGGER entries_guard BEFORE INSERT ON entries FOR EACH ROW
        BEGIN
            IF (SELECT locked FROM weeks WHERE id = NEW.week_id) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '{Locked}';
            END IF;
            IF NEW.note = 'unlisted' THEN
                SIGNAL SQLSTATE '45001' SET MESSAGE_TEXT = 'internal-only-7c1d';
            END IF;
        END
        """,
        "INSERT INTO weeks VALUES (1, false), (2, true)",
    };

    private string? _master;
    private string _dbName = null!;
    private string _connectionString = null!;
    private IHost? _host;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _master = Environment.GetEnvironmentVariable("BIFROST_TEST_MYSQL");
        if (_master is null) return;
        _dbName = $"bifrost_db_error_passthrough_{Guid.NewGuid():N}";
        await ExecAsync(_master, $"CREATE DATABASE `{_dbName}`");
        _connectionString = new MySqlConnectionStringBuilder(_master) { Database = _dbName }.ConnectionString;
        foreach (var statement in Ddl)
            await ExecAsync(_connectionString, statement);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { db-error-passthrough: 45000 }",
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
                    .BindConnectionString(_connectionString)
                    .BindProvider("mysql"));
            });
            web.Configure(app => app.UseBifrostQL());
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
    public async Task CheckViolation_IsCheckViolation_NamingTheConstraint()
    {
        Skip.If(_host is null, SkipReason);

        var error = FirstError(await PostAsync("""mutation { entries(insert: { week_id: 1, hours: 31 }) }"""));

        error.GetProperty("message").GetString().Should().Be("The change does not satisfy a rule the database checks.");
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("CHECK_VIOLATION");
        error.GetProperty("extensions").GetProperty("constraint").GetString().Should().Be("entries_hours_range");
    }

    [SkippableFact]
    public async Task ListedSignal_AnswersItsMessage_OnAnInsert_AndInABatch()
    {
        Skip.If(_host is null, SkipReason);

        AssertLocked(await PostAsync("""mutation { entries(insert: { week_id: 2, hours: 8 }) }"""));
        AssertLocked(await PostAsync(
            """mutation { entries_batch(actions: [{ insert: { week_id: 1, hours: 3, note: "batch-first" } }, { insert: { week_id: 2, hours: 4 } }]) }"""));
        (await CountAsync("SELECT count(*) FROM entries")).Should().Be(0);
    }

    [SkippableFact]
    public async Task ListedSignal_InABatch_NamesTheActionTheTriggerRefused()
    {
        Skip.If(_host is null, SkipReason);

        var reply = await PostAsync(
            """mutation { entries_batch(actions: [{ insert: { week_id: 1, hours: 1 } }, { insert: { week_id: 1, hours: 2 } }, { insert: { week_id: 2, hours: 3 } }]) }""");

        AssertLocked(reply);
        FirstError(reply).GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
        (await CountAsync("SELECT count(*) FROM entries")).Should().Be(0);
    }

    [SkippableFact]
    public async Task UnlistedSignal_KeepsTheSanitizedDatabaseError()
    {
        Skip.If(_host is null, SkipReason);

        var error = FirstError(await PostAsync("""mutation { entries(insert: { week_id: 1, hours: 2, note: "unlisted" }) }"""));

        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("DATABASE_ERROR");
        error.GetRawText().Should().NotContain("internal-only-7c1d");
    }

    private static void AssertLocked(JsonDocument reply)
    {
        var error = FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(Locked);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("VALIDATION_FAILED");
        error.GetProperty("extensions").TryGetProperty("constraint", out _).Should().BeFalse("MySQL's SIGNAL names no constraint");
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
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
