using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Connectors;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// The modules that open connections of their own, when the pool hands them one whose session the
/// server has ended. Each fact runs its operation once for every connection the operation draws,
/// with that one dead, so a call site that opens its connection without proving it fails here.
/// </summary>
public sealed class DeadConnectionModuleTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 0, 0, 0, TimeSpan.Zero);

    private readonly string _connectionString = $"Data Source=dead_modules_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await ExecAsync("""
            CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NULL, version INTEGER NULL DEFAULT 1);
            CREATE TABLE parts (id INTEGER PRIMARY KEY, widget_id INTEGER NULL REFERENCES widgets(id));
            CREATE TABLE __history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, tenant_id INTEGER NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);
            CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);
            CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL);
            CREATE TABLE __outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0, change_set_id INTEGER NULL, state TEXT NULL);
            CREATE TABLE gated (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, "table" TEXT NOT NULL, op TEXT NOT NULL, intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, "state" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);
            CREATE TABLE connections (id INTEGER PRIMARY KEY, access_token TEXT NULL, refresh_token TEXT NULL);
            """);
        _model = await new DbModelLoader(new SqliteDbConnFactory(_connectionString), new MetadataLoader(new[]
        {
            "main.widgets { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled; hold-events: until-approved; approval: enabled; approver-role: manager }",
            "main.gated { approval: enabled; approver-role: manager }",
            ":root { history-table: main.__history; outbox-table: main.__outbox }",
        })).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public Task Undoing_a_change_set() => WithEachConnectionDeadAsync(minimumDraws: 7, async (factory, id) =>
    {
        // The inverse of an insert: the engine also looks for rows that reference the new one.
        await SeedChangeSetAsync(id, "held");

        var result = await new DeferredUndoEngine(_model, factory, Mutations(), () => Now)
            .UndoAsync(id, new Dictionary<string, object?>());

        result.Should().Be(new DeferredUndoResult(id, 1, 0, false));
        await ShouldBeUndoneAsync(id);
    });

    [Fact]
    public Task Resuming_an_interrupted_undo() => WithEachConnectionDeadAsync(minimumDraws: 7, async (factory, id) =>
    {
        // The inverse had committed when the first runner stopped.
        await SeedChangeSetAsync(id, "undoing");
        await ExecAsync($"DELETE FROM widgets WHERE id = {id}");

        var result = await new DeferredUndoEngine(_model, factory, Mutations(), () => Now)
            .UndoAsync(id, new Dictionary<string, object?>());

        result.Should().Be(new DeferredUndoResult(id, 1, 0, false));
        await ShouldBeUndoneAsync(id);
    });

    [Fact]
    public Task Approving_a_held_change_set() => WithEachConnectionDeadAsync(minimumDraws: 3, async (factory, id) =>
    {
        await SeedChangeSetAsync(id, "held");

        (await Queue(factory).ApproveAsync(id, Manager)).Should().BeTrue();

        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {id}")).Should().Be("released");
        (await ScalarAsync($"SELECT state FROM __outbox WHERE id = {id}")).Should().Be(DeferredOutboxColumns.Pending);
    });

    [Fact]
    public Task Listing_the_review_queue() => WithEachConnectionDeadAsync(minimumDraws: 1, async (factory, id) =>
    {
        await SeedChangeSetAsync(id, "held");

        (await Queue(factory).ListAsync(Manager)).Should().Contain(item => item.ChangeSetId == id);
    });

    [Fact]
    public Task Releasing_expired_change_sets() => WithEachConnectionDeadAsync(minimumDraws: 1, async (factory, id) =>
    {
        await SeedChangeSetAsync(id, "held");
        await ExecAsync($"UPDATE change_sets SET undo_window_expires_at = '2020-01-01T00:00:00Z', tables = '[\"main.gated\"]' WHERE id = {id}");

        (await new DeferredOutboxReleaseEngine(_model, factory).ReleaseOnceAsync(Now)).Should().Be(1);

        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {id}")).Should().Be("released");
    });

    [Fact]
    public Task Rejecting_a_pending_change() => WithEachConnectionDeadAsync(minimumDraws: 2, async (factory, id) =>
    {
        await ExecAsync($$"""
            INSERT INTO pending_changes (id, "table", op, intended_payload, requester, requester_context, "state")
            VALUES ({{id}}, 'main.gated', 'insert', '{"name":"n"}', 'alice', '{"user_id":"alice"}', 'pending')
            """);

        await new ApprovalDecisionService(_model, factory, Substitute.For<IMutationIntentExecutor>()).RejectAsync(id, "no",
            new Dictionary<string, object?> { ["user_id"] = "bob", ["roles"] = new[] { "manager" } });

        (await ScalarAsync($"SELECT \"state\" FROM pending_changes WHERE id = {id}")).Should().Be("rejected");
    });

    [Fact]
    public Task Refreshing_a_connections_tokens() => WithEachConnectionDeadAsync(minimumDraws: 3, async (factory, id) =>
    {
        await ExecAsync($"INSERT INTO connections VALUES ({id}, 'old', 'r-1')");
        var store = ConnectionStore.For(_model, factory, "main.connections", null);
        var key = id.ToString(CultureInfo.InvariantCulture);

        var from = (await store.ReadAsync(key, default))!;
        (await store.WriteTokensAsync(key, from, "new", "r-2", null, default)).Should().BeTrue();

        (await store.ReadAsync(key, default))!.AccessToken.Should().Be("new");
    });

    /// <summary>
    /// Runs <paramref name="operation"/> (with a row id of its own) until every connection it draws
    /// has been the dead one. <paramref name="minimumDraws"/> keeps a fact from passing on an
    /// operation that stopped opening connections.
    /// </summary>
    private async Task WithEachConnectionDeadAsync(int minimumDraws, Func<IDbConnFactory, long, Task> operation)
    {
        for (var dead = 1; ; dead++)
        {
            var factory = new FactoryWithADeadConnection(_connectionString, dead);
            await operation(factory, dead);
            if (factory.Drawn < dead)
            {
                (dead - 1).Should().BeGreaterThanOrEqualTo(minimumDraws);
                return;
            }
            factory.ClearedPools.Should().Be(1, "connection {0} was dead", dead);
        }
    }

    private static readonly AppIdentity Manager = new("bob", "test", roles: ["manager"]);

    private DeferredReviewQueue Queue(IDbConnFactory factory) => new(_model, factory, Mutations(), new PolicyEvaluator(), () => Now);

    // The write path has its own proof (WriteOnADeadPooledConnectionTests), so it gets live connections.
    private IMutationIntentExecutor Mutations()
    {
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["connFactory"] = new SqliteDbConnFactory(_connectionString),
        })));
        return new MutationIntentExecutor(cache, new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new ConcurrencyMutationTransformer() },
        });
    }

    /// <summary>A widget, and the change set and held event of the insert that made it.</summary>
    private Task SeedChangeSetAsync(long id, string state) => ExecAsync($$"""
        INSERT INTO widgets (id, name, version) VALUES ({{id}}, 'new', 1);
        INSERT INTO change_sets (id, state, undo_window_expires_at, requester, tables, created_at)
          VALUES ({{id}}, '{{state}}', '2099-01-01T00:00:00Z', 'alice', '["main.widgets"]', '2026-07-20T00:00:00Z');
        INSERT INTO change_set_deltas (id, change_set_id, "table", pk, op, inverse_op, after_image, created_at)
          VALUES ({{id}}, {{id}}, 'main.widgets', '{"id":{{id}}}', 'insert', 'delete', '{"id":{{id}},"name":"new","version":1}', '2026-07-20T00:00:00Z');
        INSERT INTO __outbox (id, aggregate, op, payload, created_at, change_set_id, state)
          VALUES ({{id}}, 'main.widgets', 'insert', '{}', '2026-07-20', {{id}}, 'pending_hold');
        """);

    private async Task ShouldBeUndoneAsync(long id)
    {
        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {id}")).Should().Be("undone");
        (await ScalarAsync($"SELECT state FROM __outbox WHERE id = {id}")).Should().Be(DeferredOutboxColumns.Suppressed);
        (await ScalarAsync($"SELECT COUNT(*) FROM widgets WHERE id = {id}")).Should().Be("0");
    }

    private async Task ExecAsync(string sql)
    {
        await using var command = new SqliteCommand(sql, _keepAlive);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var command = new SqliteCommand(sql, _keepAlive);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>A pool of live connections, but for the one drawn as number <paramref name="dead"/>.</summary>
    private sealed class FactoryWithADeadConnection(string connectionString, int dead) : IDbConnFactory
    {
        private readonly SqliteDbConnFactory _live = new(connectionString);

        public int Drawn { get; private set; }
        public int ClearedPools { get; private set; }

        public DbConnection GetConnection() => ++Drawn == dead ? new DeadConnection(connectionString) : _live.GetConnection();
        public void ClearPool(DbConnection connection) => ClearedPools++;
        public ISqlDialect Dialect => _live.Dialect;
        public ISchemaReader SchemaReader => _live.SchemaReader;
        public ITypeMapper TypeMapper => _live.TypeMapper;
    }

    /// <summary>Opens like any other, and proves closed on its first use.</summary>
    private sealed class DeadConnection(string connectionString) : SqliteConnection(connectionString)
    {
        protected override DbCommand CreateDbCommand()
        {
            var command = base.CreateDbCommand();
            Close();
            return command;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            Close();
            return base.BeginDbTransaction(isolationLevel);
        }
    }
}
