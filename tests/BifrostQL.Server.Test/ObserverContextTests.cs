using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.StateAudit;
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
/// The user context a host's observer gets once a write has committed speaks of the caller, also when
/// the engine made the write: what the engine says about its own write holds for that write only.
/// Runs under the production registration.
/// </summary>
public sealed class ObserverContextTests : IAsyncLifetime
{
    private static readonly string[] EngineKeys =
    {
        PolicyIdentity.EngineContextKey,
        EncryptOnWriteMutationTransformer.ReEncryptionGuardKey,
        HistoryErasure.ContextKey,
    };

    private static readonly string[] Roles = { "member" };

    private readonly FollowUpObserver _observer = new();
    private string _dbPath = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"observer-context-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            "CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL);" +
            "INSERT INTO tickets (id, status) VALUES (1, 'open');" +
            "CREATE TABLE audit_log (audit_id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NULL, " +
            "actor_user_id TEXT NULL, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, " +
            "summary TEXT NULL, created_at TEXT NOT NULL);" +
            "CREATE TABLE entries (id INTEGER PRIMARY KEY, body TEXT NOT NULL);", connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        await Task.CompletedTask;
    }

    /// <summary>Everything else in the context stays, the reason given for a transition included.</summary>
    [Theory]
    [InlineData("mutation", false)]
    [InlineData("mutation", true)]
    [InlineData("transition", false)]
    [InlineData("transition", true)]
    public async Task AnObserver_GetsTheContextOfTheCaller(string kind, bool batch)
    {
        await StartAsync("read, create");
        _observer.Follow(kind, "tickets");
        var context = WriteContext(engineWrites: true);

        await CloseTicketAsync(context, batch);

        var seen = _observer.Contexts.Should().ContainSingle().Subject;
        seen.Keys.Should().NotContain(EngineKeys);
        seen.Should().Contain(WriteContext(engineWrites: false));
        context.Keys.Should().Contain(EngineKeys, "the write's own context is not changed");
    }

    /// <summary>The control is the same observer after the same write by the caller.</summary>
    [Theory]
    [InlineData("mutation", true, "read, create", 1L)]
    [InlineData("mutation", false, "read, create", 1L)]
    [InlineData("mutation", true, "read", 0L)]
    [InlineData("mutation", false, "read", 0L)]
    [InlineData("transition", true, "read, create", 1L)]
    [InlineData("transition", false, "read, create", 1L)]
    [InlineData("transition", true, "read", 0L)]
    [InlineData("transition", false, "read", 0L)]
    public async Task AnObserversOwnWrite_HasTheCallersRights(string kind, bool engineWrites, string actions, long written)
    {
        await StartAsync(actions);
        _observer.Follow(kind, "tickets");

        await CloseTicketAsync(WriteContext(engineWrites), batch: false);

        _observer.Contexts.Should().ContainSingle();
        (await ScalarAsync("SELECT COUNT(*) FROM entries")).Should().Be(written);
    }

    /// <summary>A transition's <c>audit_log</c> row is a write the engine makes in every host.</summary>
    [Theory]
    [InlineData("read, create", 1L)]
    [InlineData("read", 0L)]
    public async Task AnObserverOfTheAuditRow_HasTheCallersRights(string actions, long written)
    {
        await StartAsync(actions);
        _observer.Follow("mutation", "audit_log");

        using var response = await _host!.GetTestClient().PostAsJsonAsync("/graphql",
            new { query = "mutation { tickets(update: { id: 1, status: \"closed\" }) }" });
        (await response.Content.ReadAsStringAsync()).Should().NotContain("\"errors\"");

        (await ScalarAsync("SELECT COUNT(*) FROM audit_log")).Should().Be(1L);
        _observer.Contexts.Should().ContainSingle();
        (await ScalarAsync("SELECT COUNT(*) FROM entries")).Should().Be(written);
    }

    private static Dictionary<string, object?> WriteContext(bool engineWrites)
    {
        var context = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["user_id"] = "dana",
            ["roles"] = Roles,
            [TransitionReason.UserContextKey] = "customer called",
        };
        if (engineWrites)
        {
            context[PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker;
            context[EncryptOnWriteMutationTransformer.ReEncryptionGuardKey] =
                new EncryptOnWriteMutationTransformer.ReEncryptionGuard(new Dictionary<string, string>());
            context[HistoryErasure.ContextKey] = HistoryErasure.Marker;
        }
        return context;
    }

    private async Task CloseTicketAsync(IDictionary<string, object?> context, bool batch)
    {
        var executor = _host!.Services.GetRequiredService<IMutationIntentExecutor>();
        var data = new Dictionary<string, object?> { ["id"] = 1L, ["status"] = "closed" };
        if (batch)
            await executor.ExecuteBatchAsync(new MutationBatchIntent
            {
                Table = "main.tickets",
                Actions = new[] { new MutationBatchAction(MutationIntentAction.Update, data) },
                UserContext = context,
            });
        else
            await executor.ExecuteAsync(new MutationIntent
            {
                Table = "main.tickets",
                Action = MutationIntentAction.Update,
                Data = data,
                UserContext = context,
            });
        (await ScalarAsync("SELECT status FROM tickets")).Should().Be("closed");
    }

    private async Task StartAsync(string entryActions)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { user-audit-key: user_id }",
            ["Bifrost:Metadata:1"] = "main.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed[member]@ticket.closed }",
            ["Bifrost:Metadata:2"] = $"main.entries {{ policy-actions: {entryActions} }}",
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
                services.AddSingleton<IMutationObserver>(_observer);
                // A host adds its own transition observer by registering the set again.
                services.AddSingleton(sp => new StateTransitionObservers(new IStateTransitionObserver[]
                {
                    new StateTransitionAuditObserver(sp.GetRequiredService<IBifrostWorkflowExecutor>()), _observer,
                }));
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
        _observer.Executor = _host.Services.GetRequiredService<IMutationIntentExecutor>();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>
    /// A host's observer of one kind of event on one table: keeps the context it got and writes an
    /// entry with it. A refused entry throws here, which the engine logs.
    /// </summary>
    private sealed class FollowUpObserver : IMutationObserver, IStateTransitionObserver
    {
        private string? _kind;
        private string? _table;

        public IMutationIntentExecutor Executor { get; set; } = null!;

        public List<IDictionary<string, object?>> Contexts { get; } = new();

        public void Follow(string kind, string table) => (_kind, _table) = (kind, table);

        public ValueTask OnMutationAsync(MutationObserverContext context)
            => FollowUpAsync("mutation", context.Table, context.UserContext);

        public ValueTask OnTransitionAsync(StateTransitionInfo transition, IDictionary<string, object?> userContext)
            => FollowUpAsync("transition", transition.Table, userContext);

        private async ValueTask FollowUpAsync(string kind, IDbTable table, IDictionary<string, object?> userContext)
        {
            if (kind != _kind || table.DbName != _table)
                return;
            Contexts.Add(userContext);
            await Executor.ExecuteAsync(new MutationIntent
            {
                Table = "main.entries",
                Action = MutationIntentAction.Insert,
                Data = new Dictionary<string, object?> { ["body"] = "follow-up" },
                UserContext = userContext,
            });
        }
    }
}
