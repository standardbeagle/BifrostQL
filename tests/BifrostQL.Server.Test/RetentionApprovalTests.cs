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
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A <c>ttl</c> purge of a table that requires approval queues each expired row once, until somebody
/// decides the change.
/// </summary>
public sealed class RetentionApprovalTests : IAsyncLifetime
{
    private const string Seen = "'2000-01-01 00:00:00'";

    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retention-approval-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE sessions (id INTEGER PRIMARY KEY, seen DATETIME NULL);" +
            "CREATE TABLE shares (owner TEXT NOT NULL, slot INTEGER NOT NULL, seen DATETIME NULL, PRIMARY KEY (owner, slot));" +
            "CREATE TABLE drafts (id INTEGER PRIMARY KEY, seen DATETIME NULL, deleted_at DATETIME NULL);" +
            "CREATE TABLE tenant_notes (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, seen DATETIME NULL);" +
            "CREATE TABLE vaults (id INTEGER PRIMARY KEY, seen DATETIME NULL);" +
            "CREATE TABLE lockers (id INTEGER PRIMARY KEY, owner TEXT NULL, seen DATETIME NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);");

        const string rules = "approval: enabled; approver-role: manager; ttl: 1d after seen";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $"main.sessions {{ {rules} }}",
            ["Bifrost:Metadata:1"] = $"main.shares {{ {rules} }}",
            ["Bifrost:Metadata:2"] = $"main.drafts {{ {rules}; soft-delete: deleted_at }}",
            ["Bifrost:Metadata:3"] = $"main.tenant_notes {{ {rules}; tenant-filter: tenant_id }}",
            ["Bifrost:Metadata:4"] = $"main.vaults {{ {rules}; policy-actions: read, delete[manager] }}",
            ["Bifrost:Metadata:5"] = $"main.lockers {{ {rules}; auto-filter: owner:department }}",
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
                        new Claim(ClaimTypes.Role, "manager"),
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
    [InlineData("sessions", "INSERT INTO sessions (id, seen) VALUES (1, " + Seen + "), (2, " + Seen + ")")]
    [InlineData("shares", "INSERT INTO shares (owner, slot, seen) VALUES ('Zoë \"z\"', 1, " + Seen + "), ('Zoë \"z\"', 2, " + Seen + ")")]
    [InlineData("drafts", "INSERT INTO drafts (id, seen) VALUES (1, " + Seen + "), (2, " + Seen + ")")]
    [InlineData("tenant_notes", "INSERT INTO tenant_notes (id, tenant_id, seen) VALUES (1, 'a', " + Seen + "), (2, 'b', " + Seen + ")")]
    [InlineData("vaults", "INSERT INTO vaults (id, seen) VALUES (1, " + Seen + "), (2, " + Seen + ")")]
    [InlineData("lockers", "INSERT INTO lockers (id, owner, seen) VALUES (1, 'x', " + Seen + "), (2, 'y', " + Seen + ")")]
    public async Task ASecondSweep_DoesNotQueueTheSameRowsAgain(string table, string insert)
    {
        await ExecAsync(insert);

        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);
        (await PendingAsync()).Should().Be(2);
        var second = await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);

        (await PendingAsync()).Should().Be(2);
        (second.RowsPurged, second.RowsFailed, second.SweepsFailed).Should().Be((0, 0, 0));
        (await ScalarAsync($"SELECT COUNT(*) FROM {table}")).Should().Be(2);
    }

    // The replay has no caller either, so the rules about one do not stop it.
    [Theory]
    [InlineData("sessions")]
    [InlineData("vaults")]
    [InlineData("lockers")]
    public async Task AnApprovedPurge_DeletesTheRow(string table)
    {
        await ExecAsync($"INSERT INTO {table} (id, seen) VALUES (1, {Seen})");
        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);

        await DecideAsync("approve", "");

        (await ScalarAsync($"SELECT COUNT(*) FROM {table}")).Should().Be(0);
        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);
        (await PendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AfterARejection_TheNextSweepQueuesTheRowAgain_Once()
    {
        await ExecAsync($"INSERT INTO sessions (id, seen) VALUES (1, {Seen})");
        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);
        await DecideAsync("reject", ", reason: \"keep it\"");

        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);
        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);

        (await PendingAsync()).Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM pending_changes")).Should().Be(2);
    }

    [Fact]
    public async Task ADeleteThatACallerSent_DoesNotHoldBackThePurge()
    {
        await ExecAsync($"INSERT INTO sessions (id, seen) VALUES (1, {Seen})");
        (await MutateAsync("sessions(delete: { id: 1 })")).Should().Be("PENDING_APPROVAL");

        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);
        await Engine().PurgeEndpointsOnceAsync(CancellationToken.None);

        (await PendingAsync()).Should().Be(2);
    }

    [Fact]
    public async Task RowsThatWait_DoNotUseUpThePass()
    {
        await ExecAsync($"INSERT INTO sessions (id, seen) VALUES (1, {Seen}), (2, {Seen}), (3, {Seen})");

        for (var sweep = 1; sweep <= 3; sweep++)
        {
            await Engine(maxRowsPerPass: 1).PurgeEndpointsOnceAsync(CancellationToken.None);
            (await PendingAsync()).Should().Be(sweep);
        }

        (await Engine().PurgeEndpointsOnceAsync(CancellationToken.None, dryRun: true)).Candidates.Should().BeEmpty();
    }

    private RetentionPurgeEngine Engine(int maxRowsPerPass = RetentionPurgeEngine.DefaultMaxRowsPerPass) => new(
        _host.Services.GetRequiredService<IQueryIntentExecutor>(),
        _host.Services.GetRequiredService<IMutationIntentExecutor>(),
        _host.Services.GetRequiredService<PathCache<Inputs>>(),
        batchSize: 2, maxRowsPerPass: maxRowsPerPass);

    private async Task DecideAsync(string decision, string arguments)
    {
        var id = await ScalarAsync("SELECT id FROM pending_changes");
        (await MutateAsync($"{decision}(pendingChangeId: \"{id}\"{arguments})")).Should().BeNull();
    }

    private Task<long> PendingAsync() => ScalarAsync("SELECT COUNT(*) FROM pending_changes WHERE state = 'pending'");

    /// <summary>Sends one mutation field; returns the error code, the message when it has none, or null.</summary>
    private async Task<string?> MutateAsync(string field)
    {
        var response = await _client.PostAsJsonAsync("/graphql", new { query = $"mutation {{ {field} }}" });
        var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        if (!reply.TryGetProperty("errors", out var errors))
            return null;
        return errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code)
            ? code.GetString()
            : errors[0].GetProperty("message").GetString();
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
