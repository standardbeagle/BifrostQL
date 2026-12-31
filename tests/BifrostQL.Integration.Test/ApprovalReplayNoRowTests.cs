using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Approving a queued change whose replay writes no row, on each engine: the approval is refused and
/// rolled back, so the queue never says <c>approved</c> for a change that did not happen. An update
/// that sets what the row already holds did happen, however the connection counts it.
/// </summary>
public abstract class ApprovalReplayNoRowTestBase : IAsyncLifetime
{
    private const string WroteNoRow =
        "The change wrote no row, so it was not applied and is still pending. Its row may be gone, changed since " +
        "the request, or out of the requester's reach. Reject the change, or approve it again once the row can be written.";

    private static readonly string[] Tables = { "plain", "soft", "scoped", "versioned", "ungated" };

    private ServiceProvider? _services;
    private IDbConnFactory _connections = null!;
    private IMutationIntentExecutor _mutations = null!;
    private ApprovalDecisionService _approvals = null!;

    protected abstract bool Available { get; }
    protected abstract string Schema { get; }

    /// <summary>The <c>pending_changes</c> store in the engine's types.</summary>
    protected abstract string QueueDdl { get; }
    protected abstract Task<IDbConnFactory> CreateDatabaseAsync();
    protected abstract Task DropDatabaseAsync();

