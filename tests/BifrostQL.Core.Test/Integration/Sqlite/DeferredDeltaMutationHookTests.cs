using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>End-to-end SQLite coverage for durable reverse deltas.</summary>
public sealed class DeferredDeltaMutationHookTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_deferred_delta_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var table in new[] { "__outbox", "__history", "tenant_widgets", "soft_widgets", "widgets", "change_set_deltas", "change_sets" })
            await Exec($"DROP TABLE IF EXISTS {table}");
        await Exec("CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NULL CHECK (name <> 'boom'), version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE soft_widgets (id INTEGER PRIMARY KEY, name TEXT NULL, deleted_at TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE tenant_widgets (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE __history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, tenant_id INTEGER NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL)");
        await Exec("CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL)");
        await Exec("CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL)");
        await Exec("CREATE TABLE __outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0, change_set_id INTEGER NULL, state TEXT NULL)");
        await Exec("DROP TABLE IF EXISTS \"Order.Details\"");
        await Exec("INSERT INTO widgets(id, name) VALUES (1, 'original')");
        await Exec("INSERT INTO soft_widgets(id, name) VALUES (1, 'soft-original')");
        await Exec("INSERT INTO tenant_widgets(id, tenant_id, name) VALUES (1, 1, 'tenant-original')");
        _model = await LoadModelAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task SingleRowWrites_RecordReversibleInsertUpdateDeleteAndSoftDeleteDeltas()
    {
        (await ExecuteMutationAsync("mutation { widgets(insert: { name: \"new\" }) }", registerConcurrency: true)).Errors.Should().BeNullOrEmpty();
        (await ExecuteMutationAsync("mutation { widgets(update: { id: 1, name: \"edited\", version: 1 }) }", registerConcurrency: true)).Errors.Should().BeNullOrEmpty();
        (await ExecuteMutationAsync("mutation { widgets(delete: { id: 1 }) }", registerConcurrency: true)).Errors.Should().BeNullOrEmpty();
        (await ExecuteMutationAsync("mutation { soft_widgets(delete: { id: 1 }) }", registerConcurrency: true)).Errors.Should().BeNullOrEmpty();

        var deltas = await DeltasAsync();
        deltas.Should().HaveCount(4);
        deltas.Select(d => (d.Op, d.InverseOp)).Should().Equal(("insert", "delete"), ("update", "restore"), ("delete", "restore"), ("update", "restore"));
        deltas[0].BeforeImage.Should().BeNull();
        Json(deltas[0].AfterImage!)["id"].GetInt64().Should().BeGreaterThan(0, "the delete inverse must target the generated row");
        Json(deltas[0].AfterImage!)["version"].GetInt64().Should().Be(1, "the delete inverse must carry the stored default concurrency token");
        Json(deltas[1].BeforeImage!)["name"].GetString().Should().Be("original");
        Json(deltas[1].AfterImage!)["version"].GetInt64().Should().Be(2, "undo must carry the post-write concurrency token");
        Json(deltas[2].BeforeImage!)["name"].GetString().Should().Be("edited");
        Json(deltas[2].BeforeImage!)["version"].GetInt64().Should().Be(2, "restore must carry the pre-delete concurrency token");
        Json(deltas[3].BeforeImage!)["deleted_at"].ValueKind.Should().Be(JsonValueKind.Null);
        (await CountAsync("soft_widgets", "id = 1 AND deleted_at IS NOT NULL")).Should().Be(1);
    }

    [Fact]
    public async Task UndoUpdate_UsesRealPipelineAndCapturedPostWriteToken()
    {
        await Exec("INSERT INTO change_sets (id, state, undo_window_expires_at, tables, created_at) VALUES (42, 'held', '2099-01-01T00:00:00Z', '[]', '2026-07-20T00:00:00Z')");
        await Exec("INSERT INTO change_set_deltas (id, change_set_id, \"table\", pk, op, inverse_op, before_image, after_image, created_at) VALUES (42, 42, 'main.widgets', '{\"id\":1}', 'update', 'restore', '{\"id\":1,\"name\":\"original\",\"version\":1}', '{\"id\":1,\"name\":\"edited\",\"version\":2}', '2026-07-20T00:00:00Z')");
        await Exec("UPDATE widgets SET name = 'edited', version = 2 WHERE id = 1");

        var result = await UndoAsync(42);

        result.Should().Be(new DeferredUndoResult(42, 1, 0, false));
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("original:3");
    }

    [Fact]
    public async Task UndoUpdate_WithDrift_RecordsConflictAndLeavesRowUntouched()
    {
        await SeedChangeSetAsync(43, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE widgets SET name = 'newer', version = 3 WHERE id = 1");

        ShouldBe(await UndoAsync(43), 43, 0, Conflict(1, BifrostExecutionError.ConflictCode));
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("newer:3");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 43")).Should().Be("partial");
    }

    [Fact]
    public async Task Undo_MixedRows_IsPartialAndSecondCallIsUnavailable()
    {
        await Exec("INSERT INTO widgets(id, name, version) VALUES (2, 'two-edited', 2)");
        await Exec("UPDATE widgets SET name = 'one-edited', version = 2 WHERE id = 1");
        await Exec("INSERT INTO change_sets (id, state, undo_window_expires_at, tables, created_at) VALUES (44, 'held', '2099-01-01T00:00:00Z', '[]', '2026-07-20T00:00:00Z')");
        await Exec("INSERT INTO change_set_deltas VALUES (440,44,'main.widgets','{\"id\":1}','update','restore','{\"id\":1,\"name\":\"original\",\"version\":1}','{\"id\":1,\"name\":\"one-edited\",\"version\":2}','2026-07-20T00:00:00Z')");
        await Exec("INSERT INTO change_set_deltas VALUES (441,44,'main.widgets','{\"id\":2}','update','restore','{\"id\":2,\"name\":\"two\",\"version\":1}','{\"id\":2,\"name\":\"two-edited\",\"version\":2}','2026-07-20T00:00:00Z')");
        await Exec("UPDATE widgets SET version = 3 WHERE id = 2");

        ShouldBe(await UndoAsync(44), 44, 1, Conflict(2, BifrostExecutionError.ConflictCode));
        Func<Task> retry = async () => await UndoAsync(44);
        await retry.Should().ThrowAsync<BifrostExecutionError>();
    }

    [Fact]
    public async Task UndoInsertThenReEdit_ConflictsWhileUndoDeleteRestoresRow()
    {
        await Exec("INSERT INTO widgets(id, name, version) VALUES (10, 'inserted', 1)");
        await SeedChangeSetAsync(45, "main.widgets", 10, "insert", "delete", null,
            "{\"id\":10,\"name\":\"inserted\",\"version\":1}");
        await Exec("UPDATE widgets SET name = 're-edited', version = 2 WHERE id = 10");
        (await UndoAsync(45)).ConflictRows.Should().Be(1);
        (await CountAsync("widgets", "id = 10")).Should().Be(1);

        await Exec("DELETE FROM widgets WHERE id = 1");
        await SeedChangeSetAsync(46, "main.widgets", 1, "delete", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", null);
        (await UndoAsync(46)).UndoneRows.Should().Be(1);
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 1")).Should().Be("original");
    }

    [Fact]
    public async Task Undo_OverlappingChangesRequireLifoOrder()
    {
        // Each inverse is guarded by the post-write version it captured. Undoing the
        // newest change first advances that version again, making an older overlapping
        // inverse an explicit conflict rather than silently overwriting the live row.
        await Exec("UPDATE widgets SET name = 'first', version = 2 WHERE id = 1");
        await SeedChangeSetAsync(49, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"first\",\"version\":2}");
        await Exec("UPDATE widgets SET name = 'second', version = 3 WHERE id = 1");
        await SeedChangeSetAsync(50, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"first\",\"version\":2}", "{\"id\":1,\"name\":\"second\",\"version\":3}");

        (await UndoAsync(50)).Should().Be(new DeferredUndoResult(50, 1, 0, false));
        ShouldBe(await UndoAsync(49), 49, 0, Conflict(1, BifrostExecutionError.ConflictCode));
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("first:4");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 49")).Should().Be("partial");
    }

    [Fact]
    public async Task Undo_CrossTenant_AnswersNotFound_AndLeavesTheOwnersChangeSetAndEventsAlone()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await Exec("UPDATE tenant_widgets SET name = 'edited', version = 2 WHERE id = 1");
        await SeedChangeSetAsync(47, "main.tenant_widgets", 1, "update", "restore",
            "{\"id\":1,\"tenant_id\":1,\"name\":\"tenant-original\",\"version\":1}",
            "{\"id\":1,\"tenant_id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE change_sets SET tenant = '1' WHERE id = 47");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,tenant,created_at,attempts,dead,change_set_id,state) VALUES(47,'main.tenant_widgets','update','{\"id\":1}','1','2026-07-20',0,0,47,'pending_hold')");
        var engine = new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model));

        Func<Task> outsider = async () => await engine.UndoAsync(47, new Dictionary<string, object?> { ["tenant_id"] = 2 });
        Func<Task> noTenant = async () => await engine.UndoAsync(47, new Dictionary<string, object?>());

        await outsider.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*not found*");
        await noTenant.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*not found*");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 47")).Should().Be("held");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id = 47")).Should().Be("pending_hold");
        (await ScalarAsync("SELECT name FROM tenant_widgets WHERE id = 1")).Should().Be("edited");

        // Control: the owning tenant can still undo the same change set.
        (await engine.UndoAsync(47, new Dictionary<string, object?> { ["tenant_id"] = 1 }))
            .Should().Be(new DeferredUndoResult(47, 1, 0, false));
        (await ScalarAsync("SELECT state FROM __outbox WHERE id = 47")).Should().Be("suppressed");
    }

    /// <summary>
    /// A two-table change set: soft_widgets anyone may write, widgets only an editor. A caller
    /// without the widgets grant is refused the whole undo before any statement runs: the
    /// soft_widgets inverse (newest, so it would replay first) does not run either, the set
    /// stays held with no claim, and its held event stays held. Before, the soft_widgets row
    /// was restored, the widgets inverse was an ACCESS_DENIED conflict, the event was
    /// suppressed and the set ended <c>partial</c>, so the editor could never undo it.
    /// </summary>
    [Fact]
    public async Task Undo_ByACallerWhoMayNotWriteOneTableOfTheSet_IsRefusedWhole_AndTheEditorsUndoStillWorks()
    {
        var model = await LoadModelAsync(
            "main.widgets { policy-actions: read, create[editor], update[editor], delete[editor] }",
            ":root { outbox-table: main.__outbox }");
        await Exec("UPDATE widgets SET name = 'edited', version = 2 WHERE id = 1");
        await Exec("UPDATE soft_widgets SET name = 'soft-edited', version = 2 WHERE id = 1");
        await SeedChangeSetAsync(150, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await SeedChangeSetAsync(151, "main.soft_widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"soft-original\",\"version\":1}", "{\"id\":1,\"name\":\"soft-edited\",\"version\":2}");
        await Exec("UPDATE change_set_deltas SET change_set_id = 150 WHERE id = 151");
        await Exec("DELETE FROM change_sets WHERE id = 151");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES(150,'main.widgets','update','{\"id\":1}','2026-07-20',0,0,150,'pending_hold')");
        var engine = new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildPolicedMutationExecutor(model));
        var clerk = new Dictionary<string, object?> { ["user_id"] = "clerk", ["roles"] = new[] { "billing_clerk" } };

        var refused = async () => await engine.UndoAsync(150, clerk);

        var error = (await refused.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        error.Message.Should().Be(DeferredUndoEngine.WriteDeniedMessage);
        error.Message.Should().NotContain("widgets", "the refusal names no table");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 150")).Should().Be("held");
        (await CountAsync("change_sets", "id = 150 AND reversed_at IS NULL")).Should().Be(1, "the refusal claims nothing");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id = 150")).Should().Be("pending_hold");
        (await CountAsync("__outbox", "change_set_id = 150")).Should().Be(1, "no compensation was queued");
        (await ScalarAsync("SELECT name || ':' || version FROM soft_widgets WHERE id = 1")).Should().Be("soft-edited:2",
            "the inverse the clerk could write did not run either");
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("edited:2");

        var undone = await engine.UndoAsync(150, new Dictionary<string, object?> { ["user_id"] = "editor", ["roles"] = new[] { "editor" } });

        undone.Should().Be(new DeferredUndoResult(150, 2, 0, false));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 150")).Should().Be("undone");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id = 150")).Should().Be("suppressed");
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 1")).Should().Be("original");
        (await ScalarAsync("SELECT name FROM soft_widgets WHERE id = 1")).Should().Be("soft-original");
    }

    [Fact]
    public async Task GraphQlUndo_OnAMultiEndpointHost_ReplaysOnItsOwnEndpointByQualifiedName()
    {
        // Two endpoints: an intent with no Endpoint is refused by the executor, so a replay that
        // drops the request's endpoint cannot run on any multi-database host. The target must
        // also travel schema-qualified, or two schemas holding the same table name are ambiguous.
        await Exec("UPDATE widgets SET name = 'edited', version = 2 WHERE id = 1");
        await SeedChangeSetAsync(49, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        var recording = new RecordingMutationExecutor(BuildMutationExecutor(_model, secondEndpoint: true));
        await using var provider = new ServiceCollection().AddSingleton<IMutationIntentExecutor>(recording).BuildServiceProvider();
        var schema = DbSchema.FromModel(_model);

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "mutation { undo(changeSetId: 49) { undoneRows conflictRows } }";
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString), ["model"] = _model, ["endpoint"] = "/graphql",
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        recording.Intents.Should().ContainSingle();
        recording.Intents[0].Table.Should().Be("main.widgets");
        recording.Intents[0].Endpoint.Should().Be("/graphql");
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 1")).Should().Be("original");
    }

    [Fact]
    public async Task GraphQlUndo_WiresDispatcherAndIsIdempotent()
    {
        await Exec("UPDATE widgets SET name = 'edited', version = 2 WHERE id = 1");
        await SeedChangeSetAsync(48, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        var executor = BuildMutationExecutor(_model);
        await using var provider = new ServiceCollection().AddSingleton<IMutationIntentExecutor>(executor).BuildServiceProvider();
        var schema = DbSchema.FromModel(_model);

        async Task<ExecutionResult> Run() => await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "mutation { undo(changeSetId: 48) { changeSetId undoneRows conflictRows alreadyUndone } }";
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString), ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });

        (await Run()).Errors.Should().BeNullOrEmpty();
        var second = await Run();
        second.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 48")).Should().Be("undone");
        (await ScalarAsync("SELECT version FROM widgets WHERE id = 1")).Should().Be("3", "the second GraphQL undo must not replay the inverse");
    }

    [Fact]
    public async Task BatchUpsertThatInserts_RecordsDeleteInverseForInsertedKey()
    {
        var result = await ExecuteMutationAsync("mutation { widgets_batch(actions: [ { upsert: { id: 77, name: \"fresh\" } } ]) }");

        result.Errors.Should().BeNullOrEmpty();
        var delta = (await DeltasAsync()).Should().ContainSingle().Subject;
        delta.Op.Should().Be("insert");
        delta.InverseOp.Should().Be("delete");
        Json(delta.Pk)["id"].GetInt64().Should().Be(77);
        delta.BeforeImage.Should().BeNull();
        Json(delta.AfterImage!)["version"].GetInt64().Should().Be(1, "the delete inverse must use the stored post-upsert token");
    }

    [Fact]
    public async Task Batch_RecordsEveryDeltaInOneChangeSetTransaction()
    {
        var result = await ExecuteMutationAsync("mutation { widgets_batch(actions: [ { insert: { name: \"a\" } }, { update: { id: 1, name: \"batch-edited\" } } ]) }");

        result.Errors.Should().BeNullOrEmpty();
        (await CountAsync("change_sets", "1=1")).Should().Be(1);
        var deltas = await DeltasAsync();
        deltas.Should().HaveCount(2);
        deltas.Select(d => d.ChangeSetId).Distinct().Should().ContainSingle("a batch shares its mutation transaction and active change set");
        (await CountAsync("widgets", "name = 'batch-edited'")).Should().Be(1);
    }

    [Fact]
    public async Task TreeSync_RecordsDeltasWithConnectionScopedTransactionState()
    {
        await Exec("CREATE TABLE blogs (id INTEGER PRIMARY KEY, name TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE posts (id INTEGER PRIMARY KEY, blog_id INTEGER NOT NULL REFERENCES blogs(id), title TEXT NULL, version INTEGER NULL DEFAULT 1)");
        var model = await LoadModelAsync("main.blogs { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }", "main.posts { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }");

        var result = await ExecuteMutationAsync("mutation { blogs(sync: { name: \"B\", posts: [ { title: \"first\" } ] }) }", model);

        result.Errors.Should().BeNullOrEmpty();
        var deltas = await DeltasAsync();
        deltas.Should().HaveCount(2);
        deltas.Select(d => d.Table).Should().BeEquivalentTo("main.blogs", "main.posts");
        deltas.Select(d => d.ChangeSetId).Distinct().Should().ContainSingle("TreeSync shares its connection-scoped active state when its transaction is null");
    }

    [Fact]
    public async Task UndoTreeSync_DeletesTheChildBeforeItsParent()
    {
        // A TreeSync insert records the parent delta first and the FK-bound child second.
        // Replaying oldest-first deletes the parent while the child still references it:
        // the FK refuses, the error is not a CONFLICT, and the set is wedged in `undoing`.
        await Exec("CREATE TABLE blogs (id INTEGER PRIMARY KEY, name TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("CREATE TABLE posts (id INTEGER PRIMARY KEY, blog_id INTEGER NOT NULL REFERENCES blogs(id), title TEXT NULL, version INTEGER NULL DEFAULT 1)");
        var model = await LoadModelAsync("main.blogs { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }", "main.posts { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }");
        (await ExecuteMutationAsync("mutation { blogs(sync: { name: \"B\", posts: [ { title: \"first\" } ] }) }", model)).Errors.Should().BeNullOrEmpty();
        var deltas = await DeltasAsync();
        deltas.Select(d => d.Table).Should().Equal(new[] { "main.blogs", "main.posts" }, "the fixture needs the parent recorded before its child");
        var changeSetId = deltas[0].ChangeSetId;

        var result = await new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model))
            .UndoAsync(changeSetId, new Dictionary<string, object?>());

        result.Should().Be(new DeferredUndoResult(changeSetId, 2, 0, false));
        (await CountAsync("posts", "1=1")).Should().Be(0);
        (await CountAsync("blogs", "1=1")).Should().Be(0);
        (await ScalarAsync($"SELECT state FROM change_sets WHERE id = {changeSetId}")).Should().Be("undone");
    }

    [Fact]
    public async Task ServerOperation_WritingTwoDeferrableTables_RecordsOneChangeSet()
    {
        // One operation is one transaction, so its reverse deltas belong to ONE change set:
        // two change sets would let a reviewer approve or undo half of an all-or-nothing write.
        var model = await LoadModelAsync(":root { operations: editTwo; operations-tenant: optional }");

        var result = await ExecuteMutationAsync("mutation { editTwo }", model, operations: new IBifrostOperation[] { new EditTwoTables() });

        result.Errors.Should().BeNullOrEmpty();
        var deltas = await DeltasAsync();
        deltas.Select(d => d.Table).Should().BeEquivalentTo("main.widgets", "main.soft_widgets");
        deltas.Select(d => d.ChangeSetId).Distinct().Should().ContainSingle(
            "every write of one operation shares the operation's transaction and its active change set");
        (await CountAsync("change_sets", "1=1")).Should().Be(1);
    }

    private sealed class EditTwoTables : IBifrostOperation
    {
        public string Name => "editTwo";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            await context.InsertAsync("widgets", new Dictionary<string, object?> { ["name"] = "op-insert" });
            return await context.UpdateAsync("soft_widgets", new Dictionary<string, object?> { ["id"] = 1, ["name"] = "op-update" });
        }
    }

    [Fact]
    public async Task HookFailure_RollsBackDataChangeSetAndDeltaAtomically()
    {
        var result = await ExecuteMutationAsync("mutation { widgets(insert: { name: \"will-roll-back\" }) }", addFailingHook: true);

        result.Errors.Should().NotBeNullOrEmpty();
        (await CountAsync("widgets", "name = 'will-roll-back'")).Should().Be(0);
        (await CountAsync("change_sets", "1=1")).Should().Be(0);
        (await CountAsync("change_set_deltas", "1=1")).Should().Be(0);
    }

    [Fact]
    public async Task HoldEvents_WritesPendingHoldAndTimedReleaseIsIdempotent()
    {
        var model = await LoadModelAsync(
            "main.widgets { emit-events: insert; hold-events: until-window }",
            ":root { outbox-table: main.__outbox }");

        var result = await ExecuteMutationAsync("mutation { widgets(insert: { name: \"held-event\" }) }", model);

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT state || ':' || change_set_id FROM __outbox")).Should().MatchRegex("pending_hold:[0-9]+");
        (await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(DateTimeOffset.UtcNow.AddHours(2))).Should().Be(1);
        (await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(DateTimeOffset.UtcNow.AddHours(2))).Should().Be(0);
        (await ScalarAsync("SELECT state FROM __outbox")).Should().Be("pending");
    }

    [Fact]
    public async Task HoldUntilApproved_WithoutApproverRole_RefusesModelLoad()
    {
        // Without an approver role every approve and reject is refused, so the held events
        // could never be released. This used to load.
        var act = () => LoadModelAsync(
            "main.widgets { emit-events: insert; hold-events: until-approved }",
            ":root { outbox-table: main.__outbox }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("hold-events").And.Contain("approver-role");
    }

    // The review queue is what reads self-approve on a table with no approval gate, so its value
    // is checked there too. The typo used to load and count as true.
    [Fact]
    public async Task HoldUntilApproved_WithAnUnreadableSelfApprove_RefusesModelLoad()
    {
        var act = () => LoadModelAsync(
            "main.widgets { emit-events: insert; hold-events: until-approved; approver-role: manager; self-approve: flase }",
            ":root { outbox-table: main.__outbox }");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("'self-approve' on 'main.widgets' has an unrecognized value 'flase'; " +
                "use one of true, yes, on, 1, enabled (true) or false, no, off, 0, disabled (false).");
    }

    [Fact]
    public async Task HoldEvents_OutboxWithoutHoldColumns_RefusesModelLoad()
    {
        await Exec("CREATE TABLE __outbox_plain (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0)");
        try
        {
            var plainEvents = () => LoadModelAsync(
                "main.widgets { emit-events: insert }",
                ":root { outbox-table: main.__outbox_plain }");
            await plainEvents.Should().NotThrowAsync("control: an outbox without the hold columns serves unheld events");

            // A held write parks its event with change_set_id and state; without those
            // columns every held write failed at runtime instead of at load.
            var held = () => LoadModelAsync(
                "main.widgets { emit-events: insert; hold-events: until-window }",
                ":root { outbox-table: main.__outbox_plain }");

            (await held.Should().ThrowAsync<InvalidOperationException>()).Which.Message
                .Should().Contain("change_set_id").And.Contain("state").And.Contain("hold-events");
        }
        finally
        {
            await Exec("DROP TABLE IF EXISTS __outbox_plain");
        }
    }

    [Fact]
    public async Task Undo_SuppressesHeldEvent_AndCompensatesEventReleasedThroughDispatcher()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        await SeedChangeSetAsync(90, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES(90,'main.widgets','update','{\"id\":1}','2026-07-20',0,0,90,'pending_hold')");

        await new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model))
            .UndoAsync(90, new Dictionary<string, object?>());
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=90")).Should().Be("suppressed");

        await Exec("UPDATE widgets SET name='edited-again', version=4 WHERE id=1");
        await SeedChangeSetAsync(91, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":3}", "{\"id\":1,\"name\":\"edited-again\",\"version\":4}");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES(91,'main.widgets','update','{\"id\":1}','2026-07-20',0,0,91,'pending_hold')");
        var afterExpiry = DateTimeOffset.Parse("2100-01-01T00:00:00Z");
        (await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(afterExpiry)).Should().Be(1);
        (await OutboxDispatcher.DrainOnceAsync(model, new SqliteDbConnFactory(ConnString), new DeliveredSink(), null, 100, 5, default))
            .Delivered.Should().Be(1);
        await new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), () => afterExpiry)
            .UndoAsync(91, new Dictionary<string, object?>());
        (await CountAsync("__outbox", "change_set_id=91 AND op='compensate' AND state='pending'")).Should().Be(1);
    }

    [Fact]
    public async Task UndoingState_ResumesAfterAppliedInverse_AndReleaseCannotAlsoWin()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await SeedChangeSetAsync(92, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES(92,'main.widgets','update','{\"id\":1}','2026-07-20',0,0,92,'pending_hold')");
        var clock = DateTimeOffset.Parse("2090-01-01T00:00:00Z");
        Func<Task> interrupted = async () => await new DeferredUndoEngine(
                model, new SqliteDbConnFactory(ConnString), new InterruptingMutationExecutor(), () => clock)
            .UndoAsync(92, new Dictionary<string, object?>());
        await interrupted.Should().ThrowAsync<OperationCanceledException>();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=92")).Should().Be("undoing",
            "the pre-expiry conditional claim is durable before inverse execution");
        // Simulate a process crash after the inverse committed but before outbox settlement/finalization.
        await Exec("UPDATE widgets SET name='original', version=3 WHERE id=1");

        clock = DateTimeOffset.Parse("2100-01-01T00:00:00Z");
        var resumed = await new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), () => clock)
            .UndoAsync(92, new Dictionary<string, object?>());

        resumed.Should().Be(new DeferredUndoResult(92, 1, 0, false));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=92")).Should().Be("undone");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=92")).Should().Be("suppressed");
        (await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(DateTimeOffset.Parse("2100-01-01T00:00:00Z"))).Should().Be(0,
                "the conditional state transition lets undo win exactly once");
    }

    // Two requests resume the same interrupted undo at once. Before the resume claim, both ran
    // every inverse and both tried to finalize; now the second one meets the first's live claim
    // and gets an explicit CONFLICT while the first finishes alone.
    [Fact]
    public async Task ConcurrentResume_OnlyOneProceeds_TheOtherGetsConflict()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await SeedChangeSetAsync(93, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        // A crashed earlier claim: still undoing, its claim stamp long stale.
        await Exec("UPDATE change_sets SET state='undoing', reversed_at='2089-01-01 00:00:00+00:00' WHERE id=93");
        var clock = DateTimeOffset.Parse("2100-01-01T00:00:00Z");
        var gated = new GatedMutationExecutor(BuildMutationExecutor(model));

        var first = new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), gated, () => clock)
            .UndoAsync(93, new Dictionary<string, object?>());
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Func<Task> second = async () => await new DeferredUndoEngine(
                model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), () => clock)
            .UndoAsync(93, new Dictionary<string, object?>());
        (await second.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.ConflictCode);
        (await ScalarAsync("SELECT name FROM widgets WHERE id=1")).Should().Be("edited",
            "the refused resume wrote no inverse");

        gated.Release.SetResult();
        (await first).Should().Be(new DeferredUndoResult(93, 1, 0, false));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=93")).Should().Be("undone");
    }

    // A runner whose claim was taken over (its lease went stale and another resume claimed it)
    // stops at its next step instead of finalizing a set someone else now owns.
    [Fact]
    public async Task UndoRunner_ThatLostItsClaim_StopsWithConflict_AndDoesNotFinalize()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await SeedChangeSetAsync(94, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await SeedChangeSetAsync(95, "main.widgets", 2, "insert", "delete", null, "{\"id\":2,\"name\":\"added\",\"version\":1}");
        await Exec("UPDATE change_set_deltas SET change_set_id=94 WHERE id=95");
        await Exec("DELETE FROM change_sets WHERE id=95");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        await Exec("INSERT INTO widgets (id, name, version) VALUES (2, 'added', 1)");
        var gated = new GatedMutationExecutor(BuildMutationExecutor(model));

        var run = new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), gated,
                () => DateTimeOffset.Parse("2098-01-01T00:00:00Z"))
            .UndoAsync(94, new Dictionary<string, object?>());
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Another resume claimed the set after this runner's lease went stale.
        await Exec("UPDATE change_sets SET reversed_at='2099-06-01 00:00:00+00:00' WHERE id=94");
        gated.Release.SetResult();

        (await run.Invoking(async r => await r).Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.ConflictCode);
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=94")).Should().Be("undoing",
            "the new owner finalizes, not the runner that lost the claim");
        // Inverses replay newest first: the delete of row 2 ran, the older restore of row 1 did not.
        (await CountAsync("widgets", "id=2")).Should().Be(0, "the newest inverse ran before the claim was lost");
        (await ScalarAsync("SELECT name FROM widgets WHERE id=1")).Should().Be("edited", "the runner stopped before the next inverse");
    }

    // ---- A refused step is a conflict row with its reason; a server fault stops resumably ----

    /// <summary>
    /// Change set 96 holds two update deltas: widget 1 (older) and widget 2 (newer). Inverses
    /// replay newest first, so widget 2's restore runs first. <paramref name="widgetTwoBefore"/>
    /// is the name widget 2's restore writes back; <c>boom</c> fails the table's CHECK.
    /// </summary>
    private async Task SeedTwoRowChangeSetAsync(string widgetTwoBefore = "two")
    {
        await Exec("INSERT INTO widgets(id, name, version) VALUES (2, 'two-edited', 2)");
        await Exec("UPDATE widgets SET name = 'one-edited', version = 2 WHERE id = 1");
        await Exec("INSERT INTO change_sets (id, state, undo_window_expires_at, tables, created_at) VALUES (96, 'held', '2099-01-01T00:00:00Z', '[]', '2026-07-20T00:00:00Z')");
        await Exec("INSERT INTO change_set_deltas VALUES (960,96,'main.widgets','{\"id\":1}','update','restore','{\"id\":1,\"name\":\"original\",\"version\":1}','{\"id\":1,\"name\":\"one-edited\",\"version\":2}','2026-07-20T00:00:00Z')");
        await Exec($"INSERT INTO change_set_deltas VALUES (961,96,'main.widgets','{{\"id\":2}}','update','restore','{{\"id\":2,\"name\":\"{widgetTwoBefore}\",\"version\":1}}','{{\"id\":2,\"name\":\"two-edited\",\"version\":2}}','2026-07-20T00:00:00Z')");
    }

    // One fact per refusal code: the newest step is refused, the undo records it with its code,
    // goes on to the older step, and ends partial.
    [Theory]
    [InlineData(BifrostExecutionError.ConflictCode)]
    [InlineData(BifrostExecutionError.ForeignKeyViolationCode)]
    [InlineData(BifrostExecutionError.CheckViolationCode)]
    [InlineData(BifrostExecutionError.ExclusionViolationCode)]
    [InlineData(BifrostExecutionError.ValidationFailedCode)]
    [InlineData(BifrostExecutionError.AccessDeniedCode)]
    [InlineData(BifrostExecutionError.InvalidValueCode)]
    [InlineData(BifrostExecutionError.ErasedCode)]
    public async Task Undo_ARefusedStep_IsAConflictWithItsReason_AndTheUndoGoesOn(string code)
    {
        await SeedTwoRowChangeSetAsync();
        var refusing = new FaultingMutationExecutor(BuildMutationExecutor(_model),
            intent => KeyOf(intent) == 2 ? new BifrostExecutionError("refused") { ErrorCode = code } : null);

        var result = await new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), refusing)
            .UndoAsync(96, new Dictionary<string, object?>());

        ShouldBe(result, 96, 1, Conflict(2, code));
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 1")).Should().Be("original", "the older step ran after the refusal");
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 2")).Should().Be("two-edited");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 96")).Should().Be("partial");
    }

    // A fault that is not about the row stops the undo where it is: nothing after it runs, the
    // set stays `undoing`, and a later call (after the claim lease) finishes it.
    [Theory]
    [InlineData(BifrostExecutionError.ConnectionFailedCode)]
    [InlineData(BifrostExecutionError.DatabaseErrorCode)]
    [InlineData(BifrostExecutionError.StatementTimeoutCode)]
    [InlineData(BifrostExecutionError.NotFoundCode)]
    [InlineData(null)]
    public async Task Undo_AServerFault_StopsAndStaysResumable(string? code)
    {
        await SeedTwoRowChangeSetAsync();
        var clock = DateTimeOffset.Parse("2090-01-01T00:00:00Z");
        var faulting = new FaultingMutationExecutor(BuildMutationExecutor(_model),
            intent => KeyOf(intent) == 2 ? new BifrostExecutionError("database down") { ErrorCode = code } : null);

        Func<Task> run = async () => await new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), faulting, () => clock)
            .UndoAsync(96, new Dictionary<string, object?>());

        (await run.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(code);
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 96")).Should().Be("undoing");
        (await ScalarAsync("SELECT name FROM widgets WHERE id = 1")).Should().Be("one-edited", "the undo stopped at the fault");

        clock = clock + DeferredUndoEngine.ClaimLease + TimeSpan.FromSeconds(1);
        var resumed = await new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(_model), () => clock)
            .UndoAsync(96, new Dictionary<string, object?>());

        resumed.Should().Be(new DeferredUndoResult(96, 2, 0, false));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 96")).Should().Be("undone");
    }

    // A real CHECK refusal (SQLite extended code 275), then a server fault on the next step.
    // The resume meets the same refusal again and reports it once, applies the remaining step,
    // and ends partial; a further undo of the partial set changes nothing.
    [Fact]
    public async Task Undo_ResumingAfterARefusalAndAFault_ReportsTheRefusalOnce_AndEndsPartial()
    {
        await SeedTwoRowChangeSetAsync(widgetTwoBefore: "boom");
        var clock = DateTimeOffset.Parse("2090-01-01T00:00:00Z");
        var faulting = new FaultingMutationExecutor(BuildMutationExecutor(_model),
            intent => KeyOf(intent) == 1 ? new BifrostExecutionError("database down") { ErrorCode = BifrostExecutionError.ConnectionFailedCode } : null);

        Func<Task> first = async () => await new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), faulting, () => clock)
            .UndoAsync(96, new Dictionary<string, object?>());
        await first.Should().ThrowAsync<BifrostExecutionError>();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 96")).Should().Be("undoing");

        clock = clock + DeferredUndoEngine.ClaimLease + TimeSpan.FromSeconds(1);
        var resumed = await new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(_model), () => clock)
            .UndoAsync(96, new Dictionary<string, object?>());

        ShouldBe(resumed, 96, 1, Conflict(2, BifrostExecutionError.CheckViolationCode));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id = 96")).Should().Be("partial");
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("original:3");
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 2")).Should().Be("two-edited:2");

        Func<Task> again = async () => await UndoAsync(96);
        await again.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*not available*");
        (await ScalarAsync("SELECT name || ':' || version FROM widgets WHERE id = 1")).Should().Be("original:3", "a partial set is never replayed");
    }

    [Fact]
    public async Task GraphQlUndo_ReportsEachConflictRowWithItsReason()
    {
        await SeedTwoRowChangeSetAsync(widgetTwoBefore: "boom");
        var executor = BuildMutationExecutor(_model);
        await using var provider = new ServiceCollection().AddSingleton<IMutationIntentExecutor>(executor).BuildServiceProvider();
        var schema = DbSchema.FromModel(_model);

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "mutation { undo(changeSetId: 96) { undoneRows conflictRows conflicts { table key reason } } }";
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString), ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        var undo = JsonDocument.Parse(GraphQlJson(result)).RootElement.GetProperty("data").GetProperty("undo");
        undo.GetProperty("undoneRows").GetInt32().Should().Be(1);
        undo.GetProperty("conflictRows").GetInt32().Should().Be(1);
        var conflict = undo.GetProperty("conflicts").EnumerateArray().Should().ContainSingle().Subject;
        conflict.GetProperty("table").GetString().Should().Be("main.widgets");
        conflict.GetProperty("key").GetString().Should().Be("{\"id\":2}");
        conflict.GetProperty("reason").GetString().Should().Be("CHECK_VIOLATION");
    }

    private static long KeyOf(MutationIntent intent) => Convert.ToInt64(intent.PrimaryKey![0]);

    private static DeferredUndoConflict Conflict(long id, string reason) => new("main.widgets", $"{{\"id\":{id}}}", reason);

    private static void ShouldBe(DeferredUndoResult result, long changeSetId, int undone, params DeferredUndoConflict[] conflicts)
    {
        result.ChangeSetId.Should().Be(changeSetId);
        result.UndoneRows.Should().Be(undone);
        result.ConflictRows.Should().Be(conflicts.Length);
        result.Conflicts.Should().Equal(conflicts);
        result.AlreadyUndone.Should().BeFalse();
    }

    /// <summary>Throws the exception <paramref name="fault"/> picks for an intent, else runs it.</summary>
    private sealed class FaultingMutationExecutor(IMutationIntentExecutor inner, Func<MutationIntent, Exception?> fault) : IMutationIntentExecutor
    {
        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
            => fault(intent) is { } error ? Task.FromException<MutationIntentResult>(error) : inner.ExecuteAsync(intent, cancellationToken);

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    private sealed class GatedMutationExecutor(IMutationIntentExecutor inner) : IMutationIntentExecutor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return await inner.ExecuteAsync(intent, cancellationToken);
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    // One release pass claims a bounded batch, oldest first, and pages past change sets held
    // until approved so a run of them at the front cannot starve the expired ones behind.
    [Fact]
    public async Task ReleasePass_IsBounded_OldestFirst_AndSkipsUntilApprovedHolds()
    {
        var model = await ReviewModelAsync();
        foreach (var (id, table) in new[] { (120L, "main.widgets"), (121L, "main.widgets"), (122L, "main.soft_widgets"), (123L, "main.soft_widgets"), (124L, "main.soft_widgets") })
        {
            await SeedChangeSetAsync(id, table, 1, "update", "restore", "{\"id\":1}", "{\"id\":1}");
            await Exec($"UPDATE change_sets SET tables='[\"{table}\"]' WHERE id={id}");
            await Exec($"INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES({id},'{table}','update','{{\"id\":1}}','2026-07-20',0,0,{id},'pending_hold')");
        }
        var release = new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString), batchSize: 2);
        var afterExpiry = DateTimeOffset.Parse("2100-01-01T00:00:00Z");

        (await release.ReleaseOnceAsync(afterExpiry)).Should().Be(2, "one pass claims at most the batch size");
        (await ScalarAsync("SELECT group_concat(id) FROM (SELECT id FROM change_sets WHERE state='released' ORDER BY id)")).Should().Be("122,123");
        (await release.ReleaseOnceAsync(afterExpiry)).Should().Be(1);
        (await release.ReleaseOnceAsync(afterExpiry)).Should().Be(0);
        (await ScalarAsync("SELECT group_concat(id) FROM (SELECT id FROM __outbox WHERE state='pending' ORDER BY id)")).Should().Be("122,123,124");
        (await CountAsync("change_sets", "id IN (120,121) AND state='held'")).Should().Be(2, "until-approved holds never expire into release");
    }

    // A host with deferrable tables but no CDC outbox (or an outbox without the deferred
    // `state` column) has no parked events, but its change sets still end their hold: the
    // timed pass releases an expired one, and an approval releases an until-approved one.
    // Both used to return early, leaving every change set `held` forever.
    [Fact]
    public async Task NoHoldingOutbox_TimedReleaseAndApprovalStillEndTheHold()
    {
        var noOutbox = await LoadModelAsync();
        await SeedChangeSetAsync(140, "main.widgets", 1, "update", "restore", "{\"id\":1}", "{\"id\":1}");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2020-01-01T00:00:00Z', tables='[\"main.widgets\"]' WHERE id=140");

        (await new DeferredOutboxReleaseEngine(noOutbox, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(DateTimeOffset.Parse("2026-07-20T00:00:00Z"))).Should().Be(0, "no outbox parks events");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=140")).Should().Be("released",
            "an expired change set leaves held even when no outbox parks its events");

        var approvalModel = await LoadModelAsync(
            "main.widgets { hold-events: until-approved; approval: enabled; approver-role: manager }");
        await SeedChangeSetAsync(141, "main.widgets", 1, "update", "restore", "{\"id\":1}", "{\"id\":1}");
        await Exec("UPDATE change_sets SET requester='requester', tenant='tenant-1', tables='[\"main.widgets\"]' WHERE id=141");

        var approved = await new DeferredReviewQueue(approvalModel, new SqliteDbConnFactory(ConnString),
                BuildMutationExecutor(approvalModel), new PolicyEvaluator())
            .ApproveAsync(141, Reviewer("reviewer", "tenant-1"));

        approved.Should().BeTrue("an approval releases the change set with no outbox configured");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=141")).Should().Be("released");
    }

    [Fact]
    public async Task OrdinaryExpiredHeldState_RemainsClosed()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        await SeedChangeSetAsync(93, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        var afterExpiry = DateTimeOffset.Parse("2100-01-01T00:00:00Z");

        Func<Task> undo = async () => await new DeferredUndoEngine(
                model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), () => afterExpiry)
            .UndoAsync(93, new Dictionary<string, object?>());

        await undo.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*expired*");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=93")).Should().Be("held");
    }

    // The hook writes the expiry as a UTC DateTime, which the provider stores with no zone
    // marker. Read back through the host's zone, a window that closed an hour ago looked open on
    // a host west of UTC (and an open one looked closed east of it). The bug needs a non-UTC host
    // zone to show: run under TZ=America/Chicago (or any non-UTC zone) to replay the RED.
    [Fact]
    public async Task UnmarkedExpiry_IsReadAsUtc_WhateverTheHostZone()
    {
        var model = await LoadModelAsync(":root { outbox-table: main.__outbox }");
        var clock = DateTimeOffset.Parse("2026-07-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        await SeedChangeSetAsync(101, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2026-07-20 09:00:00' WHERE id=101");
        await SeedChangeSetAsync(102, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2026-07-20 11:00:00' WHERE id=102");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        var engine = new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), () => clock);

        Func<Task> closed = async () => await engine.UndoAsync(101, new Dictionary<string, object?>());
        await closed.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*undo window has expired*");

        (await engine.UndoAsync(102, new Dictionary<string, object?>()))
            .Should().Be(new DeferredUndoResult(102, 1, 0, false), "an hour of window is left in UTC");
    }

    [Fact]
    public async Task ReviewRejection_ClaimsAndCompensatesExpiredUntilApprovedHold()
    {
        var model = await LoadModelAsync(
            "main.widgets { hold-events: until-approved; approval: enabled; approver-role: manager }",
            ":root { outbox-table: main.__outbox }");
        await SeedChangeSetAsync(94, "main.widgets", 1, "update", "restore", "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2020-01-01T00:00:00Z', requester='requester', tenant='tenant-1', tables='[\"main.widgets\"]' WHERE id=94");
        await Exec("INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES(94,'main.widgets','update','{\"id\":1}','2026-07-20',0,0,94,'pending_hold')");
        var reviewer = new AppIdentity("reviewer", "test", tenantId: "tenant-1", roles: ["manager"]);

        var result = await new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
                BuildMutationExecutor(model), new PolicyEvaluator(), () => DateTimeOffset.Parse("2026-07-20T00:00:00Z"))
            .RejectAsync(94, reviewer);

        result.Should().Be(new DeferredUndoResult(94, 1, 0, false));
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=94")).Should().Be("undone");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=94")).Should().Be("suppressed");
        (await ScalarAsync("SELECT name FROM widgets WHERE id=1")).Should().Be("original");
    }

    [Fact]
    public async Task GraphQlReviewQueue_ListsAndApprovesHeldChangeSetToRelease()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(95, "requester", "tenant-1");

        var listed = await ExecuteReviewGraphQlAsync(model,
            "query { deferredReviewQueue { changeSetId requester tenant tables createdAt } }", Reviewer("reviewer", "tenant-1"));
        listed.Errors.Should().BeNullOrEmpty();
        GraphQlJson(listed).Should().Contain("95").And.Contain("requester");

        var approved = await ExecuteReviewGraphQlAsync(model,
            "mutation { approveDeferredChangeSet(changeSetId: 95) }", Reviewer("reviewer", "tenant-1"));
        approved.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=95")).Should().Be("released");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=95")).Should().Be("pending");
    }

    [Fact]
    public async Task HeldReviewChange_RemainsVisibleToOrdinaryReads()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(99, "requester", "tenant-1");
        await Exec("UPDATE widgets SET name='live-held-change', version=2 WHERE id=1");

        var result = await ExecuteReviewGraphQlAsync(model,
            "query { widgets { data { id name } } }", Reviewer("reviewer", "tenant-1"));

        result.Errors.Should().BeNullOrEmpty();
        GraphQlJson(result).Should().Contain("live-held-change");
    }

    [Fact]
    public async Task ExpiryCannotReleaseUntilApprovedHold_ButApprovalReleasesItOnce()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(100, "requester", "tenant-1");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2020-01-01T00:00:00Z' WHERE id=100");
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildMutationExecutor(model), new PolicyEvaluator());
        var release = new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString));

        (await release.ReleaseOnceAsync(DateTimeOffset.Parse("2100-01-01T00:00:00Z"))).Should().Be(0);
        (await queue.ApproveAsync(100, Reviewer("reviewer", "tenant-1"))).Should().BeTrue();
        (await release.ReleaseOnceAsync(DateTimeOffset.Parse("2100-01-01T00:00:00Z"))).Should().Be(0);
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=100")).Should().Be("released");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=100")).Should().Be("pending");
    }

    [Fact]
    public async Task GraphQlReviewQueue_DeniesCrossTenantApproval()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(96, "requester", "tenant-1");

        var result = await ExecuteReviewGraphQlAsync(model,
            "mutation { approveDeferredChangeSet(changeSetId: 96) }", Reviewer("reviewer", "tenant-2"));

        result.Errors.Should().BeNullOrEmpty();
        GraphQlJson(result).Should().Contain("false");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=96")).Should().Be("held");
    }

    [Fact]
    public async Task GraphQlReviewQueue_DeniesSelfApprovalWhenDisabled()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(97, "requester", "tenant-1");

        var result = await ExecuteReviewGraphQlAsync(model,
            "mutation { approveDeferredChangeSet(changeSetId: 97) }", Reviewer("requester", "tenant-1"));

        result.Errors.Should().BeNullOrEmpty();
        GraphQlJson(result).Should().Contain("false");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=97")).Should().Be("held");
    }

    private const string HoldWithoutGate =
        "main.widgets {{ hold-events: until-approved; approver-role: manager; self-approve: {0} }}";

    // Model load refuses the value, so it is put in after the load: the queue itself must not
    // read a value it cannot understand as "the requester may decide".
    [Theory]
    [InlineData(true, "requester")]
    [InlineData(false, "requester")]
    [InlineData(true, "reviewer")]
    [InlineData(false, "reviewer")]
    public async Task ReviewQueue_WithAnUnreadableSelfApprove_LetsNobodyDecide(bool approve, string caller)
    {
        var model = await LoadModelAsync(string.Format(HoldWithoutGate, "false"), ":root { outbox-table: main.__outbox }");
        model.GetTableFromDbName("widgets").Metadata[MetadataKeys.Approval.SelfApprove] = "flase";
        await SeedReviewHoldAsync(107, "requester", "tenant-1");

        (await DecideAsync(model, 107, approve, caller)).Should().BeFalse();

        (await ScalarAsync("SELECT state FROM change_sets WHERE id=107")).Should().Be("held");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=107")).Should().Be("pending_hold");
    }

    [Theory]
    [InlineData(" OFF ", true, "requester", false)]
    [InlineData(" OFF ", false, "requester", false)]
    [InlineData(" OFF ", true, "reviewer", true)]
    [InlineData(" OFF ", false, "reviewer", true)]
    [InlineData("Yes", true, "requester", true)]
    [InlineData("Yes", false, "requester", true)]
    public async Task ReviewQueue_WithoutAnApprovalGate_FollowsSelfApprove(
        string selfApprove, bool approve, string caller, bool decided)
    {
        var model = await LoadModelAsync(string.Format(HoldWithoutGate, "true"), ":root { outbox-table: main.__outbox }");
        model.GetTableFromDbName("widgets").Metadata[MetadataKeys.Approval.SelfApprove] = selfApprove;
        await SeedReviewHoldAsync(108, "requester", "tenant-1");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");

        (await DecideAsync(model, 108, approve, caller)).Should().Be(decided);

        (await ScalarAsync("SELECT state FROM change_sets WHERE id=108"))
            .Should().Be(!decided ? "held" : approve ? "released" : "undone");
    }

    // The approval gate trims its approver role; the review queue compared the raw text.
    [Fact]
    public async Task ReviewQueue_ReadsTheApproverRoleAsTheApprovalGateDoes()
    {
        var model = await LoadModelAsync(string.Format(HoldWithoutGate, "false"), ":root { outbox-table: main.__outbox }");
        model.GetTableFromDbName("widgets").Metadata[MetadataKeys.Approval.ApproverRole] = " manager ";
        await SeedReviewHoldAsync(109, "requester", "tenant-1");

        (await DecideAsync(model, 109, approve: true, "reviewer")).Should().BeTrue();
    }

    private static async Task<bool> DecideAsync(IDbModel model, long id, bool approve, string caller)
    {
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildMutationExecutor(model), new PolicyEvaluator());
        var identity = Reviewer(caller, "tenant-1");
        return approve ? await queue.ApproveAsync(id, identity) : await queue.RejectAsync(id, identity) is not null;
    }

    private const string WidgetsUntilApproved =
        "main.widgets { emit-events: insert,update; hold-events: until-approved; approver-role: manager }";

    // One transaction over an until-approved table and a table without that hold. The timed
    // release leaves the set to a reviewer, so a reviewer must see it: the queue used to list a
    // set only when every table was until-approved, and nothing could end such a hold.
    [Theory]
    [InlineData("")]
    [InlineData("hold-events: until-window")]
    public async Task MixedChangeSet_IsLeftToTheReviewer_WhoCanApproveIt(string otherHold)
    {
        var model = await LoadModelAsync(WidgetsUntilApproved, $"main.soft_widgets {{ emit-events: update; {otherHold} }}",
            ":root { outbox-table: main.__outbox; operations: editTwo; operations-tenant: optional }");
        (await ExecuteMutationAsync("mutation { editTwo }", model, operations: new IBifrostOperation[] { new EditTwoTables() }))
            .Errors.Should().BeNullOrEmpty();
        var id = (await DeltasAsync()).Select(d => d.ChangeSetId).Distinct().Should().ContainSingle().Subject;
        var reviewer = new AppIdentity("reviewer", "test", tenantId: null, roles: ["manager"]);
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), new PolicyEvaluator());

        (await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString))
            .ReleaseOnceAsync(DateTimeOffset.UtcNow.AddDays(1))).Should().Be(0, "an until-approved table waits for a reviewer");
        (await queue.ListAsync(reviewer)).Select(item => item.ChangeSetId).Should().Equal(new[] { id },
            "what the timed release leaves held is what the review queue shows");

        (await queue.ApproveAsync(id, reviewer)).Should().BeTrue();

        (await ScalarAsync("SELECT state FROM change_sets")).Should().Be("released");
        (await CountAsync("__outbox", "state = 'pending_hold'")).Should().Be(0, "no event of the set stays parked");
        (await CountAsync("__outbox", "1=1")).Should().Be(2);
    }

    [Fact]
    public async Task MixedChangeSet_PastItsWindow_CanBeRejected_AndEveryTableIsRestored()
    {
        var model = await LoadModelAsync(WidgetsUntilApproved, ":root { outbox-table: main.__outbox }");
        await SeedMixedHoldAsync(160, "main.widgets", "main.soft_widgets");
        await Exec("UPDATE change_sets SET undo_window_expires_at='2020-01-01T00:00:00Z' WHERE id=160");

        (await DecideMixedAsync(model, 160, approve: false, "reviewer", "manager")).Should().BeTrue();

        (await ScalarAsync("SELECT state FROM change_sets WHERE id=160")).Should().Be("undone");
        (await ScalarAsync("SELECT state FROM __outbox WHERE id=160")).Should().Be("suppressed");
        (await ScalarAsync("SELECT name FROM widgets WHERE id=1")).Should().Be("original");
        (await ScalarAsync("SELECT name FROM soft_widgets WHERE id=1")).Should().Be("soft-original");
    }

    // widgets (manager, the requester may decide) and soft_widgets (auditor, the requester may
    // not) both wait for approval; tenant_widgets has no such hold and adds no condition.
    [Theory]
    [InlineData("reviewer", "manager", false)]
    [InlineData("reviewer", "auditor", false)]
    [InlineData("reviewer", "", false)]
    [InlineData("reviewer", "manager,auditor", true)]
    [InlineData("requester", "manager,auditor", false)]
    public async Task MixedChangeSet_IsDecidedOnlyByWhoMayApproveEveryUntilApprovedTable(string caller, string roles, bool decides)
    {
        foreach (var approve in new[] { false, true })
        {
            var model = await LoadModelAsync(
                "main.widgets { hold-events: until-approved; approver-role: manager }",
                "main.soft_widgets { hold-events: until-approved; approver-role: auditor; self-approve: false }",
                ":root { outbox-table: main.__outbox }");
            var id = approve ? 161 : 162;
            await SeedMixedHoldAsync(id, "main.tenant_widgets", "main.widgets", "main.soft_widgets");

            (await DecideMixedAsync(model, id, approve, caller, roles)).Should().Be(decides, "approve: {0}", approve);

            (await ScalarAsync($"SELECT state FROM change_sets WHERE id={id}"))
                .Should().Be(!decides ? "held" : approve ? "released" : "undone");
        }
    }

    [Theory]
    [InlineData("requester", "manager", true)]
    [InlineData("reviewer", "", false)]
    public async Task MixedChangeSet_ATableWithoutTheHold_AddsNoApproverCondition(string caller, string roles, bool decides)
    {
        // soft_widgets names no approver and lets only an editor update.
        var model = await LoadModelAsync(WidgetsUntilApproved,
            "main.soft_widgets { policy-actions: read, update[editor] }", ":root { outbox-table: main.__outbox }");
        await SeedMixedHoldAsync(163, "main.soft_widgets", "main.widgets");

        (await DecideMixedAsync(model, 163, approve: true, caller, roles)).Should().Be(decides);
    }

    // The queue names every table of a set, so it shows a set only to who may read them all.
    [Fact]
    public async Task MixedChangeSet_IsHiddenFromWhoMayNotReadATableOfIt()
    {
        var model = await LoadModelAsync(WidgetsUntilApproved,
            "main.soft_widgets { policy-actions: read[clerk] }", ":root { outbox-table: main.__outbox }");
        await SeedMixedHoldAsync(164, "main.widgets", "main.soft_widgets");

        (await DecideMixedAsync(model, 164, approve: true, "reviewer", "manager")).Should().BeFalse();
        (await DecideMixedAsync(model, 164, approve: true, "reviewer", "manager,clerk")).Should().BeTrue();
    }

    // A held change set of "requester" over these tables, with one edit in widgets and one in soft_widgets.
    private async Task SeedMixedHoldAsync(long id, params string[] tables)
    {
        await SeedReviewHoldAsync(id, "requester", "tenant-1");
        await Exec($"INSERT INTO change_set_deltas (id, change_set_id, \"table\", pk, op, inverse_op, before_image, after_image, created_at) VALUES ({id + 1000}, {id}, 'main.soft_widgets', '{{\"id\":1}}', 'update', 'restore', '{{\"id\":1,\"name\":\"soft-original\",\"version\":1}}', '{{\"id\":1,\"name\":\"soft-edited\",\"version\":2}}', '2026-07-20T00:00:00Z')");
        await Exec("UPDATE widgets SET name='edited', version=2 WHERE id=1");
        await Exec("UPDATE soft_widgets SET name='soft-edited', version=2 WHERE id=1");
        await Exec($"UPDATE change_sets SET tables='{JsonSerializer.Serialize(tables)}' WHERE id={id}");
    }

    private static async Task<bool> DecideMixedAsync(IDbModel model, long id, bool approve, string caller, string roles)
    {
        var identity = new AppIdentity(caller, "test", tenantId: "tenant-1",
            roles: roles.Split(',', StringSplitOptions.RemoveEmptyEntries));
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildPolicedMutationExecutor(model), new PolicyEvaluator());
        return approve ? await queue.ApproveAsync(id, identity) : await queue.RejectAsync(id, identity) is not null;
    }

    // A host without tenants stores a NULL tenant and its reviewers carry none; `tenant = NULL`
    // matched nothing, so nothing on such a host could ever be reviewed.
    [Fact]
    public async Task ReviewQueue_OnAHostWithoutTenants_ListsAndApprovesTheTenantlessChangeSet()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(103, "requester", "unused");
        await Exec("UPDATE change_sets SET tenant=NULL WHERE id=103");
        var reviewer = new AppIdentity("reviewer", "test", tenantId: null, roles: ["manager"]);
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildMutationExecutor(model), new PolicyEvaluator());

        (await queue.ListAsync(reviewer)).Select(item => item.ChangeSetId).Should().Equal(103L);
        (await queue.ApproveAsync(103, reviewer)).Should().BeTrue();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=103")).Should().Be("released");
    }

    [Fact]
    public async Task ReviewQueue_ATenantedReviewer_DoesNotSeeTenantlessChangeSets()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(104, "requester", "unused");
        await Exec("UPDATE change_sets SET tenant=NULL WHERE id=104");
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildMutationExecutor(model), new PolicyEvaluator());

        (await queue.ListAsync(Reviewer("reviewer", "tenant-1"))).Should().BeEmpty();
        (await queue.ApproveAsync(104, Reviewer("reviewer", "tenant-1"))).Should().BeFalse();
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=104")).Should().Be("held");
    }

    // A present-but-blank tenant-context-key is a misconfigured security key. The tenant
    // transformers fail fast on it (ResolveTenantContextKey); the review paths read the raw value,
    // so list/approve silently scoped by tenant_id and reject threw a generic ArgumentException.
    [Fact]
    public async Task GraphQlReviewQueue_WithABlankTenantContextKey_FailsFastInsteadOfScopingByTenantId()
    {
        var model = await ReviewModelAsync();
        model.Metadata[MetadataKeys.Security.TenantContextKey] = "  ";
        await SeedReviewHoldAsync(105, "requester", "tenant-1");

        var listed = await ExecuteReviewGraphQlAsync(model,
            "query { deferredReviewQueue { changeSetId } }", Reviewer("reviewer", "tenant-1"));

        listed.Errors.Should().ContainSingle().Which.Message.Should().StartWith("Metadata 'tenant-context-key' must be a non-empty string");
        GraphQlJson(listed).Should().NotContain("\"changeSetId\"");
    }

    [Fact]
    public async Task ReviewRejection_WithABlankTenantContextKey_FailsWithTheMetadataError()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(106, "requester", "tenant-1");
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString),
            BuildMutationExecutor(model), new PolicyEvaluator());
        model.Metadata[MetadataKeys.Security.TenantContextKey] = "  ";

        var reject = async () => await queue.RejectAsync(106, Reviewer("reviewer", "tenant-1"));

        await reject.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("Metadata 'tenant-context-key' must be a non-empty string*");
        (await ScalarAsync("SELECT state FROM change_sets WHERE id=106")).Should().Be("held");
    }

    [Fact]
    public async Task GraphQlReviewQueue_ExcludesChangeSetWhenPolicyCannotBeEvaluated()
    {
        var model = await ReviewModelAsync();
        await SeedReviewHoldAsync(98, "requester", "tenant-1");
        await Exec("UPDATE change_sets SET tables='[\"main.missing_policy_target\"]' WHERE id=98");

        var result = await ExecuteReviewGraphQlAsync(model,
            "query { deferredReviewQueue { changeSetId } }", Reviewer("reviewer", "tenant-1"));

        result.Errors.Should().BeNullOrEmpty();
        GraphQlJson(result).Should().NotContain("98");
    }

    [Fact]
    public async Task MissingBeforeImage_FailsClosedAndRollsBackWrite()
    {
        var result = await ExecuteMutationAsync("mutation { widgets(update: { id: 1, name: \"must-not-commit\" }) }", registerHistory: false);

        result.Errors.Should().NotBeNullOrEmpty();
        (await CountAsync("widgets", "id = 1 AND name = 'original'")).Should().Be(1);
        (await CountAsync("change_set_deltas", "1=1")).Should().Be(0);
    }

    [Theory]
    [InlineData("change_sets", "state: \"held\", undo_window_expires_at: \"2026-07-21T00:00:00Z\", tables: \"[]\", created_at: \"2026-07-20T00:00:00Z\"")]
    [InlineData("change_set_deltas", "change_set_id: 1, table: \"main.widgets\", pk: \"{}\", op: \"insert\", inverse_op: \"delete\", created_at: \"2026-07-20T00:00:00Z\"")]
    public async Task DeferredStore_PublicMutation_IsRejected(string table, string fields)
    {
        var result = await ExecuteMutationAsync($"mutation {{ {table}(insert: {{ {fields} }}) }}");

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Should().Contain(e => e.Message.Contains("internal deferred-effects table") && e.Message.Contains("not writable"));
    }

    // A metadata rule names such a table with a wildcard, since a rule splits its selector at every dot.
    private const string DottedRule =
        "main.Order*Details {{ deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled; {0} }}";

    private async Task<(IDbModel Model, long ChangeSetId)> EditDottedTableAsync(string rule)
    {
        await Exec("CREATE TABLE \"Order.Details\" (id INTEGER PRIMARY KEY, name TEXT NULL, version INTEGER NULL DEFAULT 1)");
        await Exec("INSERT INTO \"Order.Details\"(id, name) VALUES (1, 'original')");
        var model = await LoadModelAsync(string.Format(DottedRule, rule));
        var field = model.Tables.Single(t => t.DbName == "Order.Details").GraphQlName;
        (await ExecuteMutationAsync($"mutation {{ {field}(update: {{ id: 1, name: \"edited\", version: 1 }}) }}", model, registerConcurrency: true))
            .Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT \"table\" FROM change_set_deltas")).Should().Be("main.Order.Details", "control: the name the store keeps");
        return (model, (await DeltasAsync()).Single().ChangeSetId);
    }

    [Fact]
    public async Task ATableWithADotInItsName_IsUndone()
    {
        var (model, id) = await EditDottedTableAsync("");

        (await new DeferredUndoEngine(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model))
            .UndoAsync(id, new Dictionary<string, object?>())).Should().Be(new DeferredUndoResult(id, 1, 0, false));

        (await ScalarAsync("SELECT name FROM \"Order.Details\"")).Should().Be("original");
    }

    [Fact]
    public async Task ATableWithADotInItsName_WaitsForItsReviewer()
    {
        var (model, id) = await EditDottedTableAsync("hold-events: until-approved; approver-role: manager");
        var queue = new DeferredReviewQueue(model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(model), new PolicyEvaluator());
        var reviewer = new AppIdentity("reviewer", "test", tenantId: null, roles: ["manager"]);

        (await queue.ListAsync(reviewer)).Select(item => item.ChangeSetId).Should().Equal(id);
        await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString)).ReleaseOnceAsync(DateTimeOffset.UtcNow.AddDays(1));
        (await ScalarAsync("SELECT state FROM change_sets")).Should().Be("held", "the end of the window does not replace the review");
        (await queue.ApproveAsync(id, reviewer)).Should().BeTrue();
    }

    [Fact]
    public async Task TheTimedRelease_LeavesATableWithADotInItsName_ToItsReviewer()
    {
        var (model, _) = await EditDottedTableAsync("hold-events: until-approved; approver-role: manager");

        await new DeferredOutboxReleaseEngine(model, new SqliteDbConnFactory(ConnString)).ReleaseOnceAsync(DateTimeOffset.UtcNow.AddDays(1));

        (await ScalarAsync("SELECT state FROM change_sets")).Should().Be("held");
    }

    private static async Task<IDbModel> LoadModelAsync(params string[] extra) => await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(new[]
    {
        "main.widgets { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }",
        "main.soft_widgets { deferrable: enabled; undo-window: 1h; soft-delete: deleted_at; concurrency-token: version; history: enabled }",
        "main.tenant_widgets { deferrable: enabled; undo-window: 1h; tenant-filter: tenant_id; concurrency-token: version; history: enabled }",
        ":root { history-table: main.__history }",
        "main.change_sets { policy-actions: read }",
    }.Concat(extra).ToArray())).LoadAsync();

    private async Task<ExecutionResult> ExecuteMutationAsync(string mutation, IDbModel? model = null, bool registerHistory = true, bool addFailingHook = false, bool registerConcurrency = false, IReadOnlyList<IBifrostOperation>? operations = null)
    {
        model ??= _model;
        var schema = DbSchema.FromModel(model, null, operations ?? Array.Empty<IBifrostOperation>());
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap { Transformers = registerConcurrency ? new IMutationTransformer[] { new ConcurrencyMutationTransformer(), new SoftDeleteMutationTransformer() } : new IMutationTransformer[] { new SoftDeleteMutationTransformer() } });
        if (registerHistory)
        {
            services.AddSingleton<HistoryMutationHook>();
            services.AddSingleton<IBeforeCommitMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
            services.AddSingleton<IInTransactionMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        }
        services.AddSingleton<IInTransactionMutationHook, DeferredDeltaMutationHook>();
        services.AddSingleton<IInTransactionMutationHook, OutboxMutationHook>();
        if (addFailingHook)
            services.AddSingleton<IInTransactionMutationHook, FailingHook>();
        services.AddSingleton<BeforeCommitMutationHooks>(sp => new BeforeCommitMutationHooks(sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        services.AddSingleton<InTransactionMutationHooks>(sp => new InTransactionMutationHooks(sp.GetServices<IInTransactionMutationHook>().ToArray()));
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString), ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    private static MutationIntentExecutor BuildMutationExecutor(IDbModel model, bool secondEndpoint = false)
    {
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model, ["connFactory"] = new SqliteDbConnFactory(ConnString),
        })));
        if (secondEndpoint)
            cache.AddLoader("/other", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model, ["connFactory"] = new SqliteDbConnFactory(ConnString),
            })));
        return new MutationIntentExecutor(cache, new MutationTransformersWrap { Transformers = new IMutationTransformer[]
        {
            new TenantMutationTransformer(), new SoftDeleteMutationTransformer(), new ConcurrencyMutationTransformer(),
        }});
    }

    /// <summary><see cref="BuildMutationExecutor"/> plus the policy transformer, as every host registers it.</summary>
    private static MutationIntentExecutor BuildPolicedMutationExecutor(IDbModel model)
    {
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model, ["connFactory"] = new SqliteDbConnFactory(ConnString),
        })));
        return new MutationIntentExecutor(cache, new MutationTransformersWrap { Transformers = new IMutationTransformer[]
        {
            new PolicyMutationTransformer(), new TenantMutationTransformer(), new SoftDeleteMutationTransformer(), new ConcurrencyMutationTransformer(),
        }});
    }

    private static AppIdentity Reviewer(string id, string tenant) =>
        new(id, "test", tenantId: tenant, roles: ["manager"]);

    private static Task<IDbModel> ReviewModelAsync(string extraMetadata = "") => LoadModelAsync(
        $"main.widgets {{ hold-events: until-approved; approval: enabled; approver-role: manager; self-approve: false{extraMetadata} }}",
        ":root { outbox-table: main.__outbox }");

    private async Task SeedReviewHoldAsync(long id, string requester, string tenant)
    {
        await SeedChangeSetAsync(id, "main.widgets", 1, "update", "restore",
            "{\"id\":1,\"name\":\"original\",\"version\":1}", "{\"id\":1,\"name\":\"edited\",\"version\":2}");
        await Exec($"UPDATE change_sets SET requester='{requester}', tenant='{tenant}', tables='[\"main.widgets\"]' WHERE id={id}");
        await Exec($"INSERT INTO __outbox(id,aggregate,op,payload,created_at,attempts,dead,change_set_id,state) VALUES({id},'main.widgets','update','{{\"id\":1}}','2026-07-20',0,0,{id},'pending_hold')");
    }

    private static async Task<ExecutionResult> ExecuteReviewGraphQlAsync(IDbModel model, string query, AppIdentity identity)
    {
        var schema = DbSchema.FromModel(model);
        var mutations = BuildMutationExecutor(model);
        await using var provider = new ServiceCollection().AddSingleton<IMutationIntentExecutor>(mutations).BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = new IdentityContextMapper().ToUserContext(identity);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString), ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    private static string GraphQlJson(ExecutionResult result) => new GraphQLSerializer().Serialize(result);

    private Task<DeferredUndoResult> UndoAsync(long id, IDictionary<string, object?>? user = null) =>
        new DeferredUndoEngine(_model, new SqliteDbConnFactory(ConnString), BuildMutationExecutor(_model))
            .UndoAsync(id, user ?? new Dictionary<string, object?>());

    private async Task SeedChangeSetAsync(long id, string table, long pk, string op, string inverse, string? before, string? after)
    {
        await Exec($"INSERT INTO change_sets (id, state, undo_window_expires_at, tables, created_at) VALUES ({id}, 'held', '2099-01-01T00:00:00Z', '[]', '2026-07-20T00:00:00Z')");
        await Exec($"INSERT INTO change_set_deltas (id, change_set_id, \"table\", pk, op, inverse_op, before_image, after_image, created_at) VALUES ({id}, {id}, '{table}', '{{\"id\":{pk}}}', '{op}', '{inverse}', {Sql(before)}, {Sql(after)}, '2026-07-20T00:00:00Z')");
    }

    private static string Sql(string? value) => value is null ? "NULL" : $"'{value.Replace("'", "''")}'";

    private sealed class FailingHook : IInTransactionMutationHook
    {
        public ValueTask AfterWriteInTransactionAsync(MutationObserverContext context) => throw new InvalidOperationException("forced deferred rollback");
    }

    private sealed class DeliveredSink : IEventSink
    {
        public ValueTask<EventDeliveryResult> DeliverAsync(
            System.Text.Json.Nodes.JsonObject cloudEvent, string idempotencyKey, CancellationToken cancellationToken)
            => ValueTask.FromResult(EventDeliveryResult.Delivered);
    }

    private sealed class RecordingMutationExecutor(IMutationIntentExecutor inner) : IMutationIntentExecutor
    {
        public List<MutationIntent> Intents { get; } = new();

        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            Intents.Add(intent);
            return inner.ExecuteAsync(intent, cancellationToken);
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    private sealed class InterruptingMutationExecutor : IMutationIntentExecutor
    {
        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException("simulated process interruption");

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException("simulated process interruption");
    }

    private sealed record Delta(long ChangeSetId, string Table, string Pk, string Op, string InverseOp, string? BeforeImage, string? AfterImage);
    private async Task<List<Delta>> DeltasAsync()
    {
        var result = new List<Delta>();
        await using var command = new SqliteCommand("SELECT change_set_id, \"table\", pk, op, inverse_op, before_image, after_image FROM change_set_deltas ORDER BY id", _keepAlive);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        return result;
    }

    private static Dictionary<string, JsonElement> Json(string value) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(value)!;
    private async Task<long> CountAsync(string table, string where)
    {
        await using var command = new SqliteCommand($"SELECT COUNT(*) FROM {table} WHERE {where}", _keepAlive);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    private async Task<string?> ScalarAsync(string sql)
    {
        await using var command = new SqliteCommand(sql, _keepAlive);
        return (await command.ExecuteScalarAsync())?.ToString();
    }
    private async Task Exec(string sql)
    {
        await using var command = new SqliteCommand(sql, _keepAlive);
        await command.ExecuteNonQueryAsync();
    }
}
