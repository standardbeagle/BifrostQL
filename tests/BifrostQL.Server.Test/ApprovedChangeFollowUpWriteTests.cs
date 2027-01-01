using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Workflows;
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
/// An approved change sets off what any other write does: a workflow, the audit row of a state
/// transition. Those writes are ordinary ones, so the target table's rules (encryption, validation,
/// approval) hold for them as they do after a write that needed no approval. Runs under the
/// production registration: the change is queued and approved over HTTP.
/// </summary>
public sealed class ApprovedChangeFollowUpWriteTests : IAsyncLifetime
{
    private const string KeyRef = "config:notes";
    private const string Body = "call the customer back";

    private string _dbPath = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"approval-follow-up-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL, updated_by TEXT NULL);" +
            "CREATE TABLE ungated (id INTEGER PRIMARY KEY, status TEXT NOT NULL, updated_by TEXT NULL);" +
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, body_bidx TEXT NULL);" +
            "CREATE TABLE totals (id INTEGER PRIMARY KEY, name TEXT NOT NULL, updated_by TEXT NULL, version INTEGER NOT NULL);" +
            "INSERT INTO totals (id, name, version) VALUES (1, 'first', 1);" +
            "CREATE TABLE audit_log (audit_id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NULL, " +
            "actor_user_id TEXT NULL, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, " +
            "summary TEXT NULL, created_at TEXT NOT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);" +
            "INSERT INTO tickets (id, status) VALUES (1, 'open');" +
            "INSERT INTO ungated (id, status) VALUES (1, 'open');");
    }

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        await Task.CompletedTask;
    }

    /// <summary>The write to <c>ungated</c> is the control: the same workflow after a write without approval.</summary>
    [Theory]
    [InlineData("tickets", "on-mutation")]
    [InlineData("tickets", "on-state-transition")]
    [InlineData("ungated", "on-mutation")]
    [InlineData("ungated", "on-state-transition")]
    public async Task AWorkflowsWrite_IsEncrypted(string table, string trigger)
    {
        await StartAsync(Workflow(table, trigger, Body));

        await CloseAsync(table);

        (await ScalarAsync("SELECT COUNT(*) FROM notes")).Should().Be(1L, "the workflow ran");
        var stored = (string)(await ScalarAsync("SELECT body FROM notes"))!;
        stored.Should().NotContain(Body);
        var keys = _host!.Services.GetRequiredService<EnvelopeKeyManager>();
        var aad = CryptoAad.Build("main", "notes", "body");
        FieldCipher.Decrypt(await keys.GetDataKeyAsync(KeyRef), stored, aad).Should().Be(Body);
        (await ScalarAsync("SELECT body_bidx FROM notes")).Should().Be(
            BlindIndexComputer.Compute(await keys.GetBlindIndexKeyAsync(KeyRef, aad), Body));
    }

    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task AWorkflowsWrite_IsValidated(string table)
    {
        await StartAsync(Workflow(table, "on-mutation", "abc"));

        await CloseAsync(table);

        (await ScalarAsync("SELECT COUNT(*) FROM notes")).Should().Be(0L, "the value is shorter than the column's min-length");
    }

    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task TheAuditRowOfATransition_IsEncrypted(string table)
    {
        await StartAsync(null, $"main.audit_log.summary {{ encrypt: aes-256-gcm; key-ref: {KeyRef} }}");

        await CloseAsync(table);

        var stored = (string)(await ScalarAsync("SELECT summary FROM audit_log"))!;
        FieldCipher.Decrypt(await _host!.Services.GetRequiredService<EnvelopeKeyManager>().GetDataKeyAsync(KeyRef),
            stored, CryptoAad.Build("main", "audit_log", "summary")).Should().Be("ticket.closed");
    }

    /// <summary>A follow-up write to a second table with approval waits for an approval of its own.</summary>
    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task TheAuditRowOfATransition_WaitsForItsOwnApproval(string table)
    {
        await StartAsync(null, "main.audit_log { approval: enabled; approver-role: manager }");

        await CloseAsync(table);

        (await ScalarAsync("SELECT COUNT(*) FROM audit_log")).Should().Be(0L);
        (await ScalarAsync("SELECT state || ':' || requester FROM pending_changes WHERE \"table\" = 'main.audit_log'"))
            .Should().Be("pending:dana");
    }

    /// <summary>A workflow's steps share one transaction, which cannot hold a queued write.</summary>
    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task AWorkflowsWriteToATableWithApproval_IsRefused(string table)
    {
        await StartAsync(Workflow(table, "on-mutation", Body), "main.notes { approval: enabled; approver-role: manager }");

        await CloseAsync(table);

        (await ScalarAsync("SELECT COUNT(*) FROM notes")).Should().Be(0L);
        (await ScalarAsync("SELECT COUNT(*) FROM pending_changes WHERE \"table\" = 'main.notes'")).Should().Be(0L);
    }

    /// <summary>
    /// The queue keeps which columns the server stamped on the change, and whether it holds the version
    /// its requester read. Both speak of that change's row, not of a row a workflow writes afterwards.
    /// </summary>
    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task AWorkflowsWriteToAClosedColumn_IsRefused(string table)
    {
        await StartAsync(
            WorkflowOf(table, "on-mutation", """{ "table": "totals", "values": { "id": 1, "updated_by": "someone" } }"""),
            $"main.{table} {{ policy-actions: read, create, update, delete }}",
            $"main.{table}.updated_by {{ populate: updated-by }}",
            "main.totals { policy-actions: read, create, update; policy-write-deny: updated_by; policy-write-deny-roles: member }");

        await CloseAsync(table);

        (await ScalarAsync($"SELECT updated_by FROM {table}")).Should().Be("dana", "the server stamps the column here");
        (await ScalarAsync("SELECT updated_by FROM totals")).Should().Be(DBNull.Value);
    }

    [Theory]
    [InlineData("tickets")]
    [InlineData("ungated")]
    public async Task AWorkflowsVersionedWrite_IsMade(string table)
    {
        await StartAsync(
            WorkflowOf(table, "on-mutation", """{ "table": "totals", "values": { "id": 1, "name": "second", "version": 1 } }"""),
            "main.totals { concurrency-token: version }");

        await CloseAsync(table);

        (await ScalarAsync("SELECT name || ':' || version FROM totals")).Should().Be("second:2");
    }

    private static WorkflowDefinition Workflow(string table, string trigger, string body)
        => WorkflowOf(table, trigger, $$"""{ "table": "notes", "action": "insert", "values": { "body": "{{body}}" } }""");

    private static WorkflowDefinition WorkflowOf(string table, string trigger, string step)
    {
        var condition = trigger == "on-mutation"
            ? $$"""{ "table": "{{table}}", "action": "update" }"""
            : $$"""{ "table": "{{table}}", "from": "open", "to": "closed" }""";
        return new WorkflowDefinition
        {
            Name = "note",
            Trigger = new WorkflowTrigger { Type = trigger, Payload = JsonSerializer.Deserialize<JsonElement>(condition) },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "write", Type = "mutation",
                    Payload = JsonSerializer.Deserialize<JsonElement>(step),
                },
            },
        };
    }

    /// <summary>Closes row 1 as dana; on <c>tickets</c> the change is queued, and priya approves it.</summary>
    private async Task CloseAsync(string table)
    {
        var (error, code) = await PostAsync($"mutation {{ {table}(update: {{ id: 1, status: \"closed\" }}) }}", "dana", "member");
        if (table == "tickets")
        {
            code.Should().Be("PENDING_APPROVAL", error);
            (error, _) = await PostAsync("mutation { approve(pendingChangeId: \"1\") }", "priya", "manager");
            (await ScalarAsync("SELECT state || ':' || approver FROM pending_changes WHERE id = 1")).Should().Be("approved:priya");
        }
        error.Should().BeNull();
        (await ScalarAsync($"SELECT status FROM {table}")).Should().Be("closed");
    }

    private async Task StartAsync(WorkflowDefinition? workflow, params string[] extraMetadata)
    {
        const string machine = "state-column: status; initial-state: open; states: open,closed; transitions: open->closed[member]@ticket.closed";
        var metadata = extraMetadata.Concat(new[]
        {
            ":root { user-audit-key: user_id }",
            $"main.tickets {{ approval: enabled; approver-role: manager; {machine} }}",
            $"main.ungated {{ {machine} }}",
            $"main.notes.body {{ encrypt: aes-256-gcm; key-ref: {KeyRef}; blind-index: body_bidx; min-length: 5 }}",
        }).ToArray();
        var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < metadata.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IRootKeyProvider>(new ConfigRootKeyProvider(
                    Enumerable.Range(1, FieldCipher.KeySize).Select(value => (byte)value).ToArray()));
                services.AddSingleton<IDataEncryptionKeyStore, InMemoryDataEncryptionKeyStore>();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite"));
                if (workflow is not null)
                    services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(
                        new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow });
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
    }

    private async Task<(string? Error, string? Code)> PostAsync(string query, string user, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query }) };
        request.Headers.Add("X-Test-User", user);
        request.Headers.Add("X-Test-Role", role);
        using var response = await _host!.GetTestClient().SendAsync(request);
        using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!reply.RootElement.TryGetProperty("errors", out var errors))
            return (null, null);
        return (errors[0].GetProperty("message").GetString(),
            errors[0].TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("code", out var code)
                ? code.GetString() : null);
    }

    private async Task ExecAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