    public async ValueTask InitializeAsync()
    {
        if (!Available)
            return;
        _connections = await CreateDatabaseAsync();
        await ExecAsync(QueueDdl);
        foreach (var table in Tables)
        {
            await ExecAsync($"CREATE TABLE {table} (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL, tenant_id INT NOT NULL DEFAULT 1, " +
                "owner_id VARCHAR(20) NOT NULL DEFAULT 'dana', deleted_at VARCHAR(40) NULL, version INT NOT NULL DEFAULT 1)");
            await ExecAsync($"INSERT INTO {table} (id, name) VALUES (1, 'one'), (2, 'two')");
        }
        await ExecAsync("CREATE TABLE keyless (name VARCHAR(50) NOT NULL)");
        await ExecAsync("INSERT INTO keyless (name) VALUES ('one')");

        const string gate = "approval: enabled; approver-role: manager; self-approve: false";
        var model = await new DbModelLoader(_connections, new MetadataLoader(new[]
        {
            $"{Schema}.plain {{ {gate} }}",
            $"{Schema}.keyless {{ {gate} }}",
            $"{Schema}.soft {{ {gate}; soft-delete: deleted_at; tenant-filter: tenant_id }}",
            $"{Schema}.scoped {{ {gate}; policy-actions: read,create,update,delete; policy-row-scope: owner_id = {{user_id}} }}",
            $"{Schema}.versioned {{ {gate}; concurrency-token: version }}",
        })).LoadAsync();

        var services = new ServiceCollection();
        services.AddSingleton<IBeforeCommitMutationHook, ApprovalInterceptMutationHook>();
        services.AddSingleton(sp => new BeforeCommitMutationHooks(sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        _services = services.BuildServiceProvider();
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model, ["connFactory"] = _connections,
        })));
        _mutations = new MutationIntentExecutor(endpoints, new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new PolicyMutationTransformer(), new SoftDeleteMutationTransformer(), new TenantMutationTransformer(),
                new ConcurrencyMutationTransformer(),
            },
        }, _services);
        _approvals = new ApprovalDecisionService(model, _connections, _mutations);
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is null)
            return;
        await _services.DisposeAsync();
        await DropDatabaseAsync();
    }

    [Theory]
    [InlineData("plain", MutationIntentAction.Update)]
    [InlineData("soft", MutationIntentAction.Update)]
    [InlineData("scoped", MutationIntentAction.Update)]
    [InlineData("versioned", MutationIntentAction.Update)]
    [InlineData("plain", MutationIntentAction.Delete)]
    [InlineData("soft", MutationIntentAction.Delete)]
    [InlineData("scoped", MutationIntentAction.Delete)]
    [InlineData("versioned", MutationIntentAction.Delete)]
    public async Task ARowGoneSinceTheRequest_LeavesTheChangePending(string table, MutationIntentAction action)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(table, action);
        await ExecAsync($"DELETE FROM {table} WHERE id = 2");

        await ApproveWritesNoRowAsync(change);

        await _approvals.RejectAsync(change, "the row is gone", User("priya", "manager"));
        (await StateAsync(change)).Should().Be("rejected");
    }

    /// <summary>The answer is the one for a missing row, so it does not tell that this one exists.</summary>
    [Theory]
    [InlineData("soft", "tenant_id = 2", MutationIntentAction.Update)]
    [InlineData("soft", "tenant_id = 2", MutationIntentAction.Delete)]
    [InlineData("soft", "deleted_at = '2026-01-01'", MutationIntentAction.Update)]
    [InlineData("soft", "deleted_at = '2026-01-01'", MutationIntentAction.Delete)]
    [InlineData("scoped", "owner_id = 'someone'", MutationIntentAction.Update)]
    [InlineData("scoped", "owner_id = 'someone'", MutationIntentAction.Delete)]
    public async Task ARowOutOfTheRequestersReach_AnswersAsAMissingOne(string table, string moved, MutationIntentAction action)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(table, action);
        await ExecAsync($"UPDATE {table} SET {moved} WHERE id = 2");

        await ApproveWritesNoRowAsync(change);

        (await CountAsync(table, $"id = 2 AND name = 'two' AND {moved}")).Should().Be(1, "the row is untouched");
    }

    [Fact]
    public async Task ARefusedChange_IsApprovedOnceItsRowIsBack()
    {
        SkipUnlessAvailable();
        var change = await QueueAsync("plain", MutationIntentAction.Update);
        await ExecAsync("DELETE FROM plain WHERE id = 2");
        await ApproveWritesNoRowAsync(change);
        await ExecAsync("INSERT INTO plain (id, name) VALUES (2, 'two')");

        await ApproveAsync(change);

        (await StateAsync(change)).Should().Be("approved");
        (await CountAsync("plain", "id = 2 AND name = 'renamed'")).Should().Be(1);
    }

    [Fact]
    public async Task OneRowOfAQueuedBatch_IsRefusedByItself()
    {
        SkipUnlessAvailable();
        Func<Task> batch = () => _mutations.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "plain", UserContext = User("dana", "member"),
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["name"] = "renamed" }),
                new MutationBatchAction(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = 2 }),
            },
        });
        await batch.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        await ExecAsync("DELETE FROM plain WHERE id = 2");

        await ApproveWritesNoRowAsync(2);
        await ApproveAsync(1);

        (await CountAsync("plain", "id = 1 AND name = 'renamed'")).Should().Be(1);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("soft")]
    [InlineData("scoped")]
    public async Task AnUpdateToTheValuesTheRowHolds_IsApproved(string table)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(table, MutationIntentAction.Update, name: "two");

        await ApproveAsync(change);

        (await StateAsync(change)).Should().Be("approved");
    }

    /// <summary>
    /// A keyless table's queued delete names no row to replay on, so the pipeline answers before any
    /// write and before the stamp. That used to answer the approver as done, with the change still pending.
    /// </summary>
    [Fact]
    public async Task ADeleteQueuedOnATableWithoutAKey_IsNotAnsweredAsDone()
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(new MutationIntent
        {
            Table = "keyless", Action = MutationIntentAction.Delete, UserContext = User("dana", "member"),
            Data = new Dictionary<string, object?> { ["name"] = "one" },
        });

        await ApproveWritesNoRowAsync(change);

        (await CountAsync("keyless", "1 = 1")).Should().Be(1);
    }

    /// <summary>The control: a caller's own write that matches no row stays the no-op it was.</summary>
    [Theory]
    [InlineData(MutationIntentAction.Update)]
    [InlineData(MutationIntentAction.Delete)]
    public async Task AnOrdinaryWriteThatMatchesNoRow_IsStillANoOp(MutationIntentAction action)
    {
        SkipUnlessAvailable();
        await ExecAsync("DELETE FROM ungated WHERE id = 2");

        (await _mutations.ExecuteAsync(Intent("ungated", action, "renamed"))).AffectedRows.Should().Be(0);
    }

    protected void SkipUnlessAvailable() => Assert.SkipUnless(Available, "test database environment variable not set");

    private static Dictionary<string, object?> User(string id, string role)
        => new() { ["user_id"] = id, ["roles"] = new[] { role }, ["tenant_id"] = 1 };

    private static MutationIntent Intent(string table, MutationIntentAction action, string name)
    {
        var data = new Dictionary<string, object?>();
        if (action != MutationIntentAction.Delete)
            data["name"] = name;
        if (action == MutationIntentAction.Insert)
            data["id"] = 3;
        if (action == MutationIntentAction.Update && table == "versioned")
            data["version"] = 1;
        return new MutationIntent
        {
            Table = table, Action = action, Data = data, UserContext = User("dana", "member"),
            PrimaryKey = action == MutationIntentAction.Insert ? null : new object?[] { 2 },
        };
    }

    protected Task<long> QueueAsync(string table, MutationIntentAction action, string name = "renamed")
        => QueueAsync(Intent(table, action, name));

    protected async Task<long> QueueAsync(MutationIntent intent)
    {
        Func<Task> write = () => _mutations.ExecuteAsync(intent);
        (await write.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(ApprovalInterceptMutationHook.PendingApprovalCode);
        return Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM pending_changes"));
    }

    protected Task ApproveAsync(long change) => _approvals.ApproveAsync(change, User("priya", "manager"));

    protected async Task ApproveWritesNoRowAsync(long change)
    {
        BifrostExecutionError? refusal = null;
        try
        {
            await ApproveAsync(change);
        }
        catch (BifrostExecutionError error)
        {
            refusal = error;
        }

        (await StateAsync(change)).Should().Be("pending", "nothing was written");
        (await CountAsync("pending_changes", $"id = {change} AND approver IS NULL AND decided_at IS NULL")).Should().Be(1);
        refusal.Should().NotBeNull("the approver must not be told that it was applied");
        refusal!.Message.Should().Be(WroteNoRow);
        refusal.ErrorCode.Should().Be("CONFLICT");
    }

    protected async Task<string?> StateAsync(long change)
        => (string?)await ScalarAsync($"SELECT state FROM pending_changes WHERE id = {change}");

    protected async Task<long> CountAsync(string table, string where)
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"));

    protected async Task ExecAsync(string sql)
    {
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}

public sealed class SqliteApprovalReplayNoRowTests : ApprovalReplayNoRowTestBase
{
    private readonly string _connectionString = $"Data Source=bifrost_approval_no_row_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string Schema => "main";
    protected override string QueueDdl => """
        CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, "table" TEXT NOT NULL, op TEXT NOT NULL, intended_payload TEXT NOT NULL,
            requester TEXT NOT NULL, tenant TEXT NULL, requester_context TEXT NULL, state TEXT NOT NULL, approver TEXT NULL,
            decided_at TEXT NULL, reason TEXT NULL)
        """;

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        return new SqliteDbConnFactory(_connectionString);
    }

    protected override async Task DropDatabaseAsync() => await _keepAlive!.DisposeAsync();

    [Fact]
    public async Task AnInsertATriggerDrops_LeavesTheChangePending()
    {
        await ExecAsync("CREATE TRIGGER drop_row BEFORE INSERT ON plain BEGIN SELECT RAISE(IGNORE); END");
        await ApproveWritesNoRowAsync(await QueueAsync("plain", MutationIntentAction.Insert));
    }
}

