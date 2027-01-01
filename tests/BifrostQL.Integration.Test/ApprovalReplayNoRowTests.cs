using System.Text.Json;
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

    /// <summary>A date-time column type that keeps no zone.</summary>
    protected abstract string ClockType { get; }
    /// <summary>The type of a date-time column that is no token.</summary>
    protected virtual string PlainTimeType => ClockType;

    /// <summary>Tables with a token type only this engine has, and their metadata rules.</summary>
    protected virtual (string Type, string Name)[] EngineTokenTables => Array.Empty<(string, string)>();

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
        foreach (var (type, name) in EngineTokenTables.Prepend((ClockType, "clocked")))
            await ExecAsync($"CREATE TABLE {name} (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL, token {type})");
        foreach (var name in new[] { "dated", "direct" })
            await ExecAsync($"CREATE TABLE {name} (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL, due {PlainTimeType} NULL)");
        await ExecAsync("CREATE TABLE keyless (name VARCHAR(50) NOT NULL)");
        await ExecAsync("INSERT INTO keyless (name) VALUES ('one')");

        const string gate = "approval: enabled; approver-role: manager; self-approve: false";
        var model = await new DbModelLoader(_connections, new MetadataLoader(new[]
        {
            $"{Schema}.plain {{ {gate} }}",
            $"{Schema}.keyless {{ {gate} }}",
            $"{Schema}.dated {{ {gate} }}",
            $"{Schema}.soft {{ {gate}; soft-delete: deleted_at; tenant-filter: tenant_id }}",
            $"{Schema}.scoped {{ {gate}; policy-actions: read,create,update,delete; policy-row-scope: owner_id = {{user_id}} }}",
            $"{Schema}.versioned {{ {gate}; concurrency-token: version }}",
            $"{Schema}.clocked {{ {gate}; concurrency-token: token }}",
        }.Concat(EngineTokenTables.Select(t => $"{Schema}.{t.Name} {{ {gate}; concurrency-token: token }}")).ToArray())).LoadAsync();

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

    /// <summary>
    /// The queue keeps the version the requester read, so the replay asks the question the requester's
    /// own write would have asked, and raises the token once.
    /// </summary>
    [Fact]
    public async Task ARowStillAtTheVersionTheRequesterRead_IsWritten_AndItsNumberRisesOnce()
    {
        SkipUnlessAvailable();
        var change = await QueueAsync("versioned", MutationIntentAction.Update);
        (await PayloadAsync(change)).GetProperty("version").GetInt64().Should().Be(1, "the approver sees the version the requester read");

        await ApproveAsync(change);

        (await StateAsync(change)).Should().Be("approved");
        (await CountAsync("versioned", "id = 2 AND name = 'renamed' AND version = 2")).Should().Be(1);
    }

    /// <summary>One edit in between leaves the row at the very number the requester's write would have set.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ARowSomeoneEditedSinceTheRequest_KeepsThatEdit(int version)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync("versioned", MutationIntentAction.Update);
        await ExecAsync($"UPDATE versioned SET name = 'theirs', version = {version} WHERE id = 2");

        await ApproveWritesNoRowAsync(change);

        (await CountAsync("versioned", $"id = 2 AND name = 'theirs' AND version = {version}")).Should().Be(1);
    }

    /// <summary>
    /// A change an earlier version queued holds the number its write would have set, which may be the
    /// number somebody else's edit gave the row since. It cannot be checked, so it is not written.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AChangeQueuedWithoutTheVersionItsRequesterRead_IsRefused(int stored)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync("versioned", MutationIntentAction.Update);
        await ExecAsync("UPDATE pending_changes SET intended_payload = '{\"id\":2,\"name\":\"renamed\",\"version\":2}', " +
            "requester_context = '{\"user_id\":\"dana\",\"roles\":[\"member\"],\"tenant_id\":1}'");
        await ExecAsync($"UPDATE versioned SET name = 'theirs', version = {stored} WHERE id = 2");

        await ApproveIsRefusedAsync(change,
            "The change was queued without the version of the row its requester read, so it cannot be checked against " +
            "the row and is still pending. Reject it and have it sent again.");

        (await CountAsync("versioned", $"id = 2 AND name = 'theirs' AND version = {stored}")).Should().Be(1);
    }

    /// <summary>What the requester sent beside the key is a condition of the delete, and approving asks it too.</summary>
    [Theory]
    [InlineData("plain")]
    [InlineData("soft")]
    public async Task ADeleteWithACondition_RemovesTheRowWhileItHolds(string table)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(ConditionalDelete(table, "name", "two"));

        await ApproveAsync(change);

        (await StateAsync(change)).Should().Be("approved");
        (await CountAsync(table, "id = 2 AND deleted_at IS NULL")).Should().Be(0);
        (await CountAsync(table, "id = 1 AND deleted_at IS NULL")).Should().Be(1);
    }

    [Theory]
    [InlineData("plain", false)]
    [InlineData("soft", false)]
    [InlineData("plain", true)]
    [InlineData("soft", true)]
    public async Task ADeleteWhoseConditionNoLongerHolds_LeavesTheRow(string table, bool inABatch)
    {
        SkipUnlessAvailable();
        if (inABatch)
        {
            Func<Task> batch = () => _mutations.ExecuteBatchAsync(new MutationBatchIntent
            {
                Table = table, UserContext = User("dana", "member"),
                Actions = new[] { new MutationBatchAction(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = 2, ["name"] = "two" }) },
            });
            await batch.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        }
        else
            await QueueAsync(ConditionalDelete(table, "name", "two"));
        await ExecAsync($"UPDATE {table} SET name = 'theirs' WHERE id = 2");

        await ApproveWritesNoRowAsync(1);

        (await CountAsync(table, "id = 2 AND name = 'theirs' AND deleted_at IS NULL")).Should().Be(1);
    }

    /// <summary>A soft delete an earlier version queued does not say which of its columns were stamped.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASoftDeleteQueuedByAnEarlierVersion_KeepsItsCondition(bool holds)
    {
        SkipUnlessAvailable();
        var change = await QueueAsync(ConditionalDelete("soft", "name", "two"));
        await ExecAsync("UPDATE pending_changes SET requester_context = '{\"user_id\":\"dana\",\"roles\":[\"member\"],\"tenant_id\":1}'");
        if (!holds)
        {
            await ExecAsync("UPDATE soft SET name = 'theirs' WHERE id = 2");
            await ApproveWritesNoRowAsync(change);
            return;
        }

        await ApproveAsync(change);

        (await CountAsync("soft", "id = 2 AND deleted_at IS NOT NULL")).Should().Be(1);
    }

    [Fact]
    public async Task ADeleteConditionOnATime_ComparesTheTime()
    {
        SkipUnlessAvailable();
        await ExecAsync("INSERT INTO clocked (id, name, token) VALUES (1, 'one', '2026-01-02 03:04:05'), (2, 'two', '2026-01-02 03:04:05')");
        async Task<long> Queue(int id) => await QueueAsync(ConditionalDelete("clocked", "token", new DateTime(2026, 1, 2, 3, 4, 5), id));
        var holds = await Queue(1);
        var moved = await Queue(2);
        await ExecAsync("UPDATE clocked SET token = '2026-01-02 03:04:06' WHERE id = 2");

        await ApproveAsync(holds);
        await ApproveWritesNoRowAsync(moved);

        (await CountAsync("clocked", "id = 1")).Should().Be(0);
        (await CountAsync("clocked", "id = 2")).Should().Be(1);
    }

    /// <summary>A time in an ordinary column: the approval writes what the same write without a gate does.</summary>
    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public async Task ATimeInAnOrdinaryColumn_IsWrittenAsADirectWriteDoes(DateTimeKind kind)
    {
        SkipUnlessAvailable();
        MutationIntent Write(string table, MutationIntentAction action, int id, int second) => new()
        {
            Table = table, Action = action, UserContext = User("dana", "member"),
            PrimaryKey = action == MutationIntentAction.Insert ? null : new object?[] { id },
            Data = (action == MutationIntentAction.Insert ? new Dictionary<string, object?> { ["id"] = id } : new())
                .Concat(new Dictionary<string, object?> { ["name"] = "new", ["due"] = new DateTime(2026, 1, 2, 3, 4, second, kind).AddTicks(1234560) })
                .ToDictionary(p => p.Key, p => p.Value),
        };
        await ExecAsync("INSERT INTO dated (id, name) VALUES (1, 'old')");
        await ExecAsync("INSERT INTO direct (id, name) VALUES (1, 'old')");
        foreach (var (action, id, second) in new[] { (MutationIntentAction.Update, 1, 5), (MutationIntentAction.Insert, 2, 6) })
        {
            await _mutations.ExecuteAsync(Write("direct", action, id, second));
            await ApproveAsync(await QueueAsync(Write("dated", action, id, second)));
        }

        (await CountAsync("dated a JOIN direct b ON a.id = b.id", "a.name = 'new' AND a.due = b.due")).Should().Be(2);
    }

    protected static MutationIntent ConditionalDelete(string table, string column, object value, int id = 2) => new()
    {
        Table = table, Action = MutationIntentAction.Delete, PrimaryKey = new object?[] { id }, UserContext = User("dana", "member"),
        Data = new Dictionary<string, object?> { [column] = value },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ADateTimeToken_GuardsTheApproval(bool asWireText) => TheTokenGuardsTheApprovalAsync("clocked", "'2026-01-02 03:04:05.123456'",
        "'2026-01-02 03:04:06'", asWireText ? token => WireTime(token) : token => token is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : WireTime(token));

    private static string WireTime(object token)
        => (token as DateTime? ?? DateTime.Parse((string)token, System.Globalization.CultureInfo.InvariantCulture)).ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF");

    /// <summary>
    /// Queues a change with the token as it was read, and approves it: written while the row is
    /// untouched, refused once the row was edited. A null value leaves the token to the database.
    /// </summary>
    protected async Task TheTokenGuardsTheApprovalAsync(string table, string? stored, string? moved, Func<object, object> asSent)
    {
        SkipUnlessAvailable();
        await ExecAsync(stored is null ? $"INSERT INTO {table} (id, name) VALUES (1, 'one'), (2, 'two')"
            : $"INSERT INTO {table} (id, name, token) VALUES (1, 'one', {stored}), (2, 'two', {stored})");
        async Task<long> Queue(int id)
        {
            var read = (await ScalarAsync($"SELECT token FROM {table} WHERE id = {id}"))!;
            return await QueueAsync(new MutationIntent
            {
                Table = table, Action = MutationIntentAction.Update, PrimaryKey = new object?[] { id }, UserContext = User("dana", "member"),
                Data = new Dictionary<string, object?> { ["name"] = "renamed", ["token"] = asSent(read) },
            });
        }
        var untouched = await Queue(1);
        var edited = await Queue(2);
        var before = await ScalarAsync($"SELECT token FROM {table} WHERE id = 1");
        (await PayloadAsync(untouched)).TryGetProperty("token", out _).Should().BeTrue("the approver sees the version the requester read");
        await ExecAsync($"UPDATE {table} SET name = 'theirs'{(moved is null ? "" : $", token = {moved}")} WHERE id = 2");

        await ApproveAsync(untouched);
        await ApproveWritesNoRowAsync(edited);

        (await StateAsync(untouched)).Should().Be("approved");
        (await CountAsync(table, "id = 1 AND name = 'renamed'")).Should().Be(1);
        (await CountAsync(table, "id = 2 AND name = 'theirs'")).Should().Be(1);
        (await ScalarAsync($"SELECT token FROM {table} WHERE id = 1")).Should().NotBeEquivalentTo(before);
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

    private async Task<JsonElement> PayloadAsync(long change)
        => JsonDocument.Parse((string)(await ScalarAsync($"SELECT intended_payload FROM pending_changes WHERE id = {change}"))!).RootElement;

    protected Task ApproveWritesNoRowAsync(long change) => ApproveIsRefusedAsync(change, WroteNoRow);

    private async Task ApproveIsRefusedAsync(long change, string message)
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
        refusal!.Message.Should().Be(message);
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

    protected async Task<object?> ScalarAsync(string sql)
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
    protected override string ClockType => "DATETIME";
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
    protected override string ClockType => "TIMESTAMP";
    protected override (string, string)[] EngineTokenTables => new[] { ("TIMESTAMPTZ", "zoned") };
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

    [Fact]
    public Task ATokenWithAZone_GuardsTheApproval()
        => TheTokenGuardsTheApprovalAsync("zoned", "'2026-01-02 03:04:05.123456+02'", "'2026-01-02 03:04:06+02'", token => token);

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
    protected override string ClockType => "DATETIME(6)";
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
    protected override string ClockType => "DATETIME2";
    protected override string PlainTimeType => "DATETIME";
    protected override (string, string)[] EngineTokenTables => new[] { ("ROWVERSION", "stamped"), ("DATETIMEOFFSET", "zoned") };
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

    /// <summary>The database raises it on every write, so nothing of it used to reach the queue.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ARowversion_GuardsTheApproval(bool asWireText)
        => TheTokenGuardsTheApprovalAsync("stamped", null, null, token => asWireText ? Convert.ToBase64String((byte[])token) : token);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeleteThatNamesARowversion_ComparesIt(bool holds)
    {
        SkipUnlessAvailable();
        await ExecAsync("INSERT INTO stamped (id, name) VALUES (2, 'two')");
        var change = await QueueAsync(ConditionalDelete("stamped", "token", (await ScalarAsync("SELECT token FROM stamped"))!));
        if (!holds)
            await ExecAsync("UPDATE stamped SET name = 'theirs'");

        if (holds)
            await ApproveAsync(change);
        else
            await ApproveWritesNoRowAsync(change);

        (await CountAsync("stamped", "1 = 1")).Should().Be(holds ? 0 : 1);
    }

    [Fact]
    public Task ATokenWithAZone_GuardsTheApproval()
        => TheTokenGuardsTheApprovalAsync("zoned", "'2026-01-02 03:04:05.123456 +02:00'", "'2026-01-02 03:04:06 +02:00'", token => token);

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
