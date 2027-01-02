using System.Reflection;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The <c>clear-after</c> pass, and the purges, beside the table's other rules. A rule that judges the caller is
/// asked for neither; any other rule either lets the clear through or refuses the row, which is counted and
/// logged and leaves it and its history as they were.
/// The deferred store and the four engines are <c>DeferredErasureDialectTests</c>.
/// </summary>
public sealed class ClearColumnsTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Clear = "history: enabled; clear-columns: name, email; clear-after: 30d after closed_at";
    private static readonly DateTime Now = new(2050, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _connString = $"Data Source=bifrost_clear_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly LogLines _log = new();
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private IDbConnFactory _connections = null!;
    private MutationIntentExecutor _writer = null!;
    private QueryIntentExecutor _reader = null!;
    private PathCache<Inputs> _endpoints = null!;
    private readonly SetsOff _setsOff = new();
    private EnvelopeKeyManager _keys = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await ExecAsync(
            """
            CREATE TABLE clients (
                id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NULL, tier TEXT NULL,
                ssn TEXT NOT NULL DEFAULT '', ssn_index TEXT NULL,
                status TEXT NOT NULL DEFAULT 'open', owner TEXT NULL,
                changed_at DATETIME NULL, changed_by TEXT NULL,
                version INTEGER NULL DEFAULT 1, closed_at DATETIME NULL, deleted_at DATETIME NULL);
            CREATE TABLE history (
                id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL,
                changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL, owner TEXT NULL);
            CREATE TABLE outbox (
                id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL,
                created_at TEXT NOT NULL DEFAULT (datetime('now')), dispatched_at TEXT NULL,
                attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0);
            INSERT INTO clients (id, name, email, tier, owner, closed_at) VALUES
                (1, 'ann', 'ann@example.com', 'gold', 'ed', '2000-01-01'),
                (2, 'bob', 'bob@example.com', 'gold', 'ed', '2000-01-01'),
                (3, 'cat', 'cat@example.com', 'gold', 'ed', NULL);
            INSERT INTO history (entity, entity_id, op, actor, changed_at, before, after, changed_columns) VALUES
                ('main.clients', '{"id":1}', 'update', 'u1', '2000-01-01',
                 '{"id":1,"NAME":"anna","email":null,"tier":"silver","limit":12.50}', '{"id":1,"name":"ann","email":"ann@example.com","tier":"gold","limit":12.50}', '["name","email","tier"]'),
                ('main.clients', '{"id":2}', 'insert', 'u1', '2000-01-01', NULL, '{"id":2,"name":"bob"}', '["id","name"]');
            """);
        var root = new byte[FieldCipher.KeySize];
        Array.Fill(root, (byte)7);
        _keys = new EnvelopeKeyManager(new ConfigRootKeyProvider(root), new InMemoryDataEncryptionKeyStore());
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<RetentionPurgeEngine> EngineAsync(
        string rule, Func<MutationIntentExecutor, IMutationIntentExecutor>? writer = null, int batchSize = 100, int maxRows = 100,
        IHistoryWriter[]? historyWriters = null, params string[] moreRules)
    {
        _connections = new SqliteDbConnFactory(_connString);
        _model = await new DbModelLoader(_connections, new MetadataLoader(
            [":root { history-table: main.history; outbox-table: main.outbox; user-audit-key: user_id }", $"main.clients {{ {rule} }}", .. moreRules])).LoadAsync();
        var endpoints = _endpoints = new PathCache<Inputs>();
        endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["dbSchema"] = DbSchema.FromModel(_model), ["connFactory"] = _connections,
        })));
        var history = new HistoryMutationHook(historyWriters ?? []);
        var services = new ServiceCollection()
            .AddSingleton(_keys)
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { history, new OutboxMutationHook(), _setsOff }))
            .BuildServiceProvider();
        _writer = new MutationIntentExecutor(endpoints, new MutationTransformersWrap
        {
            Transformers =
            [
                new PolicyMutationTransformer(), new TenantMutationTransformer(), new AutoFilterMutationTransformer(), new SoftDeleteMutationTransformer(), new AuditMutationTransformer(),
                new StateMachineMutationTransformer(), new ConcurrencyMutationTransformer(), new EncryptOnWriteMutationTransformer(),
            ],
        }, services);
        _reader = new QueryIntentExecutor(endpoints, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = [new TenantFilterTransformer(), new AutoFilterTransformer(), new PolicyFilterTransformer(), new SoftDeleteFilterTransformer(), new EncryptedColumnReadGuard(), new BlindIndexColumnGuard()],
        }));
        return new RetentionPurgeEngine(_reader, writer?.Invoke(_writer) ?? _writer, endpoints, () => Now, _log, batchSize: batchSize, maxRowsPerPass: maxRows);
    }

    private static Task<RetentionPurgeOutcome> PassAsync(RetentionPurgeEngine engine) => engine.PurgeEndpointsOnceAsync(CancellationToken.None);

    private async Task ExecAsync(string sql) => await ScalarAsync(sql);

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var command = _keepAlive.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task<long> CountAsync(string table, string where = "1=1")
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"));

    private Task<long> ClearedAsync(string and = "1=1") => CountAsync("clients", $"name = '' AND email IS NULL AND {and}");

    private async Task ShouldHaveRefusedAsync(RetentionPurgeOutcome outcome)
    {
        outcome.RowsCleared.Should().Be(0);
        (outcome.RowsFailed + outcome.SweepsFailed).Should().BePositive("a refusal is reported, not passed over in silence");
        _log.Lines.Should().NotBeEmpty();
        (await ClearedAsync()).Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(0);
        (await CountAsync("history", "before LIKE '%anna%' AND after LIKE '%ann@example.com%'")).Should().Be(1, "a refused clear leaves the trail whole");
    }

    [Fact]
    public async Task TheTrail_KeepsEverythingButTheClearedColumns()
    {
        (await PassAsync(await EngineAsync(Clear))).RowsCleared.Should().Be(2);

        (await ScalarAsync("SELECT before FROM history WHERE id = 1")).Should().Be("{\"id\":1,\"tier\":\"silver\",\"limit\":12.50}", "a name in other case is the same column");
        (await ScalarAsync("SELECT after FROM history WHERE id = 1")).Should().Be("{\"id\":1,\"tier\":\"gold\",\"limit\":12.50}");
        (await CountAsync("history", "id = 1 AND op = 'update' AND actor = 'u1' AND changed_columns = '[\"name\",\"email\",\"tier\"]'")).Should().Be(1);
        (await CountAsync("history", "op = 'clear' AND before IS NULL AND after IS NULL AND actor IS NULL AND changed_columns = '[\"name\",\"email\"]'")).Should().Be(2);
        (await ClearedAsync("tier = 'gold' AND closed_at IS NOT NULL")).Should().Be(2);
        (await CountAsync("clients", "id = 3 AND name = 'cat'")).Should().Be(1, "a null anchor is never past the window");
    }

    [Fact]
    public async Task ATableThatRecordsOnlyInserts_LosesTheValuesFromItsTrailToo()
    {
        (await PassAsync(await EngineAsync(Clear.Replace("history: enabled", "history: insert")))).RowsCleared.Should().Be(2);

        (await CountAsync("history", "before LIKE '%ann%' OR after LIKE '%ann%' OR after LIKE '%bob%'")).Should().Be(0);
    }

    [Fact]
    public async Task AnEntryThatIsNoJsonObject_RefusesTheRow_AndTheNextOneIsCleared()
    {
        await ExecAsync("UPDATE history SET before = 'ann was here' WHERE id = 1");

        var outcome = await PassAsync(await EngineAsync(Clear));

        outcome.Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 1 });
        (await CountAsync("clients", "id = 1 AND name = 'ann'")).Should().Be(1);
        (await ClearedAsync("id = 2")).Should().Be(1);
    }

    [Fact]
    public async Task ARowTheDatabaseRefuses_DoesNotStopThePass()
    {
        await ExecAsync("CREATE TRIGGER keep_ann BEFORE UPDATE ON clients WHEN old.id = 1 BEGIN SELECT RAISE(ABORT, 'legal hold'); END");

        var outcome = await PassAsync(await EngineAsync(Clear));

        outcome.Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 1 });
        (await ClearedAsync("id = 2")).Should().Be(1);
        _log.Lines.Should().ContainSingle(line => line.Contains("Retention Clear purge could not clear a row of 'main.clients'"));
    }

    [Fact]
    public async Task ABacklog_IsClearedOverSeveralPasses()
    {
        await ExecAsync("INSERT INTO clients (id, name, closed_at) VALUES (4, 'dan', '2000-01-01'), (5, 'eve', '2000-01-01'), (6, 'fay', '2000-01-01')");
        var engine = await EngineAsync(Clear, batchSize: 2, maxRows: 3);

        (await PassAsync(engine)).RowsCleared.Should().Be(3);
        (await PassAsync(engine)).RowsCleared.Should().Be(2);
        (await PassAsync(engine)).RowsCleared.Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(5);
    }

    private const string EmptyBothRows = "UPDATE clients SET name = '', email = NULL WHERE id IN (1, 2)";

    [Fact]
    public async Task RowsEmptiedByHand_LoseTheirTrailsOverSeveralPasses_ThatResume()
    {
        // Row 0 was never recorded, and 4 to 6 hold nothing: looked up, they use up the pass as the others do.
        await ExecAsync(EmptyBothRows);
        await ExecAsync("INSERT INTO clients (id, name, closed_at) VALUES (-1, '', '2000-01-01'), (0, '', '2000-01-01'), (4, '', '2000-01-01')");
        await ExecAsync("""INSERT INTO history (entity, entity_id, op, changed_at, after) VALUES ('main.clients', '{"id":4}', 'insert', '2000-01-01', '{"id":4,"name":"dan"}')""");
        var engine = await EngineAsync(Clear, batchSize: 2, maxRows: 3);

        (await PassAsync(engine)).RowsCleared.Should().Be(1, "the pass looked up -1, 0 and 1");
        (await PassAsync(engine)).RowsCleared.Should().Be(2, "the next one starts behind them");
        (await PassAsync(engine)).RowsCleared.Should().Be(0);
        (await CountAsync("history", "before LIKE '%ann%' OR after LIKE '%ann%' OR after LIKE '%bob%' OR after LIKE '%dan%'")).Should().Be(0);
        (await CountAsync("history", "op = 'clear'")).Should().Be(3);
    }

    [Fact]
    public async Task ARowThatHoldsAValue_DoesNotWaitBehindEmptyOnes()
    {
        await ExecAsync(EmptyBothRows);
        await ExecAsync("INSERT INTO clients (id, name, closed_at) VALUES (4, 'dan', '2000-01-01')");

        (await PassAsync(await EngineAsync(Clear, batchSize: 1, maxRows: 1))).RowsCleared.Should().Be(2, "row 4 and the first empty one");

        (await ClearedAsync("id = 4")).Should().Be(1);
    }

    [Fact]
    public async Task AnUnreadableEntryOfAnEmptyRow_RefusesThatRow_AndTheNextOneIsCleared()
    {
        await ExecAsync(EmptyBothRows);
        await ExecAsync("UPDATE history SET before = 'ann was here' WHERE id = 1");

        (await PassAsync(await EngineAsync(Clear))).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 1, SweepsFailed = 0 });

        (await CountAsync("history", "op = 'clear' AND entity_id = '{\"id\":2}'")).Should().Be(1);
    }

    [Theory]
    [InlineData("history: enabled", 2)]
    [InlineData("history: insert", 2)]
    [InlineData("history: enabled; history-writer: ledger", 0)]
    [InlineData("", 0)]
    public async Task OnlyAHistoryOfTheBuiltInWriter_IsAskedAboutEmptyRows(string history, int cleared)
    {
        await ExecAsync(EmptyBothRows);
        var writer = new ClearingWriter();

        (await PassAsync(await EngineAsync(Clear.Replace("history: enabled", history), historyWriters: [writer])))
            .Should().BeEquivalentTo(new { RowsCleared = cleared, RowsFailed = 0, SweepsFailed = 0 });

        writer.Cleared.Should().BeEmpty();
    }

    [Fact]
    public async Task ARowReopenedAfterTheRead_IsLeftAlone()
    {
        var engine = await EngineAsync(Clear, writer => new BeforeEachWrite(writer, () => ExecAsync("UPDATE clients SET closed_at = NULL WHERE id = 1")));

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsCleared = 1, RowsFailed = 0 });

        (await CountAsync("clients", "id = 1 AND name = 'ann'")).Should().Be(1);
        (await CountAsync("history", "entity_id = '{\"id\":1}' AND after LIKE '%ann%'")).Should().Be(1);
    }

    [Fact]
    public async Task AConcurrencyToken_IsSentAndMoved_AlsoInARowThatHoldsNoVersionYet()
    {
        await ExecAsync("UPDATE clients SET version = 7 WHERE id = 1; UPDATE clients SET version = NULL WHERE id = 2");

        var outcome = await PassAsync(await EngineAsync($"concurrency-token: version; {Clear}"));

        outcome.Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0 });
        (await ClearedAsync("id = 1 AND version = 8")).Should().Be(1);
        (await ClearedAsync("id = 2 AND version = 1")).Should().Be(1);
    }

    [Fact]
    public async Task ARowChangedAfterTheRead_IsRefusedByItsToken()
    {
        var engine = await EngineAsync($"concurrency-token: version; {Clear}",
            writer => new BeforeEachWrite(writer, () => ExecAsync("UPDATE clients SET tier = 'x', version = 9 WHERE id = 1")));

        (await PassAsync(engine)).RowsCleared.Should().Be(1);

        (await CountAsync("clients", "id = 1 AND name = 'ann' AND version = 9")).Should().Be(1, "the next pass reads the new version");
    }

    [Fact]
    public async Task AStateMachine_LetsTheClearThrough_InAnyState()
    {
        await ExecAsync("UPDATE clients SET status = 'done' WHERE id = 1");

        var outcome = await PassAsync(await EngineAsync(
            $"state-column: status; initial-state: open; states: open,done; transitions: open->done[boss]; {Clear}"));

        outcome.Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0 });
        (await ClearedAsync("status = 'done'")).Should().Be(1);
    }

    [Fact]
    public async Task AuditColumns_GetTheTimeAndNoUser()
    {
        await ExecAsync("UPDATE clients SET changed_by = 'ed', changed_at = '2000-01-01'");

        (await PassAsync(await EngineAsync(Clear, moreRules:
        [
            "main.clients.changed_at { populate: updated-on }", "main.clients.changed_by { populate: updated-by }",
        ]))).RowsCleared.Should().Be(2);

        (await ClearedAsync("changed_by IS NULL AND changed_at > '2020-01-01'")).Should().Be(2);
    }

    private const string NoHistory = "clear-columns: name, email; clear-after: 30d after closed_at";

    // Each rule refuses a caller who holds nothing the read, the update or both, which is the control: without
    // the exemption the pass would meet the same refusal. A row scope and a link-read load beside no history.
    [Theory]
    [InlineData("policy-actions: read, update[manager], delete[manager]", Clear, false, true, "email { read-requires: manager }")]
    [InlineData("policy-actions: read[manager], update[manager]", Clear, true, true)]
    [InlineData("policy-actions: read", Clear, false, true)]
    [InlineData("policy-actions: create", Clear, true, true)]
    [InlineData("policy-actions: read,update; policy-write-deny: version; concurrency-token: version", Clear, false, true)]
    [InlineData("policy-actions: read,update; concurrency-token: version", Clear, false, true, "version { write-requires: manager }")]
    [InlineData("policy-actions: read,update; policy-self-deny: version; policy-self-column: owner; concurrency-token: version", Clear, false, true)]
    [InlineData("policy-actions: read,update; policy-read-deny: id,closed_at", Clear, true, false)]
    [InlineData("policy-actions: read,update; deny-mode: refuse", Clear, true, false, "closed_at { read-requires: manager }")]
    [InlineData("policy-actions: read,update; policy-write-scope: owner = {user_id}", Clear, false, true)]
    [InlineData("policy-actions: read,update; policy-row-scope: owner = {user_id}", NoHistory, true, true)]
    [InlineData("auto-filter: owner:user_id", Clear, true, true)]
    [InlineData("link-read: owner", NoHistory, true, true)]
    public async Task ARuleAboutTheCaller_RefusesTheCaller_AndNotTheClear(
        string rule, string clear, bool refusesTheRead, bool refusesTheUpdate, string? columnRule = null)
    {
        var engine = await EngineAsync($"{rule}; {clear}", moreRules: columnRule is null ? [] : [$"main.clients.{columnRule}"]);
        (await IsRefusedAsync(() => ReadAsync(new()))).Should().Be(refusesTheRead);
        (await IsRefusedAsync(() => UpdateAsync(new()))).Should().Be(refusesTheUpdate);

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0, SweepsFailed = 0 });

        (await ClearedAsync()).Should().Be(2);
        if (clear == Clear)
            (await CountAsync("history", "before LIKE '%ann%' OR after LIKE '%ann%' OR after LIKE '%bob%'")).Should().Be(0);
        (await IsRefusedAsync(() => ReadAsync(new()))).Should().Be(refusesTheRead, "the clear leaves nothing open behind it");
        (await IsRefusedAsync(() => UpdateAsync(new()))).Should().Be(refusesTheUpdate);
    }

    [Fact]
    public async Task AModelThatIsClosedByDefault_IsClearedToo()
    {
        var engine = await EngineAsync(Clear, moreRules: [":root { policy-default: deny }"]);
        (await IsRefusedAsync(() => ReadAsync(new()))).Should().BeTrue();

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0, SweepsFailed = 0 });
    }

    // The readers of an auto-filtered table see its history by the same claim, so the entry has to carry the value.
    [Fact]
    public async Task TheEntryOfAnAutoFilteredRow_CarriesTheRowsOwnValue()
    {
        await ExecAsync("UPDATE clients SET owner = 'flo' WHERE id = 2");

        (await PassAsync(await EngineAsync($"auto-filter: owner:user_id; {Clear}"))).RowsCleared.Should().Be(2);

        (await CountAsync("history", "op = 'clear' AND entity_id = '{\"id\":1}' AND owner = 'ed'")).Should().Be(1);
        (await CountAsync("history", "op = 'clear' AND entity_id = '{\"id\":2}' AND owner = 'flo'")).Should().Be(1);
    }

    // policy-write-when and a state are about the stored row, whoever writes it.
    [Theory]
    [InlineData("status <> 'done'", 2)]
    [InlineData("status <> 'open'", 0)]
    public async Task ARuleAboutTheRow_StillDecidesTheClear(string condition, int cleared)
    {
        var outcome = await PassAsync(await EngineAsync($"policy-write-when: {condition}; policy-write-when-code: CLOSED; {Clear}"));

        outcome.Should().BeEquivalentTo(new { RowsCleared = cleared, RowsFailed = 2 - cleared, SweepsFailed = 0 });
        if (cleared == 0)
            await ShouldHaveRefusedAsync(outcome);
    }

    private const string Ttl = "ttl: 30d after closed_at";
    private const string TtlOnSoftDelete = "soft-delete: deleted_at; ttl: 30d after closed_at";
    private const string Retain = "soft-delete: deleted_at; soft-delete-hard-role: purger; retain: 30d";

    // Each rule refuses a caller who holds nothing the read, the delete or both.
    public static TheoryData<string, string, bool, bool, string?> RulesAndPurges()
    {
        var rows = new TheoryData<string, string, bool, bool, string?>();
        foreach (var purge in new[] { Ttl, TtlOnSoftDelete, Retain })
        {
            const string history = "history: enabled";
            rows.Add($"policy-actions: read, update[manager], delete[manager]; {history}", purge, false, true, "email { read-requires: manager }");
            rows.Add($"policy-actions: read[manager], delete[manager]; {history}", purge, true, true, null);
            rows.Add($"policy-actions: read; {history}", purge, false, true, null);
            rows.Add($"policy-actions: read,delete; policy-write-deny: closed_at,deleted_at; {history}", purge, false, true, null);
            rows.Add($"policy-actions: read,delete; policy-read-deny: id,closed_at,deleted_at; {history}", purge, true, false, null);
            rows.Add($"policy-actions: read,delete; policy-write-scope: owner = {{user_id}}; {history}", purge, false, true, null);
            rows.Add("policy-actions: read,delete; policy-row-scope: owner = {user_id}", purge, true, true, null);
            rows.Add($"auto-filter: owner:user_id; {history}", purge, true, true, null);
            rows.Add("link-read: owner", purge, true, true, null);
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(RulesAndPurges))]
    public async Task ARuleAboutTheCaller_RefusesTheCaller_AndNotThePurge(
        string rule, string purge, bool refusesTheRead, bool refusesTheDelete, string? columnRule)
    {
        if (purge == Retain)
            await ExecAsync("UPDATE clients SET deleted_at = '2000-01-01' WHERE id < 3");
        var engine = await EngineAsync($"{rule}; {purge}", moreRules: columnRule is null ? [] : [$"main.clients.{columnRule}"]);
        (await IsRefusedAsync(() => ReadAsync(new()))).Should().Be(refusesTheRead);
        if (refusesTheDelete)
            await ShouldRefuseDeletesAsync();

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsPurged = 2, RowsFailed = 0, SweepsFailed = 0 });

        if (purge == TtlOnSoftDelete)
            (await CountAsync("clients", "id < 3 AND deleted_at IS NOT NULL")).Should().Be(2);
        else
            (await CountAsync("clients", "id < 3")).Should().Be(0);
        if (purge != TtlOnSoftDelete && rule.Contains("history"))
        {
            (await CountAsync("history", "op = 'erase'")).Should().Be(2);
            (await CountAsync("history", "before IS NOT NULL OR after IS NOT NULL")).Should().Be(0);
        }
        (await IsRefusedAsync(() => ReadAsync(new()))).Should().Be(refusesTheRead, "the purge leaves nothing open behind it");
        if (refusesTheDelete)
            await ShouldRefuseDeletesAsync();

        async Task ShouldRefuseDeletesAsync()
        {
            (await IsRefusedAsync(() => DeleteAsync(new(), hard: false))).Should().BeTrue();
            (await IsRefusedAsync(() => DeleteAsync(new() { ["roles"] = new[] { "purger" } }, hard: true))).Should().BeTrue("the role for hard deletes is not the right to delete");
        }
    }

    [Theory]
    [InlineData("status <> 'done'", 2)]
    [InlineData("status <> 'open'", 0)]
    public async Task ARuleAboutTheRow_StillDecidesThePurge(string condition, int purged)
        => (await PassAsync(await EngineAsync($"policy-write-when: {condition}; policy-write-when-code: CLOSED; history: enabled; {Ttl}")))
            .Should().BeEquivalentTo(new { RowsPurged = purged, RowsFailed = 2 - purged, SweepsFailed = 0 });

    [Fact]
    public async Task APurgeUnderAPolicy_StaysWithinTheTenantItRunsFor()
    {
        await ExecAsync("UPDATE clients SET owner = 'flo' WHERE id = 2");
        var intents = new List<MutationIntent>();
        var engine = await EngineAsync($"tenant-filter: owner; policy-actions: read[manager], delete[manager]; history: enabled; {Ttl}",
            writer => new BeforeEachWrite(writer, () => Task.CompletedTask, intents));

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsPurged = 2, RowsFailed = 0, SweepsFailed = 0 });

        intents.Select(intent => intent.UserContext["tenant_id"]).Should().BeEquivalentTo(new[] { "ed", "flo" });
        await ExecAsync("INSERT INTO clients (id, name, owner, closed_at) VALUES (1, 'ann', 'ed', '2000-01-01')");
        var ofAnn = intents.Single(intent => Equals(intent.UserContext["tenant_id"], "ed"));
        (await AgainAsync(new() { ["tenant_id"] = "flo" })).Should().Be(0);
        (await CountAsync("clients", "id = 1")).Should().Be(1);
        (await IsRefusedAsync(() => AgainAsync(new()))).Should().BeTrue();
        (await AgainAsync(new() { ["tenant_id"] = "ed" })).Should().Be(1, "control: its own tenant reaches it");

        async Task<int?> AgainAsync(Dictionary<string, object?> context) => (await _writer.ExecuteAsync(new MutationIntent
        {
            Table = ofAnn.Table, Action = ofAnn.Action, Data = ofAnn.Data, PrimaryKey = ofAnn.PrimaryKey, Endpoint = ofAnn.Endpoint,
            UserContext = context, CallerRuleExemption = ofAnn.CallerRuleExemption,
        })).AffectedRows;
    }

    [Fact]
    public async Task APurgeThatCannotBeRead_DoesNotStopTheClearOfItsTable()
    {
        var engine = await EngineAsync($"{Ttl}; {Clear}");

        var outcome = await PassAsync(new RetentionPurgeEngine(new FailsOnce(_reader), _writer, _endpoints, () => Now, _log));

        outcome.Should().BeEquivalentTo(new { RowsPurged = 0, RowsCleared = 2, RowsFailed = 0, SweepsFailed = 1 });
        (await PassAsync(engine)).RowsPurged.Should().Be(2, "control: the purge takes the same rows when it can read them");
    }

    [Fact]
    public async Task AClearUnderAPolicy_StaysWithinTheTenantItRunsFor()
    {
        await ExecAsync("UPDATE clients SET owner = 'flo' WHERE id = 2");
        var intents = new List<MutationIntent>();
        var engine = await EngineAsync($"tenant-filter: owner; policy-actions: read[manager], update[manager]; {Clear}",
            writer => new BeforeEachWrite(writer, () => Task.CompletedTask, intents));

        (await PassAsync(engine)).Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0, SweepsFailed = 0 });

        intents.Select(intent => intent.UserContext["tenant_id"]).Should().BeEquivalentTo(new[] { "ed", "flo" }, "each row under its own tenant");
        (await CountAsync("history", "op = 'clear' AND (entity_id = '{\"id\":1}' AND owner = 'ed' OR entity_id = '{\"id\":2}' AND owner = 'flo')")).Should().Be(2);

        // The same exempt write and read, under another tenant and under none.
        await ExecAsync("UPDATE clients SET name = 'ann' WHERE id = 1");
        var ofAnn = intents.Single(intent => Equals(intent.UserContext["tenant_id"], "ed"));
        (await AgainAsync(new() { ["tenant_id"] = "flo" })).Should().Be(0);
        (await CountAsync("clients", "id = 1 AND name = 'ann'")).Should().Be(1);
        (await IsRefusedAsync(() => AgainAsync(new()))).Should().BeTrue();
        (await ReadAsync(new() { ["tenant_id"] = "flo" }, CallerRuleExemption.Granted)).Should().Be(1, "flo's own row alone");
        (await IsRefusedAsync(() => ReadAsync(new(), CallerRuleExemption.Granted))).Should().BeTrue();
        (await AgainAsync(new() { ["tenant_id"] = "ed" })).Should().Be(1, "control: its own tenant reaches it");

        async Task<int?> AgainAsync(Dictionary<string, object?> context) => (await _writer.ExecuteAsync(new MutationIntent
        {
            Table = ofAnn.Table, Action = ofAnn.Action, Data = ofAnn.Data, PrimaryKey = ofAnn.PrimaryKey, Endpoint = ofAnn.Endpoint,
            UserContext = context, Clear = ofAnn.Clear, CallerRuleExemption = ofAnn.CallerRuleExemption,
        })).AffectedRows;
    }

    // What a write sets off runs under the user context that its hooks see. SQLite locks out a second
    // connection while the clear is open, so the follow-up writes run after it.
    [Fact]
    public async Task WhatAClearSetsOff_IsJudgedByThePolicy()
    {
        (await PassAsync(await EngineAsync($"policy-actions: read[manager],update[manager]; {Clear}"))).RowsCleared.Should().Be(2);

        _setsOff.Contexts.Should().HaveCount(2);
        foreach (var context in _setsOff.Contexts)
        {
            (await IsRefusedAsync(() => UpdateAsync(context))).Should().BeTrue();
            (await IsRefusedAsync(() => ReadAsync(context))).Should().BeTrue();
        }
    }

    [Fact]
    public async Task AHistoryWriterThatCannotClear_RefusesTheClear()
    {
        var outcome = await PassAsync(await EngineAsync($"history-writer: ledger; {Clear}", historyWriters: [new AppendOnlyWriter()]));

        outcome.RowsFailed.Should().Be(2);
        await ShouldHaveRefusedAsync(outcome);
        _log.Lines.Should().Contain(line => line.Contains("cannot remove cleared values"));
    }

    [Fact]
    public async Task AHistoryWriterThatCanClear_IsToldTheRowAndTheColumns()
    {
        var writer = new ClearingWriter();

        (await PassAsync(await EngineAsync($"history-writer: ledger; {Clear}", historyWriters: [writer]))).RowsCleared.Should().Be(2);

        writer.Cleared.Select(r => r.Key["id"]?.ToString()).Should().Equal("1", "2");
        writer.Cleared.Should().OnlyContain(r => r.Before == null && r.After == null && r.Actor == null && r.ChangedColumns.SequenceEqual(new[] { "name", "email" }));
    }

    [Fact]
    public async Task ACdcEvent_SaysTheRowChanged_AndHoldsNoOldValue()
    {
        (await PassAsync(await EngineAsync($"emit-events: update; event-payload: full; {Clear}"))).RowsCleared.Should().Be(2);

        (await CountAsync("outbox", "op = 'update'")).Should().Be(2);
        (await CountAsync("outbox", "payload LIKE '%ann%' OR payload LIKE '%bob%'")).Should().Be(0);
    }

    [Fact]
    public async Task AnEncryptedColumn_IsClearedWithItsBlindIndex()
    {
        var engine = await EngineAsync("history: enabled; clear-columns: ssn; clear-after: 30d after closed_at",
            moreRules: "main.clients.ssn { encrypt: aes-256-gcm; key-ref: config:pii; blind-index: ssn_index }");
        await WriteAsync(new() { ["id"] = 1, ["ssn"] = "111-22-3333" });
        (await CountAsync("clients", "id = 1 AND length(ssn) > 20 AND ssn_index IS NOT NULL")).Should().Be(1, "control");
        (await CountAsync("history", "after LIKE '%\"ssn\":%'")).Should().Be(1, "control");

        (await PassAsync(engine)).RowsCleared.Should().Be(1, "only one row held a value");

        (await CountAsync("clients", "id = 1 AND ssn = '' AND ssn_index IS NULL")).Should().Be(1);
        (await CountAsync("history", "before LIKE '%\"ssn%' OR after LIKE '%\"ssn%'")).Should().Be(0);
        (await CountAsync("history", "op = 'clear' AND changed_columns = '[\"ssn\"]'")).Should().Be(1, "the index is no column a reader knows");
    }

    [Fact]
    public async Task ABlindIndexLeftBehindByHand_IsStillCleared()
    {
        await ExecAsync("UPDATE clients SET ssn_index = 'abc' WHERE id = 1");
        var engine = await EngineAsync("clear-columns: ssn; clear-after: 30d after closed_at",
            moreRules: "main.clients.ssn { encrypt: aes-256-gcm; key-ref: config:pii; blind-index: ssn_index }");

        (await PassAsync(engine)).RowsCleared.Should().Be(1);

        (await CountAsync("clients", "ssn_index IS NOT NULL")).Should().Be(0);
    }

    [Fact]
    public async Task AForgedMarker_IsAnOrdinaryUpdate()
    {
        await EngineAsync($"concurrency-token: version; {Clear}");
        var forged = new Dictionary<string, object?> { ["bifrost.retention.clear"] = true, [HistoryErasure.ContextKey] = true };

        await WriteAsync(new() { ["id"] = 1, ["name"] = "", ["email"] = null, ["version"] = 1 }, forged);

        (await CountAsync("history", "op = 'clear'")).Should().Be(0);
        (await CountAsync("history", "op = 'update' AND before LIKE '%ann@example.com%'")).Should().Be(1, "the update is recorded with what it replaced");
        (await CountAsync("history", "id = 1 AND after LIKE '%ann@example.com%'")).Should().Be(1, "and the trail stays");
    }

    // The privileges themselves as values, under their own keys and under any other.
    [Theory]
    [InlineData("policy-actions: read[manager],update[manager]")]
    [InlineData("auto-filter: owner:user_id")]
    public async Task AUserContextEntry_OfAnyNameAndValue_LiftsNoRule(string rule)
    {
        await EngineAsync($"{rule}; {Clear}");
        string[] names =
        [
            "bifrost.caller-rules.exempt", "bifrost.retention.clear", "bifrost.approval.replay", HistoryErasure.ContextKey, PolicyIdentity.EngineContextKey,
            "callerRuleExemption", "HiddenTableAccess", "Clear", "exempt", "engine", "system",
        ];
        var clear = new FieldClear(_model.GetTableFromDbName("clients"), ["name", "email"], TableFilterFactory.Equals(_model.GetTableFromDbName("clients"), "id", 1));
        foreach (var value in new object[] { true, "true", "Granted", CallerRuleExemption.Granted, clear, HistoryErasure.Marker })
        {
            Dictionary<string, object?> Forged() => names.ToDictionary<string, string, object?>(name => name, _ => value);
            (await IsRefusedAsync(() => UpdateAsync(Forged()))).Should().BeTrue($"{value} is an entry like any other");
            (await IsRefusedAsync(() => ReadAsync(Forged()))).Should().BeTrue($"{value} is an entry like any other");
        }

        var allowed = new Dictionary<string, object?> { ["user_id"] = "ed", ["roles"] = new[] { "manager" } };
        (await UpdateAsync(allowed)).Should().Be(1, "control: the rule lets its own callers through");
        (await ReadAsync(allowed)).Should().Be(3);
    }

    [Theory]
    [InlineData(typeof(FieldClear), typeof(MutationIntent), "Clear")]
    [InlineData(typeof(CallerRuleExemption), typeof(MutationIntent), "CallerRuleExemption")]
    [InlineData(typeof(CallerRuleExemption), typeof(QueryIntent), "CallerRuleExemption")]
    public void AnEnginePrivilege_IsNotReachableFromThePublicSurface(Type privilege, Type intent, string property)
    {
        privilege.IsVisible.Should().BeFalse();
        intent.GetProperty(property, BindingFlags.Public | BindingFlags.Instance).Should().BeNull("an intent from outside Core cannot carry one");
        intent.GetProperty(property, BindingFlags.NonPublic | BindingFlags.Instance)!.PropertyType.Should().Be(privilege, "control: the property is there");
    }

    private async Task<int?> UpdateAsync(Dictionary<string, object?> caller) => (await _writer.ExecuteAsync(new MutationIntent
    {
        Table = "clients", Action = MutationIntentAction.Update, UserContext = caller, Endpoint = EndpointPath,
        Data = new Dictionary<string, object?> { ["id"] = 3, ["email"] = "cat2@example.com", ["version"] = 1 },
    })).AffectedRows;

    private async Task<int?> DeleteAsync(Dictionary<string, object?> caller, bool hard) => (await _writer.ExecuteAsync(new MutationIntent
    {
        Table = "clients", Action = MutationIntentAction.Delete, UserContext = caller, Endpoint = EndpointPath,
        Data = new Dictionary<string, object?> { ["id"] = 3, ["closed_at"] = null },
        ModuleArguments = hard ? new Dictionary<string, object?> { [SoftDeleteModuleApi.HardDeleteKey] = true } : new Dictionary<string, object?>(),
    })).AffectedRows;

    private async Task<int> ReadAsync(Dictionary<string, object?> caller, CallerRuleExemption? exemption = null)
    {
        var table = _model.GetTableFromDbName("clients");
        var query = new GqlObjectQuery
        {
            DbTable = table, SchemaName = table.TableSchema, TableName = table.DbName, GraphQlName = table.GraphQlName, Path = table.GraphQlName,
        };
        query.ScalarColumns.Add(new GqlObjectColumn("id"));
        query.ScalarColumns.Add(new GqlObjectColumn("closed_at"));
        return (await _reader.ExecuteAsync(new QueryIntent
        {
            Query = query, UserContext = caller, Endpoint = EndpointPath, CallerRuleExemption = exemption,
        })).Rows.Count;
    }

    private static async Task<bool> IsRefusedAsync<T>(Func<Task<T>> request)
    {
        try
        {
            await request();
            return false;
        }
        catch (BifrostExecutionError refusal) when (refusal.ErrorCode == BifrostExecutionError.AccessDeniedCode)
        {
            return true;
        }
    }

    private async Task WriteAsync(Dictionary<string, object?> data, Dictionary<string, object?>? caller = null)
        => (await _writer.ExecuteAsync(new MutationIntent
        {
            Table = "clients", Action = MutationIntentAction.Update, Data = data, UserContext = caller ?? new(), Endpoint = EndpointPath,
        })).AffectedRows.Should().Be(1);

    private sealed class BeforeEachWrite(IMutationIntentExecutor inner, Func<Task> first, List<MutationIntent>? seen = null) : IMutationIntentExecutor
    {
        public async Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            await first();
            seen?.Add(intent);
            return await inner.ExecuteAsync(intent, cancellationToken);
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    private sealed class FailsOnce(IQueryIntentExecutor inner) : IQueryIntentExecutor
    {
        private bool _failed;

        public Task<IDbModel> GetModelAsync(string? endpoint = null) => inner.GetModelAsync(endpoint);

        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
        {
            if (_failed)
                return inner.ExecuteAsync(intent, cancellationToken);
            _failed = true;
            throw new BifrostExecutionError("The read is failed on purpose.");
        }
    }

    /// <summary>Keeps the user context of each write as a hook of it sees it.</summary>
    private sealed class SetsOff : IInTransactionMutationHook
    {
        public List<Dictionary<string, object?>> Contexts { get; } = new();

        public ValueTask AfterWriteInTransactionAsync(MutationObserverContext context)
        {
            Contexts.Add(new(context.UserContext));
            return ValueTask.CompletedTask;
        }
    }

    // Written before IHistoryWriter.ClearAsync existed.
    private sealed class AppendOnlyWriter : IHistoryWriter
    {
        public string Name => "ledger";
        public ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;
        public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;
    }

    private sealed class ClearingWriter : IHistoryWriter
    {
        public List<HistoryRecord> Cleared { get; } = new();
        public string Name => "ledger";
        public ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;
        public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;
        public ValueTask ClearAsync(HistoryRecord record, MutationObserverContext context)
        {
            Cleared.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class LogLines : ILogger
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add($"{formatter(state, exception)} {exception?.Message}");
    }
}
