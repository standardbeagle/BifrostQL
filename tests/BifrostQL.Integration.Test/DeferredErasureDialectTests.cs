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
/// A pass that clears a row's <c>clear-columns</c> does the same to its deltas, and takes the values out of its history.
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
    /// <summary>What a text column adds to tell letter cases apart, also as a key.</summary>
    protected virtual string CaseSensitive => "";
    /// <summary>Whether a unique index takes two nulls for the same value.</summary>
    protected virtual bool NullsCollide => false;
    /// <summary>Whether an index can leave rows out.</summary>
    protected virtual bool IndexesFilter => true;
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
            $"CREATE TABLE clients (id INT PRIMARY KEY, account_id {ShortText} NOT NULL, name {ShortText} NOT NULL, email {ShortText} NULL, tier {ShortText} NULL, closed_at {Time} NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            // No token and no audit column: a clear of a row whose columns are empty already changes nothing here.
            $"CREATE TABLE guests (id INT PRIMARY KEY, code CHAR(10) NOT NULL, email {ShortText} NULL, tier {ShortText} NULL, closed_at {Time} NULL)",
            $"CREATE TABLE patrons (id INT PRIMARY KEY, account_id {ShortText} NULL, name {ShortText} NOT NULL, email {ShortText} NULL, tier {ShortText} NULL, closed_at {Time} NULL)",
            $"CREATE TABLE subscribers (id INT PRIMARY KEY, account_id {ShortText} NULL, name {ShortText} NOT NULL, email {ShortText} NULL, tier {ShortText} NULL, closed_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE trials (id INT PRIMARY KEY, account_id {ShortText} NULL, email {ShortText} NULL, closed_at {Time} NULL)",
            $"CREATE TABLE pupils (id INT PRIMARY KEY, account_id {ShortText} NULL, email {ShortText} NULL, deleted_at {Time} NULL, version INT NOT NULL DEFAULT 1)",
            $"CREATE TABLE holders (code {ShortText}{CaseSensitive} PRIMARY KEY, account_id {ShortText} NULL, email {ShortText} NULL, closed_at {Time} NULL)",
            $"CREATE TABLE keepers (code {ShortText} PRIMARY KEY, email {ShortText} NULL, closed_at {Time} NULL)",
            $"CREATE TABLE spots (id INT PRIMARY KEY, account_id {ShortText} NULL, name {ShortText} NOT NULL, email {ShortText} NULL, closed_at {Time} NULL)",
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
            $"{Schema}.clients {{ {deferrable}; hold-events: until-approved; approver-role: manager; emit-events: update; tenant-filter: account_id; soft-delete: deleted_at; clear-columns: name, email; clear-after: 30d after closed_at }}",
            $"{Schema}.guests {{ history: enabled; emit-events: update; clear-columns: code, email; clear-after: 30d after closed_at }}",
            $"{Schema}.patrons {{ history: enabled; policy-actions: read, update[manager], delete[manager]; clear-columns: name, email; clear-after: 30d after closed_at }}",
            $"{Schema}.patrons.email {{ read-requires: manager }}",
            $"{Schema}.subscribers {{ {deferrable}; tenant-filter: account_id; policy-actions: read, update[manager], delete[manager]; clear-columns: name, email; clear-after: 30d after closed_at }}",
            $"{Schema}.subscribers.email {{ read-requires: manager }}",
            $"{Schema}.trials {{ history: enabled; policy-actions: read, update[manager], delete[manager]; ttl: 30d after closed_at }}",
            $"{Schema}.pupils {{ {deferrable}; {retained}; tenant-filter: account_id; policy-actions: read, update[manager], delete[manager] }}",
            $"{Schema}.holders {{ history: enabled; tenant-filter: account_id; clear-columns: email; clear-after: 30d after closed_at }}",
            $"{Schema}.keepers {{ history: enabled; clear-columns: email; clear-after: 30d after closed_at }}",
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
    private const string HoldsAnn = "LIKE '%ann%'";

    private static Dictionary<string, object?> Of(string account) => new() { ["tenant_id"] = account };

    private async Task InsertClientAsync(int id, string account, string name, DateTime? closedAt)
    {
        await WriteAsync(MutationIntentAction.Insert, "clients", new()
        {
            ["id"] = id, ["account_id"] = account, ["name"] = name, ["email"] = $"{name}@example.com", ["tier"] = "gold",
        }, Of(account));
        await WriteAsync(MutationIntentAction.Update, "clients", new()
        {
            ["id"] = id, ["email"] = $"{name}2@example.com", ["tier"] = "silver", ["closed_at"] = closedAt, ["version"] = 1,
        }, Of(account));
    }

    [Fact]
    public async Task AClear_EmptiesTheColumns_AndNoOldValueStaysInTheHistoryOrTheUndoStore()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        await InsertClientAsync(2, "acme", "bob", Later);
        await InsertClientAsync(3, "globex", "annika", LongAgo);
        await WriteAsync(MutationIntentAction.Delete, "clients", new() { ["id"] = 3 }, Of("globex"));
        const string trail = "entity_id = '{\"id\":1}'";
        var (before, after) = (Quoted("before"), Quoted("after"));
        (await CountAsync("history", $"{before} {HoldsAnn} OR {after} {HoldsAnn}")).Should().Be(5, "control: the trails held the values");
        (await CountAsync("change_set_deltas", $"before_image {HoldsAnn} OR after_image {HoldsAnn}")).Should().Be(5, "control: so did the deltas");
        var sets = await CountAsync("change_sets", "1=1");

        (await PassAsync(dryRun: true)).Candidates.Select(c => (c.Mode, c.PrimaryKey[0]?.ToString())).Should()
            .BeEquivalentTo(new[] { (RetentionMode.Clear, "1"), (RetentionMode.Clear, "3") });
        (await CountAsync("clients", "name = '' OR email IS NULL")).Should().Be(0, "a dry run writes nothing");
        (await CountAsync("history", "op = 'clear'")).Should().Be(0);

        var outcome = await PassAsync();

        outcome.Should().BeEquivalentTo(new { RowsCleared = 2, RowsPurged = 0, RowsFailed = 0, SweepsFailed = 0 });
        (await CountAsync("clients", "id = 1 AND name = '' AND email IS NULL AND tier = 'silver' AND account_id = 'acme' AND version = 3")).Should().Be(1);
        (await CountAsync("clients", "id = 3 AND name = '' AND email IS NULL AND deleted_at IS NOT NULL")).Should().Be(1, "a soft-deleted row is cleared too");
        (await CountAsync("clients", "id = 2 AND name = 'bob' AND email = 'bob2@example.com'")).Should().Be(1, "its time has not come");
        (await CountAsync("history", $"{before} {HoldsAnn} OR {after} {HoldsAnn} OR changed_columns {HoldsAnn} OR actor {HoldsAnn}")).Should().Be(0);
        (await CountAsync("change_set_deltas", $"before_image {HoldsAnn} OR after_image {HoldsAnn} OR pk {HoldsAnn}")).Should().Be(0);
        (await CountAsync("history", $"{trail} AND {after} LIKE '%gold%'")).Should().Be(1, "the rest of an entry stays");
        (await CountAsync("history", $"{trail} AND {before} LIKE '%gold%' AND {after} LIKE '%silver%'")).Should().Be(1);
        (await CountAsync("history", $"{trail} AND op = 'clear' AND {before} IS NULL AND {after} IS NULL AND actor IS NULL AND account_id = 'acme' AND changed_columns = '[\"name\",\"email\"]'")).Should().Be(1);
        (await CountAsync("history", "op = 'clear'")).Should().Be(2);
        (await CountAsync("history", $"{after} LIKE '%bob%'")).Should().Be(2, "another row's trail is not touched");
        (await CountAsync("change_set_deltas", "inverse_op <> 'erased' AND after_image LIKE '%bob%'")).Should().Be(2);
        (await CountAsync("change_sets", "1=1")).Should().Be(sets, "a clear cannot be undone, so it records no change set");

        (await CountAsync("outbox", "op = 'update' AND state IS NULL AND change_set_id IS NULL")).Should().Be(2, "the clears' own events wait for no change set");
        (await CountAsync("outbox", "state = 'pending_hold'")).Should().Be(4, "control: the events of the three updates and the soft delete are held");

        (await PassAsync()).RowsCleared.Should().Be(0, "nothing is left to clear");
        (await CountAsync("history", "op = 'clear'")).Should().Be(2);
    }

    [Fact]
    public async Task AValueEnteredAfterAClear_IsClearedAgain()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        (await PassAsync()).RowsCleared.Should().Be(1);
        await WriteAsync(MutationIntentAction.Update, "clients", new() { ["id"] = 1, ["email"] = "ann3@example.com", ["version"] = 3 }, Of("acme"));

        (await PassAsync()).RowsCleared.Should().Be(1);

        (await CountAsync("clients", "email IS NULL")).Should().Be(1);
        (await CountAsync("history", $"{Quoted("before")} {HoldsAnn} OR {Quoted("after")} {HoldsAnn}")).Should().Be(0);
    }

    [Fact]
    public async Task AnUndoAfterAClear_PassesTheRowOver_AndReversesTheOthers()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        await InsertClientAsync(2, "acme", "bob", Later);
        await _mutations.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "clients",
            Actions =
            [
                new(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["tier"] = "bronze", ["version"] = 2 }),
                new(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 2, ["tier"] = "bronze", ["version"] = 2 }),
            ],
            UserContext = Of("acme"),
        });
        var both = await LatestAsync();
        (await PassAsync()).RowsCleared.Should().Be(1);

        var result = await new DeferredUndoEngine(_model, _connections, _mutations).UndoAsync(both, Of("acme"));

        result.UndoneRows.Should().Be(1);
        result.Conflicts.Should().Equal(new DeferredUndoConflict($"{Schema}.clients", "{\"id\":1}", Erased));
        (await CountAsync("clients", "id = 1 AND tier = 'bronze' AND name = '' AND email IS NULL")).Should().Be(1, "the cleared row stays as the clear left it");
        (await CountAsync("clients", "id = 2 AND tier = 'silver' AND name = 'bob'")).Should().Be(1);
    }

    [Fact]
    public async Task AnUndoThatReadItsDeltasBeforeTheClear_DoesNotBringTheValuesBack()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        await ExecAsync("UPDATE clients SET version = 2 WHERE id = 1");
        var update = await LatestAsync();

        var result = await new DeferredUndoEngine(_model, _connections, new BeforeFirstWrite(_mutations, () => PassAsync())).UndoAsync(update, Of("acme"));

        result.UndoneRows.Should().Be(0);
        result.Conflicts.Should().ContainSingle();
        (await CountAsync("clients", "name = '' AND email IS NULL")).Should().Be(1);
        (await CountAsync("history", $"{Quoted("before")} {HoldsAnn} OR {Quoted("after")} {HoldsAnn}")).Should().Be(0);
    }

    [Fact]
    public async Task AClearThatRollsBack_LeavesTheRowItsHistoryAndItsDeltas()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        _failing.On = true;

        var outcome = await PassAsync();

        _failing.On = false;
        outcome.Should().BeEquivalentTo(new { RowsCleared = 0, RowsFailed = 1 });
        (await CountAsync("clients", "name = 'ann' AND email = 'ann2@example.com' AND version = 2")).Should().Be(1);
        (await CountAsync("history", "op = 'clear'")).Should().Be(0);
        (await CountAsync("history", $"{Quoted("before")} {HoldsAnn} OR {Quoted("after")} {HoldsAnn}")).Should().Be(2);
        (await CountAsync("change_set_deltas", $"inverse_op <> 'erased' AND after_image {HoldsAnn}")).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClear_ClearsTheDeltasOfItsRow_NotThoseOfAnEarlierRowWithAnotherTenant(bool byTheScrub)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "globex", "zoe", Later);
        await ExecAsync("DELETE FROM clients");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        (await DeltasHoldingAsync("zoe")).Should().Be(2, "control");
        (await DeltasHoldingAsync("ann")).Should().Be(2, "control");

        if (!byTheScrub)
            (await PassAsync()).RowsCleared.Should().Be(1);
        else
        {
            // The values went without the deltas: the undo store is of another day than the table and its history.
            await ExecAsync("UPDATE clients SET name = '', email = NULL");
            await ExecAsync("INSERT INTO history (entity, entity_id, op, changed_at, account_id) " +
                $"VALUES ('{Schema}.clients', '{{\"id\":1}}', 'clear', '2040-01-01 00:00:00', 'acme')");
            (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(2);
        }

        (await DeltasHoldingAsync("ann")).Should().Be(0, "these are the cleared row's");
        (await DeltasHoldingAsync("zoe")).Should().Be(2);
        if (!byTheScrub)
            (await PassAsync()).RowsCleared.Should().Be(0, "a record with another tenant makes no row due");
    }

    [Fact]
    public async Task ClearRecordedErasures_ClearsWhatIsOlderThanAClear_AndKeepsLaterWrites()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        (await PassAsync()).RowsCleared.Should().Be(1);
        // A store out of line with the history, as a restored backup leaves it.
        await ExecAsync("UPDATE change_set_deltas SET inverse_op = 'update', before_image = '{\"id\":1,\"account_id\":\"acme\",\"name\":\"ann\"}' WHERE inverse_op = 'erased'");
        await ExecAsync("UPDATE history SET changed_at = '2040-01-01 00:00:00' WHERE op = 'clear'");
        await WriteAsync(MutationIntentAction.Update, "clients", new() { ["id"] = 1, ["tier"] = "bronze", ["version"] = 3 }, Of("acme"));
        await ExecAsync($"UPDATE change_set_deltas SET created_at = '2041-01-01 00:00:00' WHERE change_set_id = {await LatestAsync()}");

        (await DeferredErasedRows.ClearRecordedErasuresAsync(_model, _connections)).Should().Be(2);

        (await CountAsync("change_set_deltas", $"before_image {HoldsAnn} OR after_image {HoldsAnn}")).Should().Be(0);
        (await CountAsync("change_set_deltas", "inverse_op <> 'erased' AND after_image LIKE '%bronze%'")).Should().Be(1, "a write after the clear can still be undone");
    }

    [Theory]
    [InlineData("trials", "closed_at", 0)]
    [InlineData("pupils", "deleted_at", 1)]
    public async Task ATableOnlyManagersMayDeleteFrom_IsPurgedAllTheSame(string table, string anchor, int changeSets)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Dictionary<string, object?> As(params string[] roles) => new() { ["user_id"] = "ed", ["tenant_id"] = "acme", ["roles"] = roles };
        await ExecAsync($"INSERT INTO {table} (id, account_id, email) VALUES (1, 'acme', 'ann@example.com')");
        await ExecAsync($"INSERT INTO {table} (id, account_id, email) VALUES (2, 'globex', 'annika@example.com')");
        await ExecAsync($"INSERT INTO {table} (id, account_id, email) VALUES (3, 'acme', 'bob@example.com')");
        await WriteAsync(MutationIntentAction.Update, table,
            table == "trials" ? new() { ["id"] = 1, ["email"] = "ann2@example.com" } : new() { ["id"] = 1, ["email"] = "ann2@example.com", ["version"] = 1 }, As("manager"));
        await ExecAsync($"UPDATE {table} SET {anchor} = '2000-01-01 00:00:00' WHERE id < 3");
        (await HeldOfAnnAsync()).Should().Be((1, changeSets), "control: the records held the row");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsPurged = 2, RowsFailed = 0, SweepsFailed = 0 });

        (await CountAsync(table, "id = 3")).Should().Be(1, "it has not expired");
        (await CountAsync(table, "1=1")).Should().Be(1);
        (await HeldOfAnnAsync()).Should().Be((0, 0));
        (await CountAsync("history", "op = 'erase' AND actor IS NULL")).Should().Be(2);
        foreach (var (roles, hard) in new[] { (new[] { "clerk" }, false), (new[] { "purger" }, true) })
            (await FluentActions.Awaiting(() => _mutations.ExecuteAsync(new MutationIntent
            {
                Table = table, Action = MutationIntentAction.Delete, Data = new Dictionary<string, object?> { ["id"] = 3 }, UserContext = As(roles),
                ModuleArguments = hard ? new Dictionary<string, object?> { [SoftDeleteModuleApi.HardDeleteKey] = true } : new Dictionary<string, object?>(),
            })).Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await CountAsync(table, "id = 3")).Should().Be(1);
    }

    [Fact]
    public async Task AClear_LeavesTheHistoryOfARowWhoseKeyDiffersInCaseOnly()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        foreach (var (code, account, name, closedAt) in new[] { ("M1", "acme", "ann", LongAgo), ("m1", "globex", "bob", LongAgo), ("m2", "globex", "bob", Later), ("M2", "acme", "ann", LongAgo) })
            await WriteAsync(MutationIntentAction.Insert, "holders", new() { ["code"] = code, ["account_id"] = account, ["email"] = $"{name}@example.com", ["closed_at"] = closedAt }, Of(account));
        await ExecAsync("UPDATE holders SET closed_at = '2100-01-01 00:00:00' WHERE email LIKE 'bob%'");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0 });

        (await HeldOfAnnAsync()).History.Should().Be(0);
        (await CountAsync("holders", "email = 'bob@example.com'")).Should().Be(2);
        (await CountAsync("history", $"{Quoted("after")} LIKE '%bob%' AND account_id = 'globex'")).Should().Be(2, "another tenant's row keeps its trail");
        (await PassAsync()).RowsCleared.Should().Be(0, "what another row's trail holds makes no row due");
        (await CountAsync("history", "op = 'clear'")).Should().Be(2);
    }

    [Fact]
    public async Task AnEntryThatSpellsItsRowsKeyOtherwise_IsClearedToo()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(KeysIgnoreCase, "a key finds its row in its own letter case only");
        await WriteAsync(MutationIntentAction.Insert, "keepers", new() { ["code"] = "M1", ["email"] = "ann@example.com", ["closed_at"] = LongAgo });
        await ExecAsync("UPDATE keepers SET email = NULL");
        await ExecAsync("UPDATE history SET entity_id = '{\"code\":\"m1\"}'");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 0 });

        (await HeldOfAnnAsync()).History.Should().Be(0);
        (await PassAsync()).RowsCleared.Should().Be(0);
    }

    [Theory]
    [InlineData("\U0001F600")]
    [InlineData("\u200B")]
    [InlineData("\u2728")]
    public async Task AValueOfCharactersWithoutWeight_IsClearedToo(string name)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // Written past the engine, so no history makes the row due.
        await using (var connection = _connections.GetConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO patrons (id, name, closed_at) VALUES (1, @name, '2000-01-01 00:00:00')";
            var parameter = command.CreateParameter();
            (parameter.ParameterName, parameter.Value) = ("@name", name);
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync();
        }

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 0 });

        (await ScalarAsync("SELECT name FROM patrons")).Should().Be("");
        (await PassAsync()).RowsCleared.Should().Be(0);
    }

    [Fact]
    public async Task TwoHostsInOnePass_ClearARowOnce()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO guests (id, code, email, closed_at) VALUES (1, 'ann', 'ann@example.com', '2000-01-01 00:00:00')");
        RetentionPurgeOutcome? other = null;

        var outcome = await PassAsync(writer: new BeforeFirstWrite(_mutations, async () => other = await PassAsync()));

        other!.Value.RowsCleared.Should().Be(1, "control: the other host cleared the row in between");
        outcome.Should().BeEquivalentTo(new { RowsCleared = 0, RowsFailed = 0 });
        (await CountAsync("history", "op = 'clear'")).Should().Be(1);
        (await CountAsync("outbox", "op = 'update'")).Should().Be(1);
    }

    /// <summary>
    /// Model load against the engine itself: what it refuses fails for the second row, and what it accepts
    /// clears every row.
    /// </summary>
    [Theory]
    [InlineData("email", "spots (email)", "email")]
    [InlineData("email", "spots (account_id, email)", "email")]
    [InlineData("email", "spots (id, email)", null)]
    [InlineData("email", "spots (email) WHERE email IS NOT NULL", null)]
    [InlineData("email", "spots (account_id, email) WHERE account_id IS NOT NULL", "email")]
    [InlineData("name", "spots (name)", "always")]
    [InlineData("name", "spots (account_id, name)", "always")]
    [InlineData("name", "spots (id, name)", null)]
    [InlineData("name, email", "spots (name, email)", "email")]
    public async Task AUniqueIndex_RefusesLoad_WhereItLetsOneRowOnlyBeCleared(string columns, string index, string? refused)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Assert.SkipUnless(IndexesFilter || !index.Contains("WHERE"), "no filtered indexes");
        await AssertUniqueIndexAsync(columns, index, refused == "always" || (refused is not null && NullsCollide));
    }

    protected async Task AssertUniqueIndexAsync(string columns, string index, bool refused)
    {
        await ExecAsync($"CREATE UNIQUE INDEX spots_once ON {index}");
        foreach (var n in new[] { 1, 2 })
            await ExecAsync($"INSERT INTO spots (id, account_id, name, email, closed_at) VALUES ({n}, 'acme', 'n{n}', 'e{n}', '2000-01-01 00:00:00')");
        var load = () => new DbModelLoader(_connections, new MetadataLoader(
            new[] { $"{Schema}.spots {{ clear-columns: {columns}; clear-after: 30d after closed_at }}" })).LoadAsync();
        var clearAll = () => ExecAsync("UPDATE spots SET " + string.Join(", ", columns.Split(", ").Select(c => c == "name" ? "name = ''" : "email = NULL")));

        if (refused)
        {
            (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("must be unique").And.Contain("spots_once");
            await clearAll.Should().ThrowAsync<System.Data.Common.DbException>("the database refuses it too");
            return;
        }
        _model = await load();
        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0 });
    }

    /// <summary>Only managers read the email and change a row: the rule is about callers, and the clear has none.</summary>
    [Theory]
    [InlineData("patrons", 0)]
    [InlineData("subscribers", 1)]
    public async Task ATableOnlyManagersMayChange_IsClearedAllTheSame(string table, int changeSets)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        Dictionary<string, object?> As(params string[] roles) => new() { ["user_id"] = "ed", ["tenant_id"] = "acme", ["roles"] = roles };
        Task ChangeAsync(Dictionary<string, object?> caller, int version) => WriteAsync(MutationIntentAction.Update, table,
            table == "patrons" ? new() { ["id"] = 1, ["email"] = "ann2@example.com" } : new() { ["id"] = 1, ["email"] = "ann2@example.com", ["version"] = version }, caller);
        await ExecAsync($"INSERT INTO {table} (id, account_id, name, email, tier, closed_at) VALUES (1, 'acme', 'ann', 'ann@example.com', 'gold', '2000-01-01 00:00:00')");
        await ExecAsync($"INSERT INTO {table} (id, account_id, name, email, tier, closed_at) VALUES (2, 'globex', 'annika', 'annika@example.com', 'gold', '2000-01-01 00:00:00')");
        await ChangeAsync(As("manager"), version: 1);
        (await HeldOfAnnAsync()).Should().Be((1, changeSets), "control: the records held the values");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0, SweepsFailed = 0 });

        (await CountAsync(table, "name = '' AND email IS NULL AND tier = 'gold' AND closed_at IS NOT NULL")).Should().Be(2);
        (await HeldOfAnnAsync()).Should().Be((0, 0));
        (await CountAsync("history", "op = 'clear' AND actor IS NULL")).Should().Be(2);
        (await CountAsync("history", "op = 'clear' AND account_id = 'globex'")).Should().Be(changeSets, "the entry is its own tenant's, where there are tenants");
        (await PassAsync()).RowsCleared.Should().Be(0, "nothing is left to clear");
        (await FluentActions.Awaiting(() => ChangeAsync(As("clerk"), version: 3)).Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode, "a caller without the role is refused as before");
    }

    /// <summary>How many stored texts still name ann.</summary>
    private async Task<(long History, long UndoStore)> HeldOfAnnAsync() => (
        await CountAsync("history", $"{Quoted("before")} {HoldsAnn} OR {Quoted("after")} {HoldsAnn}"),
        await CountAsync("change_set_deltas", $"before_image {HoldsAnn} OR after_image {HoldsAnn}"));

    private Task EmptyByHandAsync(int id, string account, int version)
        => WriteAsync(MutationIntentAction.Update, "clients", new() { ["id"] = id, ["name"] = "", ["email"] = null, ["version"] = version }, Of(account));

    [Fact]
    public async Task ARowEmptiedByHandBeforeItsTime_LosesItsHistoryAndUndoRecordsOnceItComes()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", Later);
        await EmptyByHandAsync(1, "acme", version: 2);

        (await PassAsync()).RowsCleared.Should().Be(0, "its time has not come");
        (await HeldOfAnnAsync()).Should().Be((3L, 3L), "control: the trail and the undo records hold what the row no longer does");

        await ExecAsync("UPDATE clients SET closed_at = '2000-01-01 00:00:00' WHERE id = 1");
        (await PassAsync(dryRun: true)).Candidates.Select(c => (c.Mode, c.PrimaryKey[0]?.ToString())).Should().Equal((RetentionMode.Clear, "1"));
        (await HeldOfAnnAsync()).Should().Be((3L, 3L), "a dry run writes nothing");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 0, SweepsFailed = 0 });

        (await HeldOfAnnAsync()).Should().Be((0L, 0L));
        (await CountAsync("history", "op = 'clear' AND account_id = 'acme' AND actor IS NULL AND changed_columns = '[\"name\",\"email\"]'")).Should().Be(1);

        (await PassAsync()).RowsCleared.Should().Be(0, "nothing is left to clear");
        (await PassAsync(dryRun: true)).Candidates.Should().BeEmpty();

        // Its images hold empty text and null under the cleared columns.
        await WriteAsync(MutationIntentAction.Update, "clients", new() { ["id"] = 1, ["tier"] = "bronze", ["version"] = 4 }, Of("acme"));
        (await CountAsync("history", $"{Quoted("after")} LIKE '%email%' AND {Quoted("after")} LIKE '%bronze%'")).Should().Be(1, "control: the new entry names the column");
        (await PassAsync()).RowsCleared.Should().Be(0, "an ordinary update does not make the row due again");
        (await CountAsync("history", "op = 'clear'")).Should().Be(1);
    }

    [Fact]
    public async Task ARowEmptiedByHandAfterAClear_IsClearedAgain()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "bob", LongAgo);
        (await PassAsync()).RowsCleared.Should().Be(1);
        await WriteAsync(MutationIntentAction.Update, "clients", new() { ["id"] = 1, ["email"] = "ann@example.com", ["version"] = 3 }, Of("acme"));
        await EmptyByHandAsync(1, "acme", version: 4);
        (await HeldOfAnnAsync()).Should().Be((2L, 2L), "control");

        (await PassAsync()).RowsCleared.Should().Be(1);

        (await HeldOfAnnAsync()).Should().Be((0L, 0L));
        (await PassAsync()).RowsCleared.Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AValueThatOnlyOneStoreStillHolds_MakesTheRowDue(bool undoStore)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        await EmptyByHandAsync(1, "acme", version: 2);
        await ExecAsync(undoStore ? "DELETE FROM history" : "DELETE FROM change_set_deltas");
        (await HeldOfAnnAsync()).Should().Be(undoStore ? (0L, 3L) : (3L, 0L), "control");

        (await PassAsync()).RowsCleared.Should().Be(1);

        (await HeldOfAnnAsync()).Should().Be((0L, 0L));
        (await PassAsync()).RowsCleared.Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(1);
    }

    [Fact]
    public async Task RowsEmptiedByHand_AreClearedInTheirOwnTenant_AndOnlyTheRowsThatAreDue()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await InsertClientAsync(1, "acme", "ann", LongAgo);
        await EmptyByHandAsync(1, "acme", version: 2);
        await InsertClientAsync(2, "globex", "annika", LongAgo);
        await EmptyByHandAsync(2, "globex", version: 2);
        // A row that holds its values is cleared in the same pass, by its own sweep and once.
        await InsertClientAsync(3, "globex", "anna", LongAgo);
        await InsertClientAsync(4, "globex", "bob", Later);
        await EmptyByHandAsync(4, "globex", version: 2);

        var dryRun = await PassAsync(dryRun: true);
        dryRun.Candidates.Select(c => (c.Tenant?.ToString(), c.PrimaryKey[0]?.ToString())).Should()
            .BeEquivalentTo(new[] { ("acme", "1"), ("globex", "2"), ("globex", "3") });
        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 3, RowsFailed = 0 });

        (await HeldOfAnnAsync()).Should().Be((0L, 0L));
        (await CountAsync("history", "op = 'clear'")).Should().Be(3);
        (await CountAsync("history", "op = 'clear' AND account_id = 'acme' AND entity_id = '{\"id\":1}'")).Should().Be(1);
        (await CountAsync("history", "op = 'clear' AND account_id = 'globex'")).Should().Be(2);
        (await CountAsync("history", $"{Quoted("before")} LIKE '%bob%' OR {Quoted("after")} LIKE '%bob%'")).Should().Be(3, "the other tenant's row that is not due keeps its trail");
        (await CountAsync("change_set_deltas", "before_image LIKE '%bob%' OR after_image LIKE '%bob%'")).Should().Be(3);
    }

    [Fact]
    public Task AClearOfEmptyColumns_ThatChangesNoValue_IsAnnouncedAsAnOrdinaryUpdateWouldBe() => ClearEmptyGuestAsync(eventsOfANoOp: 1);

    /// <summary>A clear of a row that no column of which changes, beside an ordinary update that changes nothing.</summary>
    protected async Task ClearEmptyGuestAsync(int eventsOfANoOp, IDbConnFactory? connections = null)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        _connections = connections ?? _connections;
        await ExecAsync("INSERT INTO guests (id, code, email, tier, closed_at) VALUES (1, '', NULL, 'gold', '2000-01-01 00:00:00')");
        await ExecAsync($"INSERT INTO history (entity, entity_id, op, changed_at, {Quoted("after")}) VALUES ('{Schema}.guests', '{{\"id\":1}}', 'insert', '2026-01-01 00:00:00', '{{\"id\":1,\"code\":\"ann\",\"tier\":\"gold\"}}')");
        Task Ordinary() => _mutations.ExecuteAsync(new MutationIntent
        {
            Table = "guests", Action = MutationIntentAction.Update, Data = new Dictionary<string, object?> { ["id"] = 1, ["tier"] = "gold" }, UserContext = Nobody,
        });
        await Ordinary();
        (await CountAsync("outbox", "op = 'update'")).Should().Be(eventsOfANoOp, "control: what an ordinary update that changes nothing emits");

        (await PassAsync()).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 0 });

        (await CountAsync("outbox", "op = 'update'")).Should().Be(2 * eventsOfANoOp);
        (await HeldOfAnnAsync()).History.Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(1);
        // A fixed-length column pads the empty text with blanks, in the images too.
        await ExecAsync("UPDATE guests SET tier = 'silver' WHERE id = 1");
        await Ordinary();
        (await CountAsync("history", $"op = 'update' AND {Quoted("after")} LIKE '%code%'")).Should().BePositive("control: the entry names the column");
        (await PassAsync()).RowsCleared.Should().Be(0);
    }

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

    protected async Task PurgeAsync(int rows) => (await PassAsync()).RowsPurged.Should().Be(rows);

    private async Task<RetentionPurgeOutcome> PassAsync(bool dryRun = false, IMutationIntentExecutor? writer = null)
    {
        var reader = new QueryIntentExecutor(_endpoints, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = [new TenantFilterTransformer(), new PolicyFilterTransformer(), new SoftDeleteFilterTransformer()],
        }));
        var engine = new RetentionPurgeEngine(reader, writer ?? _mutations, _endpoints, clock: () => Now);
        return await engine.PurgeOnceAsync(_model, _connections, EndpointPath, CancellationToken.None, dryRun);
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

    /// <summary>Runs <paramref name="first"/> once an undo or a pass has read and is about to write.</summary>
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

    [Fact]
    public async Task AUniqueIndexThatTakesNullsForTheSameValue_RefusesLoad()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await AssertUniqueIndexAsync("email", "spots (email) NULLS NOT DISTINCT", refused: true);
    }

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
    protected override string CaseSensitive => " COLLATE Latin1_General_CS_AS";
    protected override bool NullsCollide => true;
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
    protected override string CaseSensitive => " COLLATE utf8mb4_0900_as_cs";
    protected override bool IndexesFilter => false;
    protected override string Literal(string text) => text.Replace("\\", "\\\\");
    protected override string Text => "LONGTEXT";
    protected override string ShortText => "VARCHAR(200)";
    protected override string Time => "DATETIME(6)";
    protected override string Identity => "INT AUTO_INCREMENT PRIMARY KEY";
    protected override string Quoted(string name) => $"`{name}`";

    [Fact]
    public Task AClearOfEmptyColumns_WhereTheConnectionCountsChangedRowsOnly()
        => ClearEmptyGuestAsync(eventsOfANoOp: 0, Available ? new BifrostQL.MySql.MySqlDbConnFactory($"{_db!.ConnectionString};UseAffectedRows=true") : null);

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