public sealed class PostgresApprovalReplayNoRowTests : ApprovalReplayNoRowTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.Postgres);
    protected override string Schema => "public";
    protected override string QueueDdl => """
        CREATE TABLE pending_changes (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, "table" TEXT NOT NULL, op TEXT NOT NULL,
            intended_payload TEXT NOT NULL, requester TEXT NOT NULL, tenant TEXT NULL, requester_context TEXT NULL, state TEXT NOT NULL,
            approver TEXT NULL, decided_at TIMESTAMPTZ NULL, reason TEXT NULL)
        """;

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "approval no row");
        return new PostgresDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync() => await _db!.DisposeAsync();

    /// <summary>The row is there and matched; the trigger alone keeps the write out.</summary>
    [Theory]
    [InlineData("INSERT", MutationIntentAction.Insert)]
    [InlineData("UPDATE", MutationIntentAction.Update)]
    [InlineData("DELETE", MutationIntentAction.Delete)]
    public async Task AWriteATriggerDrops_LeavesTheChangePending(string verb, MutationIntentAction action)
    {
        SkipUnlessAvailable();
        await ExecAsync("CREATE FUNCTION drop_row() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$");
        await ExecAsync($"CREATE TRIGGER drop_row BEFORE {verb} ON plain FOR EACH ROW EXECUTE FUNCTION drop_row()");
        await ApproveWritesNoRowAsync(await QueueAsync("plain", action));
    }
}

