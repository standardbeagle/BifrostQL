using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Retention purges of <c>deferrable</c> tables on each dialect, with the production history, delta and outbox
/// hooks: a purge that erases a row clears the row's deltas and records none, and an undo passes the row over.
/// </summary>
public abstract class DeferredErasureDialectTestBase : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Erased = "ERASED";
    private static readonly DateTime Now = new(2050, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LongAgo = new(2000, 1, 1);
    private static readonly Dictionary<string, object?> Nobody = new();

    private readonly PathCache<Inputs> _endpoints = new();
    private readonly FailingHook _failing = new();
    private bool _created;
    private ServiceProvider? _services;
    private IDbConnFactory _connections = null!;
    private IDbModel _model = null!;
    private IMutationIntentExecutor _mutations = null!;

    protected abstract bool Available { get; }
    protected abstract string Schema { get; }
    protected abstract string Text { get; }
    protected abstract string ShortText { get; }
    protected abstract string Time { get; }
    protected abstract string Identity { get; }
    /// <summary>Whether a text key finds its row in any letter case.</summary>
    protected virtual bool KeysIgnoreCase => false;
    /// <summary>Whether a second transaction can write while one is open.</summary>
    protected virtual bool WritersRunTogether => true;
    protected virtual string Quoted(string name) => $"\"{name}\"";

    protected abstract Task<IDbConnFactory> CreateDatabaseAsync();
    protected abstract Task DropDatabaseAsync();

    public async ValueTask InitializeAsync()
    {
        if (!Available) return;
        _created = true;
        _connections = await CreateDatabaseAsync();
        foreach (var ddl in new[]
        {
            $"CREATE TABLE members (code {ShortText} PRIMARY KEY, email {ShortText} NOT NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE customers (id {Identity}, email {ShortText} NOT NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE sessions (id INT PRIMARY KEY, email {ShortText} NOT NULL, expires_at {Time} NOT NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE visits (id INT PRIMARY KEY, email {ShortText} NOT NULL, expires_at {Time} NOT NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE notes (id INT PRIMARY KEY, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, stage {ShortText} NULL, salary INT NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE outbox (id {Identity}, aggregate {ShortText} NOT NULL, op {ShortText} NOT NULL, payload {Text} NOT NULL, tenant {ShortText} NULL, created_at {Time} NOT NULL, dispatched_at {Time} NULL, attempts INT NOT NULL DEFAULT 0, dead {Flag} NOT NULL, change_set_id BIGINT NULL, state {ShortText} NULL)",
            $"CREATE TABLE history (id {Identity}, entity {ShortText} NOT NULL, entity_id {ShortText} NOT NULL, op {ShortText} NOT NULL, actor {ShortText} NULL, changed_at {Time} NOT NULL, {Quoted("before")} {Text} NULL, {Quoted("after")} {Text} NULL, changed_columns {Text} NULL, account_id {ShortText} NULL)",
            $"CREATE TABLE change_sets (id {Identity}, state {ShortText} NOT NULL, undo_window_expires_at {Time} NOT NULL, requester {ShortText} NULL, tenant {ShortText} NULL, tables {Text} NOT NULL, created_at {Time} NOT NULL, applied_at {Time} NULL, reversed_at {Time} NULL)",
            $"CREATE TABLE change_set_deltas (id {Identity}, change_set_id BIGINT NOT NULL, {Quoted("table")} {ShortText} NOT NULL, pk {Text} NOT NULL, op {ShortText} NOT NULL, inverse_op {ShortText} NOT NULL, before_image {Text} NULL, after_image {Text} NULL, created_at {Time} NOT NULL)",
        })
            await ExecAsync(ddl);

        const string deferrable = "deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled";
        const string retained = "soft-delete: deleted_at; soft-delete-hard-role: purger; retain: 30d";
        _model = await new DbModelLoader(_connections, new MetadataLoader(new[]
        {
            $"{Schema}.members {{ {deferrable}; {retained} }}",
            $"{Schema}.customers {{ {deferrable}; {retained}; hold-events: until-approved; approver-role: manager; emit-events: insert,update,delete }}",
            $"{Schema}.sessions {{ {deferrable}; ttl: 1d after expires_at }}",
            $"{Schema}.visits {{ {deferrable}; soft-delete: deleted_at; ttl: 1d after expires_at }}",
            $"{Schema}.notes {{ {deferrable}; tenant-filter: account_id; policy-actions: read, create[editor], update[editor], delete[editor] }}",
            $"{Schema}.notes.stage {{ writable-values: open,closed }}",
            $"{Schema}.notes.salary {{ write-requires: payroll }}",
            $":root {{ history-table: {Schema}.history; outbox-table: {Schema}.outbox }}",
        })).LoadAsync();
        _endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["dbSchema"] = DbSchema.FromModel(_model), ["connFactory"] = _connections,
        })));

        var history = new HistoryMutationHook();
        _services = new ServiceCollection()
            .AddSingleton(history)
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[]
            {
                history, new DeferredDeltaMutationHook(), new OutboxMutationHook(), _failing,
            }))
            .BuildServiceProvider();
        _mutations = new MutationIntentExecutor(_endpoints, new MutationTransformersWrap
        {
            Transformers =
            [
                new PolicyMutationTransformer(), new TenantMutationTransformer(), new SoftDeleteMutationTransformer(), new ConcurrencyMutationTransformer(),
            ],
        }, _services);
    }

    protected virtual string Flag => "INT";

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        if (_created)
            await DropDatabaseAsync();
    }

    [Fact]
    public async Task ARetainPurge_ClearsTheRowsDeltas_AndRecordsNoChangeSet()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync("M1", "ann@example.com");
        await InsertMemberAsync("M2", "bob@example.com");
        await WriteAsync(MutationIntentAction.Update, "members", new() { ["code"] = "M1", ["email"] = "ann2@example.com", ["version"] = 1 });
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });
        var sets = await CountAsync("change_sets", "1=1");
        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(3, "control: the deltas held the row");

        await PurgeAsync(1);

        (await CountAsync("members", "code = 'M1'")).Should().Be(0);
        (await CountAsync("change_sets", "1=1")).Should().Be(sets);
        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("change_set_deltas", "pk LIKE '%M1%' AND inverse_op = 'erased' AND before_image IS NULL AND after_image IS NULL")).Should().Be(3);
        (await CountAsync("change_set_deltas", "after_image LIKE '%bob%' AND inverse_op = 'delete'")).Should().Be(1, "another row keeps its delta");
    }

    [Fact]
    public async Task ATtlPurgeThatDeletesTheRow_ClearsItsDeltas()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertExpiredAsync("sessions", 7);

        await PurgeAsync(1);

        (await CountAsync("sessions", "1=1")).Should().Be(0);
        (await CountAsync("change_sets", "1=1")).Should().Be(1);
        (await CountAsync("change_set_deltas", "inverse_op = 'erased' AND before_image IS NULL AND after_image IS NULL")).Should().Be(1);
        (await CountAsync("change_set_deltas", "1=1")).Should().Be(1);
    }

    [Fact]
    public async Task ATtlExpiryThatSoftDeletesTheRow_IsRecorded_AndCanBeUndone()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertExpiredAsync("visits", 7);

        await PurgeAsync(1);

        (await CountAsync("change_set_deltas", "inverse_op = 'erased'")).Should().Be(0);
        (await CountAsync("visits", "deleted_at IS NOT NULL")).Should().Be(1);
        (await UndoAsync(await LatestAsync())).UndoneRows.Should().Be(1);
        (await CountAsync("visits", "deleted_at IS NULL")).Should().Be(1);
    }

    [Fact]
    public async Task Undo_PassesAnErasedRowOver_AndReversesTheOthers()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync("M1", "ann@example.com");
        await InsertMemberAsync("M2", "bob@example.com");
        await _mutations.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "members",
            Actions = [new(MutationIntentAction.Delete, Row("M1")), new(MutationIntentAction.Delete, Row("M2"))],
            UserContext = Nobody,
        });
        var both = await LatestAsync();
        // Only M1 is old enough to be purged.
        await ExecAsync("UPDATE members SET deleted_at = '2050-05-31 12:00:00' WHERE code = 'M2'");
        await PurgeAsync(1);

        var result = await UndoAsync(both);

        result.UndoneRows.Should().Be(1);
        result.Conflicts.Should().Equal(new DeferredUndoConflict($"{Schema}.members", "{\"code\":\"M1\"}", Erased));
        (await CountAsync("members", "code = 'M1'")).Should().Be(0);
        (await CountAsync("members", "code = 'M2' AND deleted_at IS NULL")).Should().Be(1);
        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {both}")).Should().Be("partial");

        static Dictionary<string, object?> Row(string code) => new() { ["code"] = code };
    }

    [Fact]
    public async Task AResumedUndo_AlsoPassesAnErasedRowOver()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync("M1", "ann@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });
        var deleted = await LatestAsync();
        await PurgeAsync(1);
        await ExecAsync($"UPDATE change_sets SET state = 'undoing', reversed_at = NULL WHERE id = {deleted}");

        (await UndoAsync(deleted)).Conflicts.Should().ContainSingle().Which.Reason.Should().Be(Erased);

        (await CountAsync("members", "1=1")).Should().Be(0);
    }

    [Fact]
    public async Task ARowUnderAGeneratedKeyWithHeldEvents_IsErased_AndItsRejectionPassesItOver()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await WriteAsync(MutationIntentAction.Insert, "customers", new() { ["email"] = "ann@example.com" });
        var id = Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM customers"));
        await WriteAsync(MutationIntentAction.Delete, "customers", new() { ["id"] = id });
        var deleted = await LatestAsync();

        await PurgeAsync(1);

        (await CountAsync("change_set_deltas", "before_image IS NOT NULL OR after_image IS NOT NULL")).Should().Be(0);
        (await CountAsync("outbox", "op = 'delete' AND state IS NULL AND change_set_id IS NULL")).Should().Be(1, "the purge's own event waits for no change set");
        (await CountAsync("outbox", "state = 'pending_hold'")).Should().Be(2, "control: the events of ordinary writes are held");

        var rejected = await new DeferredReviewQueue(_model, _connections, _mutations, new PolicyEvaluator())
            .RejectAsync(deleted, new AppIdentity("mia", "test", tenantId: null, roles: ["manager"]));

        rejected!.UndoneRows.Should().Be(0);
        rejected.Conflicts.Should().ContainSingle().Which.Reason.Should().Be(Erased);
        (await CountAsync("customers", "1=1")).Should().Be(0);
    }

    [Theory]
    [InlineData("{\"id\":\"07\"}", "sessions", "M1")]
    [InlineData("{\"ID\": 7}", "sessions", "M1")]
    [InlineData("{\"code\":\"m1\"}", "members", "M1")]
    [InlineData("{\"code\":\"JOS\\u00C9\"}", "members", "José")]
    [InlineData("{\"code\":\"jose\"}", "members", "José")]
    public async Task ADeltaThatSpellsTheKeyOtherwise_IsClearedToo(string spelled, string table, string code)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync(code, "ann@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = code });
        await InsertExpiredAsync("sessions", 7);
        await ExecAsync($"UPDATE change_set_deltas SET pk = '{Literal(spelled)}' WHERE {Quoted("table")} = '{Schema}.{table}'");

        await PurgeAsync(2);

        (await CountAsync("change_set_deltas", "before_image IS NOT NULL OR after_image IS NOT NULL")).Should().Be(0);
    }

    [Fact]
    public async Task AWriteThatSpellsTheKeyOtherwise_IsRecordedUnderTheKeyAsStored()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(KeysIgnoreCase, "a key finds its row in its own letter case only");
        await InsertMemberAsync("José", "ann@example.com");
        await WriteAsync(MutationIntentAction.Update, "members", new() { ["code"] = "JOSÉ", ["email"] = "ann2@example.com", ["version"] = 1 });

        var stored = (string)(await ScalarAsync($"SELECT pk FROM change_set_deltas WHERE change_set_id = {await LatestAsync()}"))!;

        System.Text.Json.JsonDocument.Parse(stored).RootElement.GetProperty("code").GetString().Should().Be("José");
    }

    [Fact]
    public async Task APurge_DoesNotWaitForAnotherRowsOpenWrite()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(WritersRunTogether, "one writer at a time");
        await InsertMemberAsync("M1", "ann@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var open = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = open;
        command.CommandText = $"INSERT INTO change_set_deltas (change_set_id, {Quoted("table")}, pk, op, inverse_op, after_image, created_at) " +
            $"VALUES ({await LatestAsync()}, '{Schema}.members', '{{\"code\":\"M2\"}}', 'insert', 'delete', '{{\"code\":\"M2\"}}', '2026-01-01 00:00:00')";
        await command.ExecuteNonQueryAsync();

        await PurgeAsync(1).WaitAsync(TimeSpan.FromSeconds(20));

        await open.CommitAsync();
        (await CountAsync("change_set_deltas", "inverse_op <> 'erased'")).Should().Be(1);
    }

    [Fact]
    public async Task ADeltaOfARowWhoseKeyDiffersInCase_IsKept()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync("M1", "ann@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });
        await InsertMemberAsync("M2", "bob@example.com");
        await ExecAsync($"UPDATE change_set_deltas SET pk = '{{\"code\":\"m1\"}}', after_image = '{{\"code\":\"m1\",\"email\":\"bob@example.com\",\"version\":1}}' WHERE change_set_id = {await LatestAsync()}");

        await PurgeAsync(1);

        (await CountAsync("change_set_deltas", "after_image LIKE '%bob%' AND inverse_op = 'delete'")).Should().Be(1);
    }

    [Fact]
    public async Task APurgeThatRollsBack_LeavesTheRowAndItsDeltas()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertExpiredAsync("sessions", 7);
        _failing.On = true;

        await PurgeAsync(0);

        _failing.On = false;
        (await CountAsync("sessions", "id = 7")).Should().Be(1);
        (await CountAsync("change_set_deltas", "inverse_op = 'delete' AND after_image LIKE '%guest%'")).Should().Be(1);
        (await UndoAsync(await LatestAsync())).UndoneRows.Should().Be(1);
    }

    [Fact]
    public async Task AnUndoThatReadItsDeltasBeforeTheErasure_DoesNotRestoreTheRow()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertExpiredAsync("sessions", 7);
        await WriteAsync(MutationIntentAction.Delete, "sessions", new() { ["id"] = 7 });
        var deleted = await LatestAsync();
        await InsertExpiredAsync("sessions", 7);

        var result = await new DeferredUndoEngine(_model, _connections, new BeforeFirstWrite(_mutations, () => PurgeAsync(1)))
            .UndoAsync(deleted, Nobody);

        result.UndoneRows.Should().Be(0);
        result.Conflicts.Should().ContainSingle().Which.Reason.Should().Be(Erased);
        (await CountAsync("sessions", "1=1")).Should().Be(0);
        (await CountAsync("change_set_deltas", "before_image IS NOT NULL OR after_image IS NOT NULL")).Should().Be(0);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ACallerWhoMayNotWriteTheTable_IsRefusedASetOfErasedRowsToo(string op)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Dictionary<string, object?> As(params string[] roles) => new() { ["user_id"] = "ed", ["tenant_id"] = "acme", ["roles"] = roles };
        await ExecAsync("INSERT INTO notes (id, account_id, email, version) VALUES (1, 'acme', 'ann@example.com', 1)");
        await WriteAsync(op switch { "insert" => MutationIntentAction.Insert, "update" => MutationIntentAction.Update, _ => MutationIntentAction.Delete },
            "notes", op == "insert" ? new() { ["id"] = 2, ["account_id"] = "acme", ["email"] = "bob@example.com" }
                : op == "update" ? new() { ["id"] = 1, ["email"] = "ann2@example.com", ["version"] = 1 } : new() { ["id"] = 1 }, As("editor", "payroll"));
        await ExecAsync("UPDATE change_set_deltas SET inverse_op = 'erased', before_image = NULL, after_image = NULL");
        var engine = new DeferredUndoEngine(_model, _connections, _mutations);
        var set = await LatestAsync();

        var refused = await FluentActions.Awaiting(() => engine.UndoAsync(set, As("clerk"))).Should().ThrowAsync<BifrostExecutionError>();

        refused.Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {set}")).Should().Be("held");
        // An undo of an update or a delete writes the salary too.
        if (op != "insert")
            (await FluentActions.Awaiting(() => engine.UndoAsync(set, As("editor"))).Should().ThrowAsync<BifrostExecutionError>())
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await engine.UndoAsync(set, As("editor", "payroll"))).Conflicts.Should().ContainSingle().Which.Reason.Should().Be(Erased);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearRecordedErasures_ClearsWhatTheHistoryCallsErased_AndKeepsTheKeysNewRow(bool insertIsRecorded)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertMemberAsync("M1", "ann@example.com");
        await InsertMemberAsync("M2", "bob@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });
        var deleted = await LatestAsync();
        await PurgeAsync(1);
        // A store out of line with the history: images under the erased key, one of them written with the erasure.
        var after = Convert.ToDateTime(await ScalarAsync("SELECT changed_at FROM history WHERE op = 'erase'"), System.Globalization.CultureInfo.InvariantCulture).AddSeconds(5);
        const string image = "{\"code\":\"M1\",\"email\":\"ann@example.com\",\"version\":1}";
        await ExecAsync($"UPDATE change_set_deltas SET inverse_op = 'restore', before_image = '{image}' WHERE inverse_op = 'erased'");
        await ExecAsync($"INSERT INTO change_set_deltas (change_set_id, {Quoted("table")}, pk, op, inverse_op, before_image, created_at) " +
            $"SELECT {deleted}, entity, '{{\"code\":\"M1\"}}', 'delete', 'restore', '{image}', '{after:yyyy-MM-dd HH:mm:ss}' FROM history WHERE op = 'erase'");
        if (insertIsRecorded)
            await InsertMemberAsync("M1", "cat@example.com");
        else
            await ExecAsync("INSERT INTO members (code, email, version) VALUES ('M1', 'cat@example.com', 1)");
        await WriteAsync(MutationIntentAction.Update, "members", new() { ["code"] = "M1", ["email"] = "cat2@example.com", ["version"] = 1 });

        (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(3);

        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("change_set_deltas", "inverse_op <> 'erased' AND after_image LIKE '%cat%'")).Should().Be(insertIsRecorded ? 2 : 1, "the key's new row can still be undone");
        (await CountAsync("change_set_deltas", "inverse_op = 'delete' AND after_image LIKE '%bob%'")).Should().Be(1);
        (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(0);
    }

    /// <summary>MySQL reads a backslash in a string as an escape.</summary>
    protected virtual string Literal(string text) => text;

    protected Task InsertMemberAsync(string code, string email)
        => WriteAsync(MutationIntentAction.Insert, "members", new() { ["code"] = code, ["email"] = email });

    private Task InsertExpiredAsync(string table, int id)
        => WriteAsync(MutationIntentAction.Insert, table, new() { ["id"] = id, ["email"] = "guest@example.com", ["expires_at"] = LongAgo });

    protected async Task WriteAsync(
        MutationIntentAction action, string table, Dictionary<string, object?> data, Dictionary<string, object?>? caller = null)
        => (await _mutations.ExecuteAsync(new MutationIntent { Table = table, Action = action, Data = data, UserContext = caller ?? Nobody }))
            .AffectedRows.Should().Be(1);

    protected async Task PurgeAsync(int rows)
    {
        var reader = new QueryIntentExecutor(_endpoints, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = [new TenantFilterTransformer(), new SoftDeleteFilterTransformer()],
        }));
        var engine = new RetentionPurgeEngine(reader, _mutations, _endpoints, clock: () => Now);
        (await engine.PurgeOnceAsync(_model, _connections, EndpointPath, CancellationToken.None)).RowsPurged.Should().Be(rows);
    }

    private Task<DeferredUndoResult> UndoAsync(long changeSet)
        => new DeferredUndoEngine(_model, _connections, _mutations).UndoAsync(changeSet, Nobody);

    private async Task<long> LatestAsync() => Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM change_sets"));

    protected async Task<long> CountAsync(string table, string where)
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"));

    protected async Task ExecAsync(string sql) => await ScalarAsync(sql);

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = _connections.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    /// <summary>Fails the transaction once every other hook has written.</summary>
    private sealed class FailingHook : IInTransactionMutationHook
    {
        public bool On { get; set; }

        public ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
            => On ? throw new BifrostExecutionError("The transaction is failed on purpose.") : ValueTask.CompletedTask;
    }

    /// <summary>Runs <paramref name="first"/> once an undo has read its deltas and is about to write.</summary>
    private sealed class BeforeFirstWrite(IMutationIntentExecutor inner, Func<Task> first) : IMutationIntentExecutor
    {
        private bool _ran;

        public async Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await first();
            }
            return await inner.ExecuteAsync(intent, cancellationToken);
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }
}

