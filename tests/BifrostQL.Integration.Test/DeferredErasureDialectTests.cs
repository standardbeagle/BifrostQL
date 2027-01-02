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
    private static readonly DateTime Later = new(2100, 1, 1);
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
    /// <summary>Whether a foreign key from a table to itself can cascade.</summary>
    protected virtual bool SelfReferencesCascade => true;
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
            $"CREATE TABLE rooms (code {ShortText} PRIMARY KEY, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, expires_at {Time} NOT NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE vaults (code {ShortText} PRIMARY KEY, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE blocks (id INT PRIMARY KEY, account_id {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            $"CREATE TABLE units (code {ShortText} PRIMARY KEY, block_id INT NOT NULL, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (block_id) REFERENCES blocks(id) ON DELETE CASCADE)",
            $"CREATE TABLE notes (id INT PRIMARY KEY, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, stage {ShortText} NULL, salary INT NULL, version INT NOT NULL DEFAULT 1)",
            // A household keeps no history itself. Its rows go with it over two levels, one way through a keyless hidden table.
            $"CREATE TABLE households (id INT PRIMARY KEY, label {ShortText} NOT NULL, expires_at {Time} NOT NULL)",
            // An index, not a constraint: a foreign key may reference either.
            "CREATE UNIQUE INDEX households_label ON households (label)",
            $"CREATE TABLE residents (id INT PRIMARY KEY, household_id INT NOT NULL, account_id {ShortText} NOT NULL, email {ShortText} NOT NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (household_id) REFERENCES households(id) ON DELETE CASCADE)",
            $"CREATE TABLE letters (id INT PRIMARY KEY, resident_id INT NOT NULL, body {ShortText} NOT NULL, FOREIGN KEY (resident_id) REFERENCES residents(id) ON DELETE CASCADE)",
            $"CREATE TABLE flats (household {ShortText} NOT NULL, door INT NOT NULL UNIQUE, FOREIGN KEY (household) REFERENCES households(label) ON DELETE CASCADE)",
            $"CREATE TABLE pets (id INT PRIMARY KEY, door INT NOT NULL, name {ShortText} NOT NULL, FOREIGN KEY (door) REFERENCES flats(door) ON DELETE CASCADE)",
            // A fixed-length key: PostgreSQL and SQL Server pad it to the column's length.
            "CREATE TABLE branches (code CHAR(10) PRIMARY KEY, household_id INT NOT NULL, FOREIGN KEY (household_id) REFERENCES households(id) ON DELETE CASCADE)",
            $"CREATE TABLE staff (id INT PRIMARY KEY, branch_code CHAR(10) NOT NULL, name {ShortText} NOT NULL, FOREIGN KEY (branch_code) REFERENCES branches(code) ON DELETE CASCADE)",
            $"CREATE TABLE badges (member_code {ShortText} NOT NULL, nr INT NOT NULL, email {ShortText} NOT NULL, version INT NOT NULL DEFAULT 1, PRIMARY KEY (member_code, nr), FOREIGN KEY (member_code) REFERENCES members(code) ON DELETE CASCADE)",
            $"CREATE TABLE orders (id INT PRIMARY KEY, member_code {ShortText} NOT NULL, email {ShortText} NOT NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (member_code) REFERENCES members(code) ON DELETE CASCADE)",
            $"CREATE TABLE parcels (id INT PRIMARY KEY, order_id INT NOT NULL, email {ShortText} NOT NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (order_id) REFERENCES orders(id) ON DELETE CASCADE)",
            $"CREATE TABLE folks (id INT PRIMARY KEY, sponsor_id INT NULL, email {ShortText} NOT NULL, expires_at {Time} NOT NULL, version INT NOT NULL DEFAULT 1{(SelfReferencesCascade ? ", FOREIGN KEY (sponsor_id) REFERENCES folks(id) ON DELETE CASCADE" : "")})",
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
            $"{Schema}.rooms {{ {deferrable}; tenant-filter: account_id; ttl: 1d after expires_at }}",
            $"{Schema}.vaults {{ {deferrable}; tenant-filter: account_id; {retained} }}",
            $"{Schema}.blocks {{ tenant-filter: account_id; ttl: 1d after expires_at }}",
            $"{Schema}.units {{ {deferrable}; tenant-filter: account_id }}",
            $"{Schema}.notes {{ {deferrable}; tenant-filter: account_id; policy-actions: read, create[editor], update[editor], delete[editor] }}",
            $"{Schema}.notes.stage {{ writable-values: open,closed }}",
            $"{Schema}.notes.salary {{ write-requires: payroll }}",
            $"{Schema}.households {{ ttl: 1d after expires_at }}",
            $"{Schema}.residents {{ {deferrable}; tenant-filter: account_id }}",
            $"{Schema}.letters {{ history: enabled }}",
            $"{Schema}.flats {{ visibility: hidden }}",
            $"{Schema}.pets {{ visibility: hidden; history: enabled }}",
            $"{Schema}.staff {{ history: enabled }}",
            $"{Schema}.badges {{ {deferrable} }}",
            $"{Schema}.orders {{ {deferrable} }}",
            $"{Schema}.parcels {{ {deferrable} }}",
            $"{Schema}.folks {{ {deferrable}; ttl: 1d after expires_at }}",
            $":root {{ history-table: {Schema}.history; outbox-table: {Schema}.outbox }}",
        })).LoadAsync();
        _endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["dbSchema"] = DbSchema.FromModel(_model), ["connFactory"] = _connections,
        })));

        var history = new HistoryMutationHook();
        var cascades = new CascadeErasureHook(history);
        _services = new ServiceCollection()
            .AddSingleton(history)
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history, cascades }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[]
            {
                history, cascades, new DeferredDeltaMutationHook(), new OutboxMutationHook(), _failing,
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

    private static Dictionary<string, object?> As(string tenant) => new() { ["tenant_id"] = tenant, ["roles"] = new[] { "purger" } };

    /// <summary>A row under key K of the table, whose rows a retention rule removes in the given way.</summary>
    private static (string Table, Dictionary<string, object?> Row) RowUnderK(string way, string tenant, string email, bool expired)
    {
        var row = new Dictionary<string, object?> { ["code"] = "K", ["account_id"] = tenant, ["email"] = email };
        switch (way)
        {
            case "retain": return ("vaults", row);
            case "cascade": row["block_id"] = expired ? 2 : 1; return ("units", row);
            default: row["expires_at"] = expired ? LongAgo : Later; return ("rooms", row);
        }
    }

    private async Task HardDeleteAsync(string table, Dictionary<string, object?> caller)
        => (await _mutations.ExecuteAsync(new MutationIntent
        {
            Table = table, Action = MutationIntentAction.Delete, Data = new Dictionary<string, object?> { ["code"] = "K" }, UserContext = caller,
            ModuleArguments = new Dictionary<string, object?> { ["hard_delete"] = true },
        })).AffectedRows.Should().Be(1);

    private async Task InsertBlocksAsync()
    {
        await ExecAsync("INSERT INTO blocks (id, account_id, expires_at) VALUES (1, 'zenith', '2100-01-01 00:00:00')");
        await ExecAsync("INSERT INTO blocks (id, account_id, expires_at) VALUES (2, 'acme', '2000-01-01 00:00:00')");
    }

    private Task<long> DeltasHoldingAsync(string name)
        => CountAsync("change_set_deltas", $"before_image LIKE '%{name}%' OR after_image LIKE '%{name}%'");

    /// <summary>A key names one row after another, and the two can hold different tenants.</summary>
    [Theory]
    [InlineData("ttl", false)]
    [InlineData("retain", false)]
    [InlineData("cascade", false)]
    [InlineData("ttl", true)]
    [InlineData("retain", true)]
    [InlineData("cascade", true)]
    public async Task AnErasure_ClearsTheDeltasOfItsRow_NotThoseOfAnEarlierRowWithAnotherTenant(string way, bool byTheScrub)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        if (way == "cascade")
            await InsertBlocksAsync();
        var (table, earlier) = RowUnderK(way, "zenith", "zoe@example.com", expired: false);
        await WriteAsync(MutationIntentAction.Insert, table, earlier, As("zenith"));
        if (way == "retain")
            await HardDeleteAsync(table, As("zenith"));
        else
            await WriteAsync(MutationIntentAction.Delete, table, new() { ["code"] = "K" }, As("zenith"));
        var deleted = await LatestAsync();
        await WriteAsync(MutationIntentAction.Insert, table, RowUnderK(way, "acme", "ann@example.com", expired: true).Row, As("acme"));
        if (way == "retain")
            await WriteAsync(MutationIntentAction.Delete, table, new() { ["code"] = "K" }, As("acme"));
        else
            await WriteAsync(MutationIntentAction.Update, table, new() { ["code"] = "K", ["email"] = "ann2@example.com", ["version"] = 1 }, As("acme"));
        (await DeltasHoldingAsync("zoe")).Should().Be(2, "control");
        (await DeltasHoldingAsync("ann")).Should().Be(2, "control");

        if (!byTheScrub)
            await PurgeAsync(1);
        else
        {
            // The row went without its deltas: the undo store is of another day than the table and its history.
            await Task.Delay(20);
            var (erased, key) = way == "cascade" ? ("blocks", "{\"id\":2}") : (table, "{\"code\":\"K\"}");
            await ExecAsync(way == "cascade" ? "DELETE FROM blocks WHERE id = 2" : $"DELETE FROM {table}");
            await ExecAsync("INSERT INTO history (entity, entity_id, op, changed_at, account_id) " +
                $"VALUES ('{Schema}.{erased}', '{key}', 'erase', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.ffffff}', 'acme')");
            (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(2);
        }

        (await CountAsync(table, "1=1")).Should().Be(0, "control: the row is gone");
        (await DeltasHoldingAsync("ann")).Should().Be(0, "these are the erased row's");
        (await DeltasHoldingAsync("zoe")).Should().Be(2);
        var undo = await new DeferredUndoEngine(_model, _connections, _mutations).UndoAsync(deleted, As("zenith"));
        undo.Conflicts.Should().BeEmpty();
        (await CountAsync(table, "email = 'zoe@example.com' AND account_id = 'zenith'")).Should().Be(1, "the earlier row's delete can still be undone");
    }

    /// <summary>A tenant is one in any spelling that the tenant column takes for it, and another when its text was changed beyond that.</summary>
    [Theory]
    [InlineData("ACME", true)]
    [InlineData("zenith", false)]
    public async Task APurge_ComparesTheTenantAsItsColumnDoes(string changedTo, bool spelling)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var (table, row) = RowUnderK("ttl", "acme", "ann@example.com", expired: true);
        await WriteAsync(MutationIntentAction.Insert, table, row, As("acme"));
        // A write through the server keeps a row's tenant.
        await ExecAsync($"UPDATE rooms SET account_id = '{changedTo}'");
        await WriteAsync(MutationIntentAction.Update, table, new() { ["code"] = "K", ["email"] = "ann2@example.com", ["version"] = 1 }, As(changedTo));

        await PurgeAsync(1);

        (await DeltasHoldingAsync("ann2")).Should().Be(0, "control: the delta since the change is the row's");
        (await DeltasHoldingAsync("ann@")).Should().Be(spelling && KeysIgnoreCase ? 0 : 1);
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

    [Fact]
    public async Task APurge_ErasesTheRowsThatGoWithItsRow_AtEveryLevel()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertHouseholdsAsync();
        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(2, "control: the deltas held the row");

        await PurgeAsync(1);

        foreach (var table in new[] { "households", "residents", "letters", "flats", "pets" })
            (await CountAsync(table, "1=1")).Should().Be(1, $"{table} keeps the other household's row");
        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("change_set_deltas", "inverse_op = 'erased' AND before_image IS NULL AND after_image IS NULL")).Should().Be(2);
        (await CountAsync("history", $"{Quoted("before")} LIKE '%ann%' OR {Quoted("after")} LIKE '%ann%'")).Should().Be(0);
        foreach (var (table, id) in new[] { ("residents", 10), ("letters", 100), ("pets", 1000) })
        {
            var row = $"entity = '{Schema}.{table}' AND entity_id = '{{\"id\":{id}}}'";
            (await CountAsync("history", row)).Should().Be(1);
            (await CountAsync("history", $"{row} AND op = 'erase'")).Should().Be(1);
        }
        (await CountAsync("history", "op = 'erase' AND account_id = 'acme'")).Should().Be(1, "the resident's entry keeps its tenant");
        (await CountAsync("history", "op = 'erase'")).Should().Be(3);
        (await CountAsync("history", $"{Quoted("after")} LIKE '%bob%'")).Should().Be(3);
        (await CountAsync("change_set_deltas", "inverse_op = 'delete' AND after_image LIKE '%bob%'")).Should().Be(1);
    }

    [Fact]
    public async Task APurge_ErasesRowsOfItsOwnTableThatGoWithItsRow_AlsoInACycle()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(SelfReferencesCascade, "the database refuses a cascade from a table to itself");
        foreach (var (id, sponsor) in new[] { (1, (int?)null), (2, 1), (3, 2), (4, null) })
            await WriteAsync(MutationIntentAction.Insert, "folks", new()
            {
                ["id"] = id, ["sponsor_id"] = sponsor, ["email"] = id == 4 ? "bob@example.com" : "ann@example.com", ["expires_at"] = id == 1 ? LongAgo : Later,
            });
        await ExecAsync("UPDATE folks SET sponsor_id = 3 WHERE id = 1");

        await PurgeAsync(1);

        (await CountAsync("folks", "1=1")).Should().Be(1);
        (await CountAsync("change_set_deltas", "before_image LIKE '%ann%' OR after_image LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("change_set_deltas", "after_image LIKE '%bob%'")).Should().Be(1);
        (await CountAsync("history", $"{Quoted("after")} LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("history", "op = 'erase'")).Should().Be(3);
    }

    [Fact]
    public async Task APurge_FollowsAFixedLengthKeyThatIsShorterThanItsColumn()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO households (id, label, expires_at) VALUES (1, 'h1', '2000-01-01 00:00:00')");
        await ExecAsync("INSERT INTO branches (code, household_id) VALUES ('NY', 1)");
        await WriteAsync(MutationIntentAction.Insert, "staff", new() { ["id"] = 1, ["branch_code"] = "NY", ["name"] = "ann" });

        await PurgeAsync(1);

        (await CountAsync("staff", "1=1")).Should().Be(0, "control: the row went with the branch");
        (await CountAsync("history", "op = 'erase'")).Should().Be(1);
        (await CountAsync("history", $"{Quoted("after")} LIKE '%ann%'")).Should().Be(0);
    }

    [Fact]
    public async Task APurgeThatRollsBack_LeavesTheRowsThatWouldHaveGoneWithItsRow()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertHouseholdsAsync();
        _failing.On = true;

        await PurgeAsync(0);

        (await CountAsync("residents", "1=1")).Should().Be(2);
        (await CountAsync("change_set_deltas", "inverse_op <> 'erased' AND after_image LIKE '%ann%'")).Should().Be(2);
        (await CountAsync("history", "op = 'erase'")).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearRecordedErasures_AlsoClearsRowsThatWentWithAnErasedRow(bool keyIsUsedAgain)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Dictionary<string, object?> Order(int id, string member) => new() { ["id"] = id, ["member_code"] = member, ["email"] = "ann@example.com" };
        await InsertMemberAsync("M1", "ann@example.com");
        await InsertMemberAsync("M2", "bob@example.com");
        foreach (var id in new[] { 1, 2, 3 })
            await WriteAsync(MutationIntentAction.Insert, "orders", Order(id, KeysIgnoreCase ? "m1" : "M1"));
        await WriteAsync(MutationIntentAction.Insert, "parcels", new() { ["id"] = 1, ["order_id"] = 1, ["email"] = "ann@example.com" });
        // Neither of these goes with M1: one is deleted before, the other belongs to M2 by then.
        await WriteAsync(MutationIntentAction.Delete, "orders", new() { ["id"] = 2 });
        await WriteAsync(MutationIntentAction.Update, "orders", new() { ["id"] = 3, ["member_code"] = "M2", ["version"] = 1 });
        await Task.Delay(20);
        await ExecAsync("DELETE FROM members WHERE code = 'M1'");
        await ExecAsync("INSERT INTO history (entity, entity_id, op, changed_at) " +
            $"VALUES ('{Schema}.members', '{{\"code\":\"M1\"}}', 'erase', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.ffffff}')");
        await Task.Delay(20);
        (await CountAsync("orders", "id = 1")).Should().Be(0, "control: the order went with its member");
        if (keyIsUsedAgain)
            await WriteAsync(MutationIntentAction.Insert, "orders", Order(1, "M2"));

        (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(3, "the member, its order and the order's parcel");

        string Of(string table) => $"{Quoted("table")} = '{Schema}.{table}'";
        (await CountAsync("change_set_deltas", $"{Of("parcels")} AND after_image IS NOT NULL")).Should().Be(0);
        (await CountAsync("change_set_deltas", $"{Of("orders")} AND inverse_op = 'erased'")).Should().Be(1);
        (await CountAsync("change_set_deltas", $"{Of("orders")} AND inverse_op <> 'erased'")).Should().Be(keyIsUsedAgain ? 5 : 4);
        (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearRecordedErasures_TellsRowsApartWhoseKeysDifferInLetterCaseOnly(bool otherIsErasedLater)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipWhen(KeysIgnoreCase, "the two keys are one");
        foreach (var (code, email) in new[] { ("M1", "ann@example.com"), ("m1", "bob@example.com") })
        {
            await InsertMemberAsync(code, email);
            await WriteAsync(MutationIntentAction.Insert, "badges", new() { ["member_code"] = code, ["nr"] = 1, ["email"] = email });
        }
        await EraseAsync("M1");
        if (otherIsErasedLater)
        {
            // The key of the badge that went is used again before the other member goes.
            await ExecAsync("INSERT INTO members (code, email, version) VALUES ('M1', 'cat@example.com', 1)");
            await WriteAsync(MutationIntentAction.Insert, "badges", new() { ["member_code"] = "M1", ["nr"] = 1, ["email"] = "cat@example.com" });
            await Task.Delay(20);
            await EraseAsync("m1");
        }

        await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections);

        (await CountAsync("change_set_deltas", "after_image LIKE '%ann%'")).Should().Be(0);
        (await CountAsync("change_set_deltas", "after_image LIKE '%bob%'")).Should().Be(otherIsErasedLater ? 0 : 2);
        (await CountAsync("change_set_deltas", "after_image LIKE '%cat%'")).Should().Be(otherIsErasedLater ? 1 : 0);

        async Task EraseAsync(string code)
        {
            await Task.Delay(20);
            await ExecAsync($"DELETE FROM members WHERE code = '{code}'");
            await ExecAsync("INSERT INTO history (entity, entity_id, op, changed_at) " +
                $"VALUES ('{Schema}.members', '{{\"code\":\"{code}\"}}', 'erase', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.ffffff}')");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task APurgeOfARowWithTenThousandChildren_ErasesThemAll()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        const int children = 10_000;
        await ExecAsync("INSERT INTO households (id, label, expires_at) VALUES (1, 'h1', '2000-01-01 00:00:00')");
        foreach (var ids in Enumerable.Range(1, children).Chunk(500))
        {
            string Rows(Func<int, string> row) => string.Join(",", ids.Select(id => $"({row(id)})"));
            await ExecAsync($"INSERT INTO residents (id, household_id, account_id, email) VALUES {Rows(id => $"{id}, 1, 'acme', 'ann@example.com'")}");
            await ExecAsync($"INSERT INTO change_set_deltas (change_set_id, {Quoted("table")}, pk, op, inverse_op, after_image, created_at) VALUES " +
                Rows(id => $"1, '{Schema}.residents', '{{\"id\":{id}}}', 'insert', 'delete', '{{\"id\":{id},\"email\":\"ann@example.com\",\"account_id\":\"acme\"}}', '2026-01-01 00:00:00'"));
            await ExecAsync($"INSERT INTO history (entity, entity_id, op, changed_at, {Quoted("after")}, account_id) VALUES " +
                Rows(id => $"'{Schema}.residents', '{{\"id\":{id}}}', 'insert', '2026-01-01 00:00:00', '{{\"email\":\"ann@example.com\"}}', 'acme'"));
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await PurgeAsync(1);
        TestContext.Current.TestOutputHelper?.WriteLine($"{GetType().Name}: a purge of a row with {children} children took {clock.ElapsedMilliseconds} ms");

        (await CountAsync("residents", "1=1")).Should().Be(0);
        (await CountAsync("change_set_deltas", "inverse_op = 'erased' AND after_image IS NULL")).Should().Be(children);
        (await CountAsync("history", "op = 'erase'")).Should().Be(children);
        (await CountAsync("history", "op <> 'erase'")).Should().Be(0);
    }

    /// <summary>Two households, ann's expired and bob's not, each with a resident, a letter, a flat and a pet.</summary>
    private async Task InsertHouseholdsAsync()
    {
        var acme = new Dictionary<string, object?> { ["tenant_id"] = "acme" };
        foreach (var (n, name, expires) in new[] { (1, "ann", "2000-01-01 00:00:00"), (2, "bob", "2100-01-01 00:00:00") })
        {
            await ExecAsync($"INSERT INTO households (id, label, expires_at) VALUES ({n}, 'h{n}', '{expires}')");
            await WriteAsync(MutationIntentAction.Insert, "residents", new() { ["id"] = n * 10, ["household_id"] = n, ["account_id"] = "acme", ["email"] = $"{name}@example.com" }, acme);
            await WriteAsync(MutationIntentAction.Insert, "letters", new() { ["id"] = n * 100, ["resident_id"] = n * 10, ["body"] = $"Dear {name}" });
            await ExecAsync($"INSERT INTO flats (household, door) VALUES ('h{n}', {n})");
            await ExecAsync($"INSERT INTO pets (id, door, name) VALUES ({n * 1000}, {n}, '{name}''s cat')");
            // A hidden table takes no write here; its history is from before it was hidden.
            await ExecAsync($"INSERT INTO history (entity, entity_id, op, changed_at, {Quoted("after")}) VALUES ('{Schema}.pets', '{{\"id\":{n * 1000}}}', 'insert', '2026-01-01 00:00:00', '{{\"name\":\"{name}\"}}')");
        }
        await WriteAsync(MutationIntentAction.Update, "residents", new() { ["id"] = 10, ["email"] = "ann2@example.com", ["version"] = 1 }, acme);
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
    protected override bool SelfReferencesCascade => false;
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

    [Fact]
    public async Task TheSchemaRead_ReturnsACascadeIntoAnotherDatabase()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await using var other = await TestDatabases.CreateAsync(TestEngine.MySql, "deferred_erased_other");
        await ExecAsync($"CREATE TABLE {other.Name}.notes (id INT PRIMARY KEY, household_id INT NOT NULL, FOREIGN KEY (household_id) REFERENCES {Schema}.households(id) ON DELETE CASCADE)");
        await ExecAsync($"CREATE TABLE {other.Name}.plain (id INT PRIMARY KEY, household_id INT NOT NULL, FOREIGN KEY (household_id) REFERENCES {Schema}.households(id))");
        await using var connection = new BifrostQL.MySql.MySqlDbConnFactory(_db!.ConnectionString).GetConnection();
        await connection.OpenAsync();

        var schema = await new BifrostQL.MySql.MySqlSchemaReader().ReadSchemaAsync(connection);
        // The two databases are dropped at the same time, which deadlocks while a foreign key links them.
        await ExecAsync($"DROP TABLE {other.Name}.notes, {other.Name}.plain");

        schema.ForeignKeys.Where(key => key.ChildTableSchema == other.Name).Select(key => key.ChildTableName).Should().Equal("notes");
    }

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