/// <summary>A connection with the driver's default, which counts matched rows.</summary>
public class MySqlApprovalReplayNoRowTests : ApprovalReplayNoRowTestBase
{
    private TestDatabase? _db;

    protected virtual string ConnectionOptions => "";
    protected override bool Available => TestDatabases.IsConfigured(TestEngine.MySql);
    protected override string Schema => _db!.Name;
    protected override string QueueDdl => """
        CREATE TABLE pending_changes (id BIGINT AUTO_INCREMENT PRIMARY KEY, `table` VARCHAR(256) NOT NULL, op VARCHAR(16) NOT NULL,
            intended_payload TEXT NOT NULL, requester VARCHAR(128) NOT NULL, tenant VARCHAR(128) NULL, requester_context TEXT NULL,
            state VARCHAR(16) NOT NULL, approver VARCHAR(128) NULL, decided_at DATETIME(6) NULL, reason TEXT NULL)
        """;

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "approval no row");
        return new MySqlDbConnFactory($"{_db.ConnectionString};{ConnectionOptions}");
    }

    protected override async Task DropDatabaseAsync() => await _db!.DisposeAsync();
}

/// <summary>A connection that leaves out of its count a row the update did not change.</summary>
public sealed class MySqlChangedRowsApprovalReplayNoRowTests : MySqlApprovalReplayNoRowTests
{
    protected override string ConnectionOptions => "UseAffectedRows=true";
}

/// <summary>
/// Connections that open with <c>SET NOCOUNT ON</c>, and a trigger whose own writes the driver
/// would count: it fires for a statement that matched no row too.
/// </summary>
public sealed class SqlServerApprovalReplayNoRowTests : ApprovalReplayNoRowTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.SqlServer);
    protected override string Schema => "dbo";
    protected override string QueueDdl => """
        CREATE TABLE pending_changes (id BIGINT IDENTITY(1,1) PRIMARY KEY, [table] NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL,
            intended_payload NVARCHAR(MAX) NOT NULL, requester NVARCHAR(128) NOT NULL, tenant NVARCHAR(128) NULL,
            requester_context NVARCHAR(MAX) NULL, state NVARCHAR(16) NOT NULL, approver NVARCHAR(128) NULL,
            decided_at DATETIME2 NULL, reason NVARCHAR(MAX) NULL)
        """;

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "approval no row");
        return new NoCountSqlServerFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync() => await _db!.DisposeAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATriggersOwnWrites_AreNotTakenForTheChanges(bool rowIsThere)
    {
        SkipUnlessAvailable();
        await ExecAsync("CREATE TABLE noise (id INT IDENTITY(1,1) PRIMARY KEY, what NVARCHAR(20) NOT NULL)");
        await ExecAsync("CREATE TRIGGER plain_noise ON plain AFTER UPDATE, DELETE AS BEGIN SET NOCOUNT OFF; INSERT INTO noise (what) VALUES (N'a'), (N'b'); END");
        var change = await QueueAsync("plain", MutationIntentAction.Update, name: "two");
        if (rowIsThere)
        {
            await ApproveAsync(change);
            (await StateAsync(change)).Should().Be("approved");
            return;
        }
        await ExecAsync("DELETE FROM plain WHERE id = 2");
        await ApproveWritesNoRowAsync(change);
    }
}