public sealed class SqliteDeferredErasureDialectTests : DeferredErasureDialectTestBase
{
    private readonly string _connectionString = $"Data Source=bifrost_erased_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string Schema => "main";
    protected override bool WritersRunTogether => false;
    protected override string Text => "TEXT";
    protected override string ShortText => "TEXT";
    protected override string Time => "DATETIME";
    protected override string Identity => "INTEGER PRIMARY KEY";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        return new SqliteDbConnFactory(_connectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }
}

public sealed class PostgresDeferredErasureDialectTests : DeferredErasureDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.Postgres);
    protected override string Schema => "public";
    protected override string Text => "TEXT";
    protected override string ShortText => "TEXT";
    protected override string Time => "TIMESTAMP";
    protected override string Identity => "INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY";
    protected override string Flag => "BOOLEAN";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "deferred_erased");
        return new BifrostQL.Ngsql.PostgresDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class SqlServerDeferredErasureDialectTests : DeferredErasureDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.SqlServer);
    protected override string Schema => "dbo";
    protected override bool KeysIgnoreCase => true;
    protected override string Text => "NVARCHAR(MAX)";
    protected override string ShortText => "NVARCHAR(200)";
    protected override string Time => "DATETIME2";
    protected override string Identity => "INT IDENTITY(1,1) PRIMARY KEY";
    protected override string Flag => "BIT";

    [Theory]
    [InlineData("OFF")]
    [InlineData("ON")]
    public async Task APurge_ClearsTheDeltas_WhateverTheDriverCounts(string rowVersioning)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync($"ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT {rowVersioning} WITH ROLLBACK IMMEDIATE");
        await ExecAsync("CREATE TABLE audit (id INT IDENTITY PRIMARY KEY, delta_id BIGINT NOT NULL)");
        await ExecAsync("CREATE TRIGGER audited ON change_set_deltas AFTER UPDATE AS INSERT INTO audit (delta_id) SELECT id FROM inserted");
        await InsertMemberAsync("M1", "ann@example.com");
        await WriteAsync(MutationIntentAction.Delete, "members", new() { ["code"] = "M1" });

        await PurgeAsync(1);

        (await CountAsync("change_set_deltas", "before_image IS NOT NULL OR after_image IS NOT NULL")).Should().Be(0);
        (await CountAsync("audit", "1=1")).Should().Be(2, "control: the trigger wrote rows of its own");
    }

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "deferred_erased");
        return new BifrostQL.SqlServer.SqlServerDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class MySqlDeferredErasureDialectTests : DeferredErasureDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.MySql);
    protected override string Schema => _db!.Name;
    protected override bool KeysIgnoreCase => true;
    protected override string Literal(string text) => text.Replace("\\", "\\\\");
    protected override string Text => "LONGTEXT";
    protected override string ShortText => "VARCHAR(200)";
    protected override string Time => "DATETIME(6)";
    protected override string Identity => "INT AUTO_INCREMENT PRIMARY KEY";
    protected override string Quoted(string name) => $"`{name}`";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "deferred_erased");
        return new BifrostQL.MySql.MySqlDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}
