using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Workflows;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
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
/// The engine writes some rows itself: a transition's audit row, a re-encrypted value, a retention
/// purge. What it says about such a write holds for that write only, so a workflow the write starts
/// does what it does after the same write by a caller. Runs under the production registration.
/// </summary>
public sealed class WorkflowAfterEngineWriteTests : IAsyncLifetime
{
    private const string KeyRef = "config:notes";
    private const string Body = "call the customer back";

    private readonly ErasureRecorder _recorder = new();
    private string _dbPath = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"engine-follow-up-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL);" +
            "INSERT INTO tickets (id, status) VALUES (1, 'open');" +
            "CREATE TABLE audit_log (audit_id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NULL, " +
            "actor_user_id TEXT NULL, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, " +
            "summary TEXT NULL, created_at TEXT NOT NULL);" +
            "CREATE TABLE entries (id INTEGER PRIMARY KEY, body TEXT NOT NULL);" +
            "CREATE TABLE letters (id INTEGER PRIMARY KEY, body TEXT NOT NULL);" +
            "CREATE TABLE cards (id INTEGER PRIMARY KEY, number TEXT NOT NULL);" +
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL);" +
            "INSERT INTO notes (id, body) VALUES (1, 'old');" +
            "CREATE TABLE sessions (id INTEGER PRIMARY KEY, last_seen DATETIME NOT NULL);" +
            "INSERT INTO sessions (id, last_seen) VALUES (1, '2020-01-01 00:00:00');");
    }

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        await Task.CompletedTask;
    }

    /// <summary>
    /// The engine writes a transition's audit row with its own rights. A workflow on inserts into
    /// <c>audit_log</c> has the caller's: the control is the same workflow after the caller's own insert.
    /// </summary>
    [Theory]
    [InlineData(true, "read, create", 1L)]
    [InlineData(false, "read, create", 1L)]
    [InlineData(true, "read", 0L)]
    [InlineData(false, "read", 0L)]
    [InlineData(true, "read, create[manager]", 0L)]
    [InlineData(false, "read, create[manager]", 0L)]
    public async Task AWorkflowOnTheAuditRow_HasTheCallersRights(bool engineWrites, string actions, long written)
    {
        await StartAsync(
            Workflow("audit_log", "insert", $$"""{ "table": "entries", "action": "insert", "values": { "body": "{{Body}}" } }"""),
            $"main.entries {{ policy-actions: {actions} }}",
            // The caller's own insert needs the table opened; the engine's does not.
            engineWrites ? "main.entries { label: id }" : "main.audit_log { policy-actions: create }");

        await PostAsync(engineWrites
            ? "mutation { tickets(update: { id: 1, status: \"closed\" }) }"
            : "mutation { audit_log(insert: { action: \"a\", entity_type: \"t\", entity_id: \"1\", created_at: \"2026-01-01\" }) }");

        (await ScalarAsync("SELECT COUNT(*) FROM audit_log")).Should().Be(1L);
        (await ScalarAsync("SELECT COUNT(*) FROM entries")).Should().Be(written);
    }

    /// <summary>
    /// A re-encryption finds its row by the value it read. A workflow it starts writes another row,
    /// in a table whose encrypted column has the same name (<c>letters</c>) or another one (<c>cards</c>).
    /// </summary>
    [Theory]
    [InlineData(true, "letters", "body")]
    [InlineData(false, "letters", "body")]
    [InlineData(true, "cards", "number")]
    [InlineData(false, "cards", "number")]
    public async Task AWorkflowOnAReEncryptedRow_WritesAnEncryptedColumn(bool engineWrites, string table, string column)
    {
        await StartAsync(Workflow(table, "update", $$"""{ "table": "notes", "values": { "id": 1, "body": "{{Body}}" } }"""));

        await UpdateAsync(engineWrites, table, column);

        var stored = (string)(await ScalarAsync("SELECT body FROM notes"))!;
        stored.Should().NotBe("old", "the workflow wrote the row").And.NotContain(Body);
        FieldCipher.Decrypt(await Keys.GetDataKeyAsync(KeyRef, FieldCipher.PeekKeyVersion(stored)!.Value), stored,
            CryptoAad.Build("main", "notes", "body")).Should().Be(Body);
    }

    /// <summary>The column's <c>min-length</c> is 5.</summary>
    [Theory]
    [InlineData(true, Body, 2L)]
    [InlineData(false, Body, 2L)]
    [InlineData(true, "abc", 1L)]
    [InlineData(false, "abc", 1L)]
    public async Task AWorkflowOnAReEncryptedRow_IsValidated(bool engineWrites, string body, long notes)
    {
        await StartAsync(Workflow("letters", "update", $$"""{ "table": "notes", "action": "insert", "values": { "body": "{{body}}" } }"""));

        await UpdateAsync(engineWrites, "letters", "body");

        (await ScalarAsync("SELECT COUNT(*) FROM notes")).Should().Be(notes);
    }

    /// <summary>A purge erases its own row's trail; a workflow it starts erases nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkflowOnAPurgedRow_IsNoErasure(bool engineWrites)
    {
        await StartAsync(
            Workflow("sessions", "delete", $$"""{ "table": "entries", "action": "insert", "values": { "body": "{{Body}}" } }"""),
            engineWrites ? "main.sessions { ttl: 1d after last_seen }" : "main.sessions { label: id }");

        if (engineWrites)
            await Services.GetRequiredService<RetentionPurgeEngine>().PurgeEndpointsOnceAsync(CancellationToken.None);
        else
            await PostAsync("mutation { sessions(delete: { id: 1 }) }");

        // The host's own purge loop may have taken the row first.
        for (var i = 0; i < 100 && !_recorder.Erasures.ContainsKey("entries"); i++)
            await Task.Delay(50);
        _recorder.Erasures["sessions"].Should().Be(engineWrites);
        _recorder.Erasures["entries"].Should().BeFalse();
    }

    private IServiceProvider Services => _host!.Services;

    private EnvelopeKeyManager Keys => Services.GetRequiredService<EnvelopeKeyManager>();

    /// <summary>Rotates the key, then rewrites row 1: the sweep re-encrypts it, or dana saves the same value.</summary>
    private async Task UpdateAsync(bool engineWrites, string table, string column)
    {
        // The insert starts no workflow: its trigger is the update.
        await PostAsync($"mutation {{ {table}(insert: {{ {column}: \"a value\" }}) }}");
        await Keys.RotateAsync(KeyRef);
        if (!engineWrites)
        {
            await PostAsync($"mutation {{ {table}(update: {{ id: 1, {column}: \"a value\" }}) }}");
            return;
        }

        var model = (IDbModel)(await Services.GetRequiredService<PathCache<Inputs>>().GetValueAsync("/graphql"))["model"]!;
        var row = new Dictionary<string, object?> { ["id"] = 1L, [column] = await ScalarAsync($"SELECT {column} FROM {table}") };
        var result = await new CryptoReEncryptionSweep(Services.GetRequiredService<IMutationIntentExecutor>(), Keys).ReEncryptRowsAsync(
            model.GetTableFromDbName("main", table), new[] { row },
            new Dictionary<string, object?> { ["user_id"] = "dana", ["roles"] = new[] { "member" } });
        result.RowsAffected.Should().Be(1);
    }

    private static WorkflowDefinition Workflow(string table, string action, string step) => new()
    {
        Name = "follow-up",
        Trigger = new WorkflowTrigger
        {
            Type = "on-mutation",
            Payload = JsonSerializer.Deserialize<JsonElement>($$"""{ "table": "{{table}}", "action": "{{action}}" }"""),
        },
        Steps = new[] { new WorkflowStep { Name = "write", Type = "mutation", Payload = JsonSerializer.Deserialize<JsonElement>(step) } },
    };

    private async Task StartAsync(WorkflowDefinition workflow, params string[] extraMetadata)
    {
        var metadata = extraMetadata.Concat(new[]
        {
            ":root { user-audit-key: user_id; policy-admin-role: manager }",
            "main.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed[member]@ticket.closed }",
            $"main.letters.body {{ encrypt: aes-256-gcm; key-ref: {KeyRef} }}",
            $"main.cards.number {{ encrypt: aes-256-gcm; key-ref: {KeyRef} }}",
            $"main.notes.body {{ encrypt: aes-256-gcm; key-ref: {KeyRef}; min-length: 5 }}",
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
                services.AddSingleton<IBeforeCommitMutationHook>(_recorder);
                services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(
                    new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow });
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "dana"), new Claim(ClaimTypes.Role, "member"),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
    }

    private async Task PostAsync(string query)
    {
        using var response = await _host!.GetTestClient().PostAsJsonAsync("/graphql", new { query });
        (await response.Content.ReadAsStringAsync()).Should().NotContain("\"errors\"");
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

    /// <summary>Notes, per table, whether the write that reached the hook counts as an erasure purge.</summary>
    private sealed class ErasureRecorder : IBeforeCommitMutationHook
    {
        public ConcurrentDictionary<string, bool> Erasures { get; } = new();

        public ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            Erasures[context.Table.DbName] = HistoryErasure.IsErasurePurge(context.UserContext);
            return new(Array.Empty<string>());
        }
    }
}
