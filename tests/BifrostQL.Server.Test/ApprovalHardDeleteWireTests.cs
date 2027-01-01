using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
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
/// The approval queue does not keep <c>_hardDelete</c>, so a request that would wait for approval with
/// it is refused instead of becoming a soft delete.
/// </summary>
public sealed class ApprovalHardDeleteWireTests : IAsyncLifetime
{
    private const string NotAvailable =
        "Hard delete on 'main.notes' is not available: deletes of this table wait for approval, and an approved " +
        "delete is a soft delete. Send the delete without '_hardDelete'.";

    private string _dbPath = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"approval-hard-delete-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, deleted_at TEXT NULL);" +
            "CREATE TABLE plain_notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, deleted_at TEXT NULL);" +
            "CREATE TABLE ungated (id INTEGER PRIMARY KEY, title TEXT NOT NULL, deleted_at TEXT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);" +
            "INSERT INTO notes (id, title) VALUES (1, 'first');" +
            "INSERT INTO plain_notes (id, title) VALUES (1, 'first');" +
            "INSERT INTO ungated (id, title) VALUES (1, 'first');");

        const string gate = "approval: enabled; approver-role: manager; soft-delete: deleted_at";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $"main.notes {{ {gate}; soft-delete-hard-role: purge_admin }}",
            ["Bifrost:Metadata:1"] = $"main.plain_notes {{ {gate} }}",
            ["Bifrost:Metadata:2"] = "main.ungated { soft-delete: deleted_at; soft-delete-hard-role: purge_admin }",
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
                        new Claim(ClaimTypes.NameIdentifier, "dana"),
                        new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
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

    /// <summary>Every field of a gated table that takes the flag. A sync and a save take none for their nodes.</summary>
    [Theory]
    [InlineData("notes(delete: { id: 1 }, _hardDelete: true)")]
    [InlineData("notes_batch(actions: [{ delete: { id: 1 } }], _hardDelete: true)")]
    [InlineData("notes(delta: { deleted: [{ id: 1 }] }, _hardDelete: true)")]
    public async Task AHardDeleteThatWouldWait_IsRefused_AndNothingIsQueued(string field)
    {
        var (message, code) = await MutateAsync(field, "purge_admin");

        code.Should().Be("ACCESS_DENIED", message);
        message.Should().Be(NotAvailable);
        await NothingHappenedAsync("notes");
    }

    [Fact]
    public async Task ACallerWithoutTheRole_HearsThatFirst()
    {
        var (message, code) = await MutateAsync("notes(delete: { id: 1 }, _hardDelete: true)", "member");

        code.Should().Be("ACCESS_DENIED");
        message.Should().Be("Hard delete on 'main.notes' requires role 'purge_admin'.");
        await NothingHappenedAsync("notes");
    }

    [Fact]
    public async Task ATableThatDeclaresNoRole_SaysThatFirst()
    {
        var refusal = await IntentAsync("plain_notes", new() { ["user_id"] = "dana", ["roles"] = new[] { "purge_admin" } });

        refusal.ErrorCode.Should().Be("ACCESS_DENIED");
        refusal.Message.Should().Be("Hard delete on 'main.plain_notes' is not enabled for this table.");
        await NothingHappenedAsync("plain_notes");
    }

    [Theory]
    [InlineData("notes(delete: { id: 1 })")]
    [InlineData("notes(delete: { id: 1 }, _hardDelete: false)")]
    public async Task ADeleteWithoutTheFlag_StillWaitsForApproval(string field)
    {
        (await MutateAsync(field, "purge_admin")).Code.Should().Be("PENDING_APPROVAL");

        (await ScalarAsync("SELECT op FROM pending_changes")).Should().Be("delete");
    }

    [Fact]
    public async Task ATableWithoutTheGate_StillHardDeletes()
    {
        (await MutateAsync("ungated(delete: { id: 1 }, _hardDelete: true)", "purge_admin")).Message.Should().BeNull();

        (await ScalarAsync("SELECT COUNT(*) FROM ungated")).Should().Be(0L);
    }

    /// <summary>The engine's own purge is no request: what the gate answers it is unchanged.</summary>
    [Fact]
    public async Task ARetentionPurge_IsNotRefusedByThisRule()
    {
        var refusal = await IntentAsync("notes", new()
        {
            ["roles"] = new[] { "purge_admin" }, [HistoryErasure.ContextKey] = HistoryErasure.Marker,
        });

        refusal.ErrorCode.Should().Be("PENDING_APPROVAL");
    }

    private async Task<BifrostExecutionError> IntentAsync(string table, Dictionary<string, object?> userContext)
    {
        var delete = () => _host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = table, Action = MutationIntentAction.Delete, PrimaryKey = new object?[] { 1 }, UserContext = userContext,
            Data = new Dictionary<string, object?>(),
            ModuleArguments = new Dictionary<string, object?> { [SoftDeleteModuleApi.HardDeleteKey] = true },
        });
        return (await delete.Should().ThrowAsync<BifrostExecutionError>()).Which;
    }

    private async Task NothingHappenedAsync(string table)
    {
        (await ScalarAsync("SELECT COUNT(*) FROM pending_changes")).Should().Be(0L);
        (await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE deleted_at IS NULL")).Should().Be(1L);
    }

    private async Task<(string? Message, string? Code)> MutateAsync(string field, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query = $"mutation {{ {field} }}" }) };
        request.Headers.Add("X-Test-Role", role);
        var response = await _client.SendAsync(request);
        var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        if (!reply.TryGetProperty("errors", out var errors))
            return (null, null);
        return (errors[0].GetProperty("message").GetString(),
            errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code) ? code.GetString() : null);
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
