using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Deferred undo end to end on each dialect: the writes run through
/// <see cref="IMutationIntentExecutor"/> with the production history and delta hooks, so the
/// deltas carry the row images the database really stored (NULL columns, defaulted tokens),
/// and the undo replays them through the same executor.
/// </summary>
public abstract class DeferredUndoDialectTestBase : IAsyncLifetime
{
    private bool _created;
    private ServiceProvider? _services;

    protected IDbConnFactory ConnFactory { get; private set; } = null!;
    protected IDbModel Model { get; private set; } = null!;
    protected IMutationIntentExecutor Mutations { get; private set; } = null!;

    protected abstract bool Available { get; }
    protected abstract string TableSchema { get; }
    protected abstract string CreateTablesDdl { get; }

    /// <summary>
    /// <c>typed</c> (id, the dialect's temporal, exact-numeric, uuid, binary and boolean
    /// columns, version) and the SQL that seeds row 1, for the resumed-undo facts.
    /// </summary>
    protected abstract string TypedTableDdl { get; }
    protected abstract string TypedSeedSql { get; }

    /// <summary>A predicate true only of row 1 exactly as <see cref="TypedSeedSql"/> seeded it.</summary>
    protected abstract string TypedSeedPredicate { get; }

    /// <summary>An update of row 1 (with its token) that changes every typed column.</summary>
    protected abstract Dictionary<string, object?> TypedUpdate { get; }

    /// <summary>
    /// The tables with a column the database fills itself: <c>numbered</c> (generated key),
    /// <c>positions</c> (generated <c>seq</c> beside a plain key) and <c>labels</c> (computed
    /// <c>title_length</c>, and <c>next_version</c>, which moves with the concurrency token),
    /// plus the engine's own (<see cref="FilledTableRules"/>).
    /// </summary>
    protected abstract string FilledTablesDdl { get; }

    /// <summary>The metadata of the engine's own tables in <see cref="FilledTablesDdl"/>.</summary>
    protected virtual string[] FilledTableRules => [];

    /// <summary>Text of the database's refusal of an insert that names a generated key, or null when it takes the value.</summary>
    protected virtual string? SuppliedNumberRefusal => null;

    /// <summary>The engine's type for the date and time of <c>audited.updated_at</c>.</summary>
    protected abstract string DateTimeType { get; }

    private string AuditedTableDdl =>
        $"CREATE TABLE audited (id INT PRIMARY KEY, title VARCHAR(200) NOT NULL, updated_at {DateTimeType} NULL, updated_by VARCHAR(40) NULL, version INT NOT NULL DEFAULT 1)";

    /// <summary>Creates the scratch database and returns a connection factory for it.</summary>
    protected abstract Task<IDbConnFactory> CreateDatabaseAsync();
    protected abstract Task DropDatabaseAsync();

    public async ValueTask InitializeAsync()
    {
        if (!Available) return;
        _created = true;
        ConnFactory = await CreateDatabaseAsync();
        foreach (var statement in (CreateTablesDdl + ";" + TypedTableDdl + ";" + AuditedTableDdl + ";" + FilledTablesDdl).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await ExecAsync(statement);

        Model = await new DbModelLoader(ConnFactory, new MetadataLoader(new[]
        {
            Deferrable("clients"),
            // A client someone has since marked locked is closed to every write, the undo's included.
            $"{TableSchema}.clients {{ policy-write-when: name <> 'locked'; policy-write-when-code: client_locked }}",
            Deferrable("projects"), Deferrable("entries"), Deferrable("readings"), Deferrable("typed"),
            $"{TableSchema}.receipts {{ deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled; tenant-filter: account_id; " +
                "storage: `bucket:receipts;provider:local` }",
            $"{TableSchema}.receipts.attachment {{ file: document }}",
            $"{TableSchema}.clients.attachment {{ file: document }}",
            // Only editors may write notes; anyone may read them.
            $"{TableSchema}.notes {{ deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled; " +
                "policy-actions: read, create[editor], update[editor], delete[editor] }",
            Deferrable("numbered"), $"{TableSchema}.numbered {{ hold-events: until-approved; approver-role: manager }}",
            Deferrable("positions"), Deferrable("labels"), Deferrable("audited"),
            $"{TableSchema}.audited.updated_at {{ populate: updated-on }}", $"{TableSchema}.audited.updated_by {{ populate: updated-by }}",
            $":root {{ {WritesInOneOperation.Metadata}; user-audit-key: user_id; history-table: {TableSchema}.undo_history; outbox-table: {TableSchema}.undo_outbox; db-refusal: P0001 prefix Entry closed: -> entry_closed }}",
        }.Concat(FilledTableRules).ToArray())).LoadAsync();

        var services = new ServiceCollection();
        services.AddSingleton<HistoryMutationHook>();
        services.AddSingleton<IBeforeCommitMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<IInTransactionMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<IInTransactionMutationHook, DeferredDeltaMutationHook>();
        services.AddSingleton<BeforeCommitMutationHooks>(sp => new BeforeCommitMutationHooks(sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        services.AddSingleton<InTransactionMutationHooks>(sp => new InTransactionMutationHooks(sp.GetServices<IInTransactionMutationHook>().ToArray()));
        _services = services.BuildServiceProvider();

        Mutations = MutationsOver(ConnFactory);
        PolicedMutations = MutationsOver(ConnFactory, new PolicyMutationTransformer());
    }

    protected string Deferrable(string table, string token = "version")
        => $"{TableSchema}.{table} {{ deferrable: enabled; undo-window: 1h; concurrency-token: {token}; history: enabled }}";

    /// <summary>An executor over the loaded model that writes through <paramref name="connections"/>.</summary>
    protected IMutationIntentExecutor MutationsOver(IDbConnFactory connections, params IMutationTransformer[] first)
    {
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = Model, ["connFactory"] = connections,
        })));
        return new MutationIntentExecutor(endpoints, Chain(first), _services);
    }

    private static MutationTransformersWrap Chain(params IMutationTransformer[] first) => new()
    {
        Transformers = [.. first, new TenantMutationTransformer(), new SoftDeleteMutationTransformer(), new ConcurrencyMutationTransformer()],
    };

    /// <summary>The executor with the policy transformer, as every host registers it.</summary>
    protected IMutationIntentExecutor PolicedMutations { get; private set; } = null!;

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        if (!_created) return;
        await DropDatabaseAsync();
    }

    // ---- Undo matches a row by key + concurrency token, so NULL columns cannot fake a conflict ----

    [Fact]
    public async Task UndoInsert_OfRowsWithNullColumns_DeletesThem()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // One change set, two rows: one with every nullable column NULL, one with none.
        var changeSet = await BatchAsync("clients",
            Insert(new() { ["id"] = 1, ["name"] = "Acme", ["note"] = null, ["region"] = null }),
            Insert(new() { ["id"] = 2, ["name"] = "Globex", ["note"] = "n", ["region"] = "west" }));

        var result = await UndoAsync(changeSet);

        result.Should().Be(new DeferredUndoResult(changeSet, 2, 0, false));
        (await CountAsync("clients", "1=1")).Should().Be(0);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    [Fact]
    public async Task UndoInsert_OfARowEditedSince_StillConflictsThroughTheToken()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(Insert("clients", new() { ["id"] = 1, ["name"] = "Acme", ["note"] = null, ["region"] = null }));
        await WriteAsync(Update("clients", new() { ["id"] = 1, ["note"] = "edited", ["version"] = 1 }));

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 0, Conflict("clients", 1, BifrostExecutionError.ConflictCode));
        (await CountAsync("clients", "id = 1 AND note = 'edited'")).Should().Be(1, "a row edited since the import is kept");
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    [Fact]
    public async Task UndoUpdate_RestoresNullColumns()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO clients (id, name, note, region, version) VALUES (1, 'Acme', NULL, NULL, 1)");
        var changeSet = await WriteAsync(Update("clients", new() { ["id"] = 1, ["note"] = "set", ["region"] = "east", ["version"] = 1 }));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("clients", "id = 1 AND note IS NULL AND region IS NULL AND name = 'Acme'")).Should().Be(1);
    }

    [Fact]
    public async Task UndoDelete_RestoresARowWithNullColumns()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO clients (id, name, note, region, version) VALUES (1, 'Acme', NULL, NULL, 1)");
        var changeSet = await WriteAsync(new MutationIntent
        {
            Table = "clients", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["id"] = 1 }, UserContext = new Dictionary<string, object?>(),
        });
        (await CountAsync("clients", "1=1")).Should().Be(0);

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("clients", "id = 1 AND note IS NULL AND region IS NULL AND name = 'Acme'")).Should().Be(1);
    }

    /// <summary>The undo writes back the file reference the row held, which no caller may.</summary>
    [Fact]
    public async Task Undo_RestoresAFileReference_OfAClearedColumnAndOfADeletedRow()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        const string pointer = """{"FileKey":"clients/attachment/1.pdf"}""";
        await ExecAsync($"INSERT INTO clients (id, name, attachment, version) VALUES (1, 'Acme', '{pointer}', 1), (2, 'Globex', '{pointer}', 1)");
        var cleared = await WriteAsync(Update("clients", new() { ["id"] = 1, ["attachment"] = null, ["version"] = 1 }));
        var deleted = await WriteAsync(new MutationIntent
        {
            Table = "clients", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["id"] = 2 }, UserContext = new Dictionary<string, object?>(),
        });
        (await CountAsync("clients", "attachment IS NOT NULL")).Should().Be(0);

        (await UndoAsync(cleared)).Should().Be(new DeferredUndoResult(cleared, 1, 0, false));
        (await UndoAsync(deleted)).Should().Be(new DeferredUndoResult(deleted, 1, 0, false));

        (await CountAsync("clients", $"attachment = '{pointer}'")).Should().Be(2);
    }

    /// <summary>The undo's own tenant and policy check reads the captured values, not the wrapper that marks a file reference.</summary>
    [Fact]
    public async Task Undo_OnATenantTableWithItsOwnStorage_RestoresTheDeletedRowAndItsFile()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        const string pointer = """{"FileKey":"receipts/attachment/1.pdf"}""";
        await ExecAsync($"INSERT INTO receipts (id, account_id, name, attachment, version) VALUES (1, 'acme', 'taxi', '{pointer}', 1)");
        var acme = new Dictionary<string, object?> { ["tenant_id"] = "acme", ["user_id"] = "ann" };
        await PolicedMutations.ExecuteAsync(new MutationIntent
        {
            Table = "receipts", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["id"] = 1 }, UserContext = acme,
        });
        (await CountAsync("receipts", "1=1")).Should().Be(0);
        var changeSet = Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM change_sets"));

        (await new DeferredUndoEngine(Model, ConnFactory, PolicedMutations).UndoAsync(changeSet, acme))
            .Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("receipts", $"account_id = 'acme' AND name = 'taxi' AND attachment = '{pointer}'")).Should().Be(1);
    }

    // ---- A database refusal is a conflict row with its reason, and the undo goes on ----

    [Fact]
    public async Task UndoDelete_OfAProjectWhoseClientIsGone_IsAForeignKeyConflict_AndTheRestIsUndone()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO clients (id, name) VALUES (1, 'Acme'), (2, 'Globex')");
        await ExecAsync("INSERT INTO projects (id, client_id, name) VALUES (1, 1, 'p1'), (2, 2, 'p2')");
        // Project 1 is deleted last, so its restore replays first and is refused first.
        var changeSet = await BatchAsync("projects", Delete(2), Delete(1));
        await ExecAsync("DELETE FROM clients WHERE id = 1");

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 1, Conflict("projects", 1, BifrostExecutionError.ForeignKeyViolationCode));
        (await CountAsync("projects", "id = 2 AND client_id = 2")).Should().Be(1, "the undo went on after the refusal");
        (await CountAsync("projects", "id = 1")).Should().Be(0);
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    [Fact]
    public async Task UndoInsert_OfAClientThatNowHasProjects_IsAForeignKeyConflict_AndTheRestIsUndone()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // Client 1 is imported last, so its delete replays first.
        var changeSet = await BatchAsync("clients",
            Insert(new() { ["id"] = 2, ["name"] = "Globex" }),
            Insert(new() { ["id"] = 1, ["name"] = "Acme" }));
        await ExecAsync("INSERT INTO projects (id, client_id, name) VALUES (10, 1, 'started since the import')");

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 1, Conflict("clients", 1, BifrostExecutionError.ForeignKeyViolationCode));
        (await CountAsync("clients", "id = 1")).Should().Be(1);
        (await CountAsync("clients", "id = 2")).Should().Be(0, "the undo went on after the refusal");
        (await CountAsync("projects", "id = 10")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    [Fact]
    public async Task Undo_OfARowClosedSince_IsAConflictWithTheDeclaredCode_AndTheRestIsUndone()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO clients (id, name, note, version) VALUES (1, 'Acme', 'a', 1), (2, 'Globex', 'b', 1)");
        // Client 1 is written last, so its inverse replays first and is refused first.
        var changeSet = await BatchAsync("clients",
            new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 2, ["note"] = "set", ["version"] = 1 }),
            new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["note"] = "set", ["version"] = 1 }));
        await ExecAsync("UPDATE clients SET name = 'locked' WHERE id = 1");

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 1, Conflict("clients", 1, "client_locked"));
        (await CountAsync("clients", "id = 1 AND note = 'set'")).Should().Be(1);
        (await CountAsync("clients", "id = 2 AND note = 'b'")).Should().Be(1, "the undo went on after the refusal");
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    // ---- Undoing an insert never cascades through rows written since ----

    [Fact]
    public async Task UndoInsert_OfAProjectWithEntriesTrackedSince_IsRefused_AndKeepsTheEntries()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // entries.project_id is ON DELETE CASCADE: deleting the project deletes the entries.
        var changeSet = await BatchAsync("projects",
            Insert(new() { ["id"] = 2, ["name"] = "untouched" }),
            Insert(new() { ["id"] = 1, ["name"] = "imported" }));
        await ExecAsync("INSERT INTO entries (id, project_id, minutes) VALUES (100, 1, 30), (101, 1, 45)");

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 1, Conflict("projects", 1, BifrostExecutionError.ForeignKeyViolationCode));
        (await CountAsync("entries", "project_id = 1")).Should().Be(2, "the time tracked since the import survives the undo");
        (await CountAsync("projects", "id = 1")).Should().Be(1);
        (await CountAsync("projects", "id = 2")).Should().Be(0, "a row nothing references is still undone");
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    [Fact]
    public async Task UndoInsert_OfAParentAndTheChildItImportedWithIt_UndoesBoth_ButNotOneAddedSince()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        // Project 2 references project 1 and came in the same change set: its delete replays
        // first, so project 1 is unreferenced by the time its own delete runs.
        var together = await BatchAsync("projects",
            Insert(new() { ["id"] = 1, ["name"] = "parent" }),
            Insert(new() { ["id"] = 2, ["parent_id"] = 1, ["name"] = "child" }));

        (await UndoAsync(together)).Should().Be(new DeferredUndoResult(together, 2, 0, false));
        (await CountAsync("projects", "1=1")).Should().Be(0);

        // Control: the same parent, referenced by a project added outside the change set.
        var alone = await BatchAsync("projects", Insert(new() { ["id"] = 3, ["name"] = "parent" }));
        await ExecAsync("INSERT INTO projects (id, parent_id, name) VALUES (4, 3, 'added since')");

        ShouldBe(await UndoAsync(alone), alone, 0, Conflict("projects", 3, BifrostExecutionError.ForeignKeyViolationCode));
        (await CountAsync("projects", "id IN (3, 4)")).Should().Be(2);
    }

    // ---- A caller who may not write a table in the set is refused the whole undo ----

    /// <summary>
    /// A caller with no write grant on a table in the change set is refused up front: no
    /// inverse, no claim, no settled event, no terminal state. Before, their undo claimed the
    /// set, recorded their ACCESS_DENIED inverse as a row conflict, suppressed the held event
    /// and ended the set <c>partial</c>, so the editor's own undo was then refused
    /// (HostileHospital's billing clerk). Control: the editor's undo afterwards works.
    /// </summary>
    [Fact]
    public async Task Undo_ByACallerWhoMayNotWriteTheTable_IsRefusedWhole_AndTheEditorsUndoStillWorks()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO notes (id, body, version) VALUES (1, 'original', 1)");
        var changeSet = await WriteAsync(Update("notes", new() { ["id"] = 1, ["body"] = "edited", ["version"] = 1 }));
        await ExecAsync($"INSERT INTO undo_outbox (aggregate, op, payload, created_at, change_set_id, state) VALUES ('notes', 'update', '{{}}', '2026-07-20', {changeSet}, 'pending_hold')");
        var clerk = new Dictionary<string, object?> { ["user_id"] = "clerk", ["roles"] = new[] { "billing_clerk" } };
        var editor = new Dictionary<string, object?> { ["user_id"] = "editor", ["roles"] = new[] { "editor" } };

        var refused = async () => await new DeferredUndoEngine(Model, ConnFactory, PolicedMutations).UndoAsync(changeSet, clerk);

        var error = (await refused.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        error.Message.Should().Be("The caller may not undo this deferred change set.");
        error.Message.Should().NotContain("notes", "the refusal names no table");
        (await StateAsync(changeSet)).Should().Be("held", "the refusal claims nothing");
        (await ScalarAsync($"SELECT reversed_at FROM change_sets WHERE id = {changeSet}")).Should().BeNull();
        (await ScalarAsync($"SELECT state FROM undo_outbox WHERE change_set_id = {changeSet}")).Should().Be("pending_hold",
            "the held event is still held");
        (await CountAsync("undo_outbox", $"change_set_id = {changeSet}")).Should().Be(1, "no compensation was queued");
        (await CountAsync("notes", "id = 1 AND body = 'edited' AND version = 2")).Should().Be(1, "no inverse ran");

        var undone = await new DeferredUndoEngine(Model, ConnFactory, PolicedMutations).UndoAsync(changeSet, editor);

        undone.Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));
        (await StateAsync(changeSet)).Should().Be("undone");
        (await ScalarAsync($"SELECT state FROM undo_outbox WHERE change_set_id = {changeSet}")).Should().Be("suppressed");
        (await CountAsync("notes", "id = 1 AND body = 'original'")).Should().Be(1);
    }

    [Fact]
    public async Task Release_AnswersTheHeldEventsItLetGo_AndLetsThemGoOnce()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO notes (id, body, version) VALUES (1, 'original', 1)");
        var changeSet = await WriteAsync(Update("notes", new() { ["id"] = 1, ["body"] = "edited", ["version"] = 1 }));
        await ExecAsync($"INSERT INTO undo_outbox (aggregate, op, payload, created_at, change_set_id, state) VALUES ('notes', 'update', '{{}}', '2026-07-20', {changeSet}, 'pending_hold')");
        var release = new DeferredOutboxReleaseEngine(Model, ConnFactory);

        (await release.ReleaseAsync(changeSet, DateTimeOffset.UtcNow)).Should().Be(1);
        (await release.ReleaseAsync(changeSet, DateTimeOffset.UtcNow)).Should().Be(0);

        (await StateAsync(changeSet)).Should().Be("released");
        (await ScalarAsync($"SELECT state FROM undo_outbox WHERE change_set_id = {changeSet}")).Should().Be("pending");
    }

    // ---- A resumed undo recognises a restore it already applied, whatever the column types ----

    /// <summary>
    /// The undo restores the deleted row, then the runner dies before it settles the set
    /// (a fault after the restore committed). A resume after the claim lease asks whether each
    /// inverse is already applied by comparing the stored row with the recorded before image.
    /// Every typed column must compare equal to its recorded value, or the resume re-runs the
    /// restore, hits the row it already put back and reports a false conflict.
    /// </summary>
    [Fact]
    public async Task ResumedUndo_OfADelete_RecognisesTheRestoredRow_OfEveryColumnType()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync(TypedSeedSql);
        var changeSet = await WriteAsync(new MutationIntent
        {
            Table = "typed", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["id"] = 1 }, UserContext = new Dictionary<string, object?>(),
        });

        await CrashAfterTheInverseThenResumeAsync(changeSet);

        (await CountAsync("typed", TypedSeedPredicate)).Should().Be(1, "the restore put back the seeded value of every column");
    }

    [Fact]
    public async Task ResumedUndo_OfAnUpdate_RecognisesTheRestoredRow_OfEveryColumnType()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync(TypedSeedSql);
        var changeSet = await WriteAsync(Update("typed", TypedUpdate));

        await CrashAfterTheInverseThenResumeAsync(changeSet);

        (await CountAsync("typed", TypedSeedPredicate)).Should().Be(1, "the restore put back the seeded value of every column");
    }

    protected async Task CrashAfterTheInverseThenResumeAsync(long changeSet)
    {
        var now = DateTimeOffset.UtcNow;
        Func<Task> crashed = () => UndoAsync(changeSet, CrashAfterWrite(1), () => now);
        (await crashed.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode
            .Should().Be(BifrostExecutionError.ConnectionFailedCode);
        (await StateAsync(changeSet)).Should().Be("undoing", "the runner died before it settled the set");

        var later = now + TimeSpan.FromMinutes(6); // past the 5-minute claim lease
        var resumed = await UndoAsync(changeSet, clock: () => later);

        resumed.Should().Be(new DeferredUndoResult(changeSet, 1, 0, false),
            "the restore was already applied: {0}", string.Join(", ", resumed.Conflicts));
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    /// <summary>Runs each write, then <paramref name="afterWrite"/> with the number of writes so far.</summary>
    private sealed class AfterWriteExecutor(IMutationIntentExecutor inner, Func<int, Task> afterWrite) : IMutationIntentExecutor
    {
        private int _writes;

        public async Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            var result = await inner.ExecuteAsync(intent, cancellationToken);
            await afterWrite(++_writes);
            return result;
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    /// <summary>Fails as if the connection dropped after the given write committed.</summary>
    protected IMutationIntentExecutor CrashAfterWrite(int write, IMutationIntentExecutor? mutations = null)
        => new AfterWriteExecutor(mutations ?? Mutations, count => count == write
            ? throw new BifrostExecutionError("The connection dropped.") { ErrorCode = BifrostExecutionError.ConnectionFailedCode }
            : Task.CompletedTask);

    // ---- One change set that writes a row several times: the undo steps back through every write ----

    /// <summary>
    /// The writes of one row, in order: <c>i</c>nsert, <c>u</c>pdate, <c>d</c>elete. The row is there
    /// beforehand unless the first write inserts it. With <paramref name="others"/> each write but the last is
    /// followed by one of another row.
    /// </summary>
    private async Task<long> WriteOneRowAsync(string writes, bool others)
    {
        await ExecAsync("INSERT INTO clients (id, name, note, version) VALUES (2, 'Globex', 'other', 1)");
        if (writes[0] != 'i')
            await ExecAsync("INSERT INTO clients (id, name, note, version) VALUES (1, 'Acme', 'before', 1)");
        var actions = new List<MutationBatchAction>();
        var version = 1;
        for (var i = 0; i < writes.Length; i++)
        {
            switch (writes[i])
            {
                case 'i':
                    actions.Add(Insert(new() { ["id"] = 1, ["name"] = "Acme", ["note"] = $"write {i}" }));
                    version = 1;
                    break;
                case 'u':
                    actions.Add(new(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["note"] = $"write {i}", ["version"] = version++ }));
                    break;
                default:
                    actions.Add(Delete(1));
                    break;
            }
            if (others && i < writes.Length - 1)
                actions.Add(new(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 2, ["note"] = $"between {i}", ["version"] = i + 1 }));
        }
        return await WriteInTurnAsync("clients", actions, new Dictionary<string, object?>());
    }

    /// <summary>Runs the writes one after another in one transaction and returns the change set, which holds each of them.</summary>
    protected async Task<long> WriteInTurnAsync(
        string table, IReadOnlyList<MutationBatchAction> writes, IDictionary<string, object?> user, params IMutationTransformer[] first)
    {
        var before = await LatestChangeSetAsync();
        await new WritesInOneOperation(table, writes).RunAsync(Model, ConnFactory, Chain(first), _services!, user);
        var changeSet = await LatestChangeSetAsync();
        changeSet.Should().NotBe(before, "the operation records a change set");
        (await CountAsync("change_set_deltas", $"change_set_id = {changeSet}")).Should().Be(writes.Count);
        return changeSet;
    }

    private async Task ShouldBeAsBeforeTheSetAsync(string writes)
    {
        (await CountAsync("clients", "id = 1")).Should().Be(writes[0] == 'i' ? 0 : 1);
        (await CountAsync("clients", "id = 1 AND name = 'Acme' AND note = 'before'")).Should().Be(writes[0] == 'i' ? 0 : 1);
        (await CountAsync("clients", "id = 2 AND name = 'Globex' AND note = 'other'")).Should().Be(1);
    }

    public static TheoryData<string, bool> WritesOfOneRow()
    {
        var data = new TheoryData<string, bool>();
        foreach (var writes in new[] { "uu", "iu", "ud", "id", "di", "uuu", "iud", "udiu" })
        {
            data.Add(writes, false);
            data.Add(writes, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(WritesOfOneRow))]
    public async Task Undo_OfASetThatWritesARowSeveralTimes_PutsTheRowBack(string writes, bool others)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteOneRowAsync(writes, others);

        ShouldBe(await UndoAsync(changeSet), changeSet, others ? 2 * writes.Length - 1 : writes.Length);

        await ShouldBeAsBeforeTheSetAsync(writes);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    [Theory]
    [MemberData(nameof(WritesOfOneRow))]
    public async Task ResumedUndo_OfASetThatWritesARowSeveralTimes_FinishesFromEveryStep(string writes, bool others)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var steps = others ? 2 * writes.Length - 1 : writes.Length;
        for (var step = 1; step <= steps; step++)
        {
            await ExecAsync("DELETE FROM clients");
            var changeSet = await WriteOneRowAsync(writes, others);
            await CrashAsync(changeSet, CrashAfterWrite(step));

            ShouldBe(await ResumeAsync(changeSet), changeSet, steps);

            await ShouldBeAsBeforeTheSetAsync(writes);
            (await StateAsync(changeSet)).Should().Be("undone", "the undo stopped after step {0}", step);
        }
    }

    [Theory]
    [InlineData("uu", 2)]
    [InlineData("iu", 2)]
    [InlineData("uuu", 3)]
    public async Task Undo_OfARowWrittenSeveralTimes_KeepsAWriteMadeSince(string writes, int conflicts)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteOneRowAsync(writes, others: false);
        await ForeignEditAsync();

        ShouldBe(await UndoAsync(changeSet), changeSet, 0, Conflicts(conflicts));

        (await CountAsync("clients", "id = 1 AND note = 'foreign'")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    /// <summary>The write lands after the first step of the undo, which either goes on or stops there and is resumed.</summary>
    [Theory]
    [InlineData("uu", false)]
    [InlineData("uu", true)]
    [InlineData("iu", false)]
    [InlineData("iu", true)]
    [InlineData("ud", false)]
    [InlineData("ud", true)]
    [InlineData("id", false)]
    [InlineData("id", true)]
    public async Task Undo_OfARowWrittenSeveralTimes_KeepsAWriteMadeBetweenItsSteps(string writes, bool stops)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteOneRowAsync(writes, others: false);
        DeferredUndoResult result;
        if (stops)
        {
            await CrashAsync(changeSet, CrashAfterWrite(1));
            await ForeignEditAsync();
            result = await ResumeAsync(changeSet);
        }
        else
            result = await UndoAsync(changeSet, new AfterWriteExecutor(Mutations, write => write == 1 ? ForeignEditAsync() : Task.CompletedTask));

        ShouldBe(result, changeSet, 1, Conflicts(1));
        (await CountAsync("clients", "id = 1 AND note = 'foreign'")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    /// <summary>
    /// The set edits or inserts the row, then deletes it. Somebody else takes the key, and their row has the very
    /// version the first write left. The restore is refused, so the step before it must not run on that row.
    /// </summary>
    [Theory]
    [InlineData("ud", 2)]
    [InlineData("id", 1)]
    public async Task Undo_OfADeletedRow_WhoseKeyIsTakenSince_LeavesTheNewRowAlone(string writes, int version)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteOneRowAsync(writes, others: false);
        await ExecAsync($"INSERT INTO clients (id, name, note, version) VALUES (1, 'Initech', 'foreign', {version})");

        ShouldBe(await UndoAsync(changeSet), changeSet, 0, Conflicts(2));

        (await CountAsync("clients", $"id = 1 AND name = 'Initech' AND note = 'foreign' AND version = {version}")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    // ---- A resumed undo knows a restore it ran, though the restore stamped who wrote the row and when ----

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ResumedUndo_OfARowWithAuditColumns_KnowsTheStepItRan(int edits, bool deleted)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var audited = MutationsOver(ConnFactory, new AuditMutationTransformer());
        IDictionary<string, object?> As(string user) => new Dictionary<string, object?> { ["user_id"] = user };
        await ExecAsync("INSERT INTO audited (id, title, updated_at, updated_by, version) VALUES (1, 'before', '2026-01-02 03:04:05', 'zoe', 1)");
        var changeSet = await WriteInTurnAsync("audited",
            Enumerable.Range(1, edits).Select(version => version == edits && deleted
                ? Delete(1)
                : new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["title"] = $"edit {version}", ["version"] = version }))
                .ToArray(),
            As("ann"), new AuditMutationTransformer());
        await CrashAsync(changeSet, CrashAfterWrite(1, audited), As("bob"));

        ShouldBe(await ResumeAsync(changeSet, audited, As("bob")), changeSet, edits);

        (await CountAsync("audited", "id = 1 AND title = 'before' AND updated_by = 'bob'")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    private Task ForeignEditAsync() => ExecAsync("UPDATE clients SET note = 'foreign', version = version + 1 WHERE id = 1");

    private DeferredUndoConflict[] Conflicts(int steps)
        => Enumerable.Repeat(Conflict("clients", 1, BifrostExecutionError.ConflictCode), steps).ToArray();

    /// <summary>Runs an undo that <paramref name="mutations"/> stops partway.</summary>
    protected async Task CrashAsync(long changeSet, IMutationIntentExecutor mutations, IDictionary<string, object?>? user = null)
    {
        Func<Task> crashed = () => UndoAsync(changeSet, mutations, user: user);
        (await crashed.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(BifrostExecutionError.ConnectionFailedCode);
        (await StateAsync(changeSet)).Should().Be("undoing");
    }

    /// <summary>Undoes the set again once the five minutes of the stopped undo's claim are over.</summary>
    protected Task<DeferredUndoResult> ResumeAsync(
        long changeSet, IMutationIntentExecutor? mutations = null, IDictionary<string, object?>? user = null)
        => UndoAsync(changeSet, mutations, () => DateTimeOffset.UtcNow + TimeSpan.FromMinutes(6), user);

    // ---- An undo leaves the columns the database fills to the database, and keeps the row's number ----

    /// <summary>
    /// The restored row must come back under its old number. SQL Server refused that
    /// ("Cannot insert explicit value for identity column ... when IDENTITY_INSERT is set to OFF")
    /// and so did PostgreSQL's GENERATED ALWAYS: the undo answered DATABASE_ERROR and the change
    /// set stayed <c>undoing</c>, so every retry failed the same way.
    /// </summary>
    [Fact]
    public async Task UndoDelete_OfARowTheDatabaseNumbered_PutsItBackUnderItsNumber()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO numbered (title) VALUES ('first'), ('second')");
        var changeSet = await WriteAsync(DeleteOf("numbered", 1));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("numbered", "id = 1 AND title = 'first' AND version = 1")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("undone");
        // The numbering goes on where it was.
        await WriteAsync(Insert("numbered", new() { ["title"] = "third" }));
        (await CountAsync("numbered", "id = 3 AND title = 'third'")).Should().Be(1);
    }

    [Fact]
    public async Task RejectedDelete_OfARowTheDatabaseNumbered_PutsItBackUnderItsNumber()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO numbered (title) VALUES ('first')");
        var changeSet = await WriteAsync(DeleteOf("numbered", 1));

        (await new DeferredReviewQueue(Model, ConnFactory, Mutations, new PolicyEvaluator())
                .RejectAsync(changeSet, new AppIdentity("reviewer", "test", roles: ["manager"])))
            .Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("numbered", "id = 1 AND title = 'first'")).Should().Be(1);
    }

    /// <summary>A set the refused insert left <c>undoing</c> finishes on a later undo.</summary>
    [Fact]
    public async Task ASetLeftUndoing_ByTheRefusedNumber_FinishesOnALaterUndo()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO numbered (title) VALUES ('first')");
        var changeSet = await WriteAsync(DeleteOf("numbered", 1));
        // What the failed undo left behind: a claim whose lease has run out, and no row.
        await ExecAsync($"UPDATE change_sets SET state = 'undoing', reversed_at = '2026-01-01 00:00:00' WHERE id = {changeSet}");

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("numbered", "id = 1 AND title = 'first'")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    /// <summary>Only the undo may supply a generated number: a client's insert is answered by the database as before.</summary>
    [Fact]
    public async Task AnOrdinaryInsert_NamingAGeneratedNumber_IsAnsweredByTheDatabase()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ShouldAnswerASuppliedNumberAsync(77);
    }

    protected async Task ShouldAnswerASuppliedNumberAsync(int id, IMutationIntentExecutor? mutations = null)
    {
        var row = new Dictionary<string, object?> { ["id"] = id, ["title"] = $"chosen {id}" };
        Func<Task>[] inserts =
        [
            () => (mutations ?? Mutations).ExecuteAsync(Insert("numbered", row)),
            () => (mutations ?? Mutations).ExecuteBatchAsync(new MutationBatchIntent
            {
                Table = "numbered", UserContext = new Dictionary<string, object?>(),
                Actions = [Insert(new() { ["id"] = id + 1, ["title"] = $"chosen {id + 1}" })],
            }),
        ];
        foreach (var insert in inserts)
        {
            if (SuppliedNumberRefusal is null)
            {
                await insert();
                continue;
            }
            var refused = (await insert.Should().ThrowAsync<BifrostExecutionError>()).Which;
            refused.ErrorCode.Should().Be(BifrostExecutionError.ColumnReadOnlyCode);
            refused.InnerException!.Message.Should().Contain(SuppliedNumberRefusal);
        }
        (await CountAsync("numbered", $"id IN ({id}, {id + 1})")).Should().Be(SuppliedNumberRefusal is null ? 2 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_OfARowWithAGeneratedNumberBesideItsKey_KeepsTheNumber(bool deleted)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO positions (id, title) VALUES (10, 'first'), (20, 'second')");
        var changeSet = await WriteAsync(deleted
            ? DeleteOf("positions", 10)
            : Update("positions", new() { ["id"] = 10, ["title"] = "edited", ["version"] = 1 }));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("positions", "id = 10 AND title = 'first' AND seq = 1")).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_OfARowWithComputedColumns_LeavesThemToTheDatabase(bool deleted)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await ChangeALabelAsync(deleted);

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("labels", "id = 1 AND title = 'first' AND title_length = 5 AND next_version = version + 1")).Should().Be(1);
    }

    /// <summary>
    /// The undo of an update advances the token, and <c>next_version</c> with it. A resume that
    /// compared the computed column with the image took the restored row for one still to restore,
    /// ran the inverse again and reported a false conflict.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumedUndo_OfARowWithComputedColumns_RecognisesTheRestoredRow(bool deleted)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await CrashAfterTheInverseThenResumeAsync(await ChangeALabelAsync(deleted));

        (await CountAsync("labels", "id = 1 AND title = 'first' AND title_length = 5")).Should().Be(1);
    }

    private async Task<long> ChangeALabelAsync(bool deleted)
    {
        await ExecAsync("INSERT INTO labels (id, title) VALUES (1, 'first')");
        return await WriteAsync(deleted
            ? DeleteOf("labels", 1)
            : Update("labels", new() { ["id"] = 1, ["title"] = "a longer title", ["version"] = 1 }));
    }

    // ---- helpers ----

    protected DeferredUndoConflict Conflict(string table, long id, string reason)
        => new($"{TableSchema}.{table}", $"{{\"id\":{id}}}", reason);

    protected static void ShouldBe(DeferredUndoResult result, long changeSet, int undone, params DeferredUndoConflict[] conflicts)
    {
        result.ChangeSetId.Should().Be(changeSet);
        result.UndoneRows.Should().Be(undone);
        result.ConflictRows.Should().Be(conflicts.Length);
        result.Conflicts.Should().Equal(conflicts);
        result.AlreadyUndone.Should().BeFalse();
    }

    /// <summary>
    /// A resumed undo skips a row whose inverse already ran, judged by comparing the row with
    /// the delta's before image. That compared Convert.ToString of the stored value with the
    /// JSON value, which differ for a datetime ("10/27/2024 2:30:00 AM" vs ISO) or a decimal's
    /// scale, so the resume replayed the inverse against the bumped concurrency token and
    /// reported a false CONFLICT (found by the TypeMuseum scenario on every engine).
    /// </summary>
    [Fact]
    public async Task ResumedUndo_SkipsARowAlreadyReversed_WhoseValuesAreDatetimeAndDecimal()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO readings (id, taken, amount, version) VALUES (1, '2024-10-27 02:30:00.123456', 1234567.8901, 1)");
        var changeSet = await WriteAsync(Update("readings", new() { ["id"] = 1, ["taken"] = "2030-01-02T03:04:05", ["amount"] = 2.5m, ["version"] = 1 }));

        // An undo that reversed the row (the inverse bumps the token too) and then stopped,
        // leaving the set undoing with no live claim.
        await ExecAsync("UPDATE readings SET taken = '2024-10-27 02:30:00.123456', amount = 1234567.8901, version = version + 1 WHERE id = 1");
        await ExecAsync($"UPDATE change_sets SET state = 'undoing', reversed_at = NULL WHERE id = {changeSet}");

        ShouldBe(await UndoAsync(changeSet), changeSet, 1);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    protected static MutationBatchAction Delete(long id) => new(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = id });

    protected static MutationIntent DeleteOf(string table, long id) => new()
    {
        Table = table, Action = MutationIntentAction.Delete,
        Data = new Dictionary<string, object?> { ["id"] = id }, UserContext = new Dictionary<string, object?>(),
    };

    protected static MutationIntent Insert(string table, Dictionary<string, object?> data) => new()
    {
        Table = table, Action = MutationIntentAction.Insert, Data = data, UserContext = new Dictionary<string, object?>(),
    };

    protected static MutationIntent Update(string table, Dictionary<string, object?> data) => new()
    {
        Table = table, Action = MutationIntentAction.Update, Data = data, UserContext = new Dictionary<string, object?>(),
    };

    protected static MutationBatchAction Insert(Dictionary<string, object?> data) => new(MutationIntentAction.Insert, data);

    /// <summary>Runs one write and returns the change set it recorded.</summary>
    protected async Task<long> WriteAsync(MutationIntent intent)
    {
        var before = await LatestChangeSetAsync();
        (await Mutations.ExecuteAsync(intent)).AffectedRows.Should().Be(1);
        var after = await LatestChangeSetAsync();
        after.Should().NotBe(before, "the deferrable write records a change set");
        return after;
    }

    /// <summary>Runs one batch (one transaction) and returns the change set it recorded.</summary>
    protected async Task<long> BatchAsync(string table, params MutationBatchAction[] actions)
    {
        var before = await LatestChangeSetAsync();
        await Mutations.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = table, Actions = actions, UserContext = new Dictionary<string, object?>(),
        });
        var after = await LatestChangeSetAsync();
        after.Should().NotBe(before, "the deferrable batch records a change set");
        return after;
    }

    protected Task<DeferredUndoResult> UndoAsync(
        long changeSet, IMutationIntentExecutor? mutations = null, Func<DateTimeOffset>? clock = null, IDictionary<string, object?>? user = null)
        => new DeferredUndoEngine(Model, ConnFactory, mutations ?? Mutations, clock).UndoAsync(changeSet, user ?? new Dictionary<string, object?>());

    private async Task<long> LatestChangeSetAsync()
        => Convert.ToInt64(await ScalarAsync("SELECT COALESCE(MAX(id), 0) FROM change_sets"));

    protected async Task<string?> StateAsync(long changeSet)
        => (string?)await ScalarAsync($"SELECT state FROM change_sets WHERE id = {changeSet}");

    protected async Task<long> CountAsync(string table, string where)
        => Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE {where}"));

    protected async Task ExecAsync(string sql)
    {
        await using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    protected async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}

public sealed class SqliteDeferredUndoDialectTests : DeferredUndoDialectTestBase
{
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string TableSchema => "main";
    protected override string DateTimeType => "DATETIME";

    protected override string CreateTablesDdl => """
        CREATE TABLE receipts (id INTEGER PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NULL, attachment TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE clients (id INTEGER PRIMARY KEY, name TEXT NOT NULL, note TEXT NULL, region TEXT NULL, attachment TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INTEGER PRIMARY KEY, client_id INTEGER NULL REFERENCES clients(id), parent_id INTEGER NULL REFERENCES projects(id), name TEXT NOT NULL, note TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE entries (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL REFERENCES projects(id) ON DELETE CASCADE, minutes INTEGER NOT NULL CHECK (minutes >= 0), note TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE readings (id INTEGER PRIMARY KEY, taken TEXT NULL, amount NUMERIC NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE undo_outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0, change_set_id INTEGER NULL, state TEXT NULL);
        CREATE TABLE undo_history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL, account_id VARCHAR(40) NULL);
        CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);
        CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL)
        """;

    protected override string TypedTableDdl =>
        "CREATE TABLE typed (id INTEGER PRIMARY KEY, ts TEXT NOT NULL, amount NUMERIC NOT NULL, uid TEXT NOT NULL, blob BLOB NOT NULL, flag INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1)";

    protected override string TypedSeedSql =>
        "INSERT INTO typed (id, ts, amount, uid, blob, flag) VALUES (1, '2026-01-02 03:04:05.123', 12.50, 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11', X'0102FF', 1)";

    protected override string TypedSeedPredicate =>
        "id = 1 AND ts = '2026-01-02 03:04:05.123' AND amount = 12.5 AND uid = 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11' AND blob = X'0102FF' AND flag = 1";

    protected override Dictionary<string, object?> TypedUpdate => new()
    {
        ["id"] = 1, ["version"] = 1, ["ts"] = "2027-05-06 07:08:09", ["amount"] = 99.95m,
        ["uid"] = "0f8fad5b-d9cb-469f-a165-70867728950e", ["blob"] = new byte[] { 9, 8, 7 }, ["flag"] = 0,
    };

    // SQLite numbers only the key, so seq is a plain column here.
    protected override string FilledTablesDdl => """
        CREATE TABLE numbered (id INTEGER PRIMARY KEY, title TEXT NOT NULL UNIQUE, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE positions (id INTEGER PRIMARY KEY, seq INTEGER NOT NULL DEFAULT 1, title TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE labels (id INTEGER PRIMARY KEY, title TEXT NOT NULL, title_length INTEGER GENERATED ALWAYS AS (length(title)) STORED, next_version INTEGER GENERATED ALWAYS AS (version + 1) VIRTUAL, version INTEGER NOT NULL DEFAULT 1)
        """;

    private readonly string _connectionString = $"Data Source=bifrost_undo_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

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

public sealed class PostgresDeferredUndoDialectTests : DeferredUndoDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.Postgres);
    protected override string TableSchema => "public";
    protected override string DateTimeType => "TIMESTAMP";

    protected override string CreateTablesDdl => """
        CREATE TABLE receipts (id INT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NULL, attachment TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE clients (id INT PRIMARY KEY, name TEXT NOT NULL, note TEXT NULL, region TEXT NULL, attachment TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INT PRIMARY KEY, client_id INT NULL REFERENCES clients(id), parent_id INT NULL REFERENCES projects(id), name TEXT NOT NULL, note TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE entries (id INT PRIMARY KEY, project_id INT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, minutes INT NOT NULL CHECK (minutes >= 0), note TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE readings (id INT PRIMARY KEY, taken TIMESTAMP NULL, amount NUMERIC(19,4) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE notes (id INT PRIMARY KEY, body TEXT NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE undo_outbox (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT, created_at TIMESTAMPTZ NOT NULL, dispatched_at TIMESTAMPTZ, attempts INT NOT NULL DEFAULT 0, dead BOOLEAN NOT NULL DEFAULT false, change_set_id BIGINT, state TEXT);
        CREATE TABLE undo_history (id SERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT, changed_at TIMESTAMPTZ NOT NULL, before TEXT, after TEXT, changed_columns TEXT, account_id VARCHAR(40) NULL);
        CREATE TABLE change_sets (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TIMESTAMPTZ NOT NULL, requester TEXT, tenant TEXT, tables TEXT NOT NULL, created_at TIMESTAMPTZ NOT NULL, applied_at TIMESTAMPTZ, reversed_at TIMESTAMPTZ);
        CREATE TABLE change_set_deltas (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, change_set_id BIGINT NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT, after_image TEXT, created_at TIMESTAMPTZ NOT NULL)
        """;

    protected override string TypedTableDdl =>
        "CREATE TABLE typed (id INT PRIMARY KEY, ts TIMESTAMP NOT NULL, tstz TIMESTAMPTZ NOT NULL, amount NUMERIC(10,2) NOT NULL, uid UUID NOT NULL, blob BYTEA NOT NULL, flag BOOLEAN NOT NULL, version INT NOT NULL DEFAULT 1)";

    protected override string TypedSeedSql =>
        "INSERT INTO typed (id, ts, tstz, amount, uid, blob, flag) VALUES (1, '2026-01-02 03:04:05.123456', '2026-01-02 03:04:05.5+02', 12.50, 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11', '\\x0102ff', true)";

    protected override string TypedSeedPredicate =>
        "id = 1 AND ts = '2026-01-02 03:04:05.123456' AND tstz = '2026-01-02 03:04:05.5+02' AND amount = 12.50 " +
        "AND uid = 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11' AND blob = '\\x0102ff'::bytea AND flag";

    protected override Dictionary<string, object?> TypedUpdate => new()
    {
        ["id"] = 1, ["version"] = 1, ["ts"] = new DateTime(2027, 5, 6, 7, 8, 9, 123, DateTimeKind.Unspecified),
        ["tstz"] = new DateTimeOffset(2027, 5, 6, 7, 8, 9, TimeSpan.Zero), ["amount"] = 99.95m,
        ["uid"] = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), ["blob"] = new byte[] { 9, 8, 7 }, ["flag"] = false,
    };

    protected override string FilledTablesDdl => """
        CREATE TABLE numbered (id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY, title TEXT NOT NULL UNIQUE, version INT NOT NULL DEFAULT 1);
        CREATE TABLE positions (id INT PRIMARY KEY, seq INT GENERATED ALWAYS AS IDENTITY, title TEXT NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE labels (id INT PRIMARY KEY, title TEXT NOT NULL, title_length INT GENERATED ALWAYS AS (length(title)) STORED, next_version INT GENERATED ALWAYS AS (version + 1) STORED, version INT NOT NULL DEFAULT 1);
        CREATE TABLE renumbered (id INT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, seq SERIAL, title TEXT NOT NULL, version INT NOT NULL DEFAULT 1)
        """;

    protected override string[] FilledTableRules => [Deferrable("renumbered")];

    protected override string? SuppliedNumberRefusal => "cannot insert a non-DEFAULT value into column \"id\"";

    /// <summary>A SERIAL or GENERATED BY DEFAULT column takes a client's value, so the undo puts the old one back.</summary>
    [Fact]
    public async Task Undo_OfANumberTheClientMayChange_RestoresTheOldNumber()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO renumbered (title) VALUES ('first'), ('second')");
        var changed = await WriteAsync(Update("renumbered", new() { ["id"] = 1, ["seq"] = 50, ["version"] = 1 }));
        var deleted = await WriteAsync(DeleteOf("renumbered", 2));

        (await UndoAsync(changed)).Should().Be(new DeferredUndoResult(changed, 1, 0, false));
        (await UndoAsync(deleted)).Should().Be(new DeferredUndoResult(deleted, 1, 0, false));

        (await CountAsync("renumbered", "id = seq")).Should().Be(2);
    }

    [Fact]
    public async Task Undo_OfARowATriggerRefuses_IsAConflictWithTheDeclaredCode_AndTheRestIsUndone()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO projects (id, name, version) VALUES (1, 'Site', 1)");
        await ExecAsync("INSERT INTO entries (id, project_id, minutes, version) VALUES (1, 1, 10, 1), (2, 1, 20, 1)");
        // Entry 1 is written last, so its inverse replays first and is refused first.
        var changeSet = await BatchAsync("entries",
            new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 2, ["minutes"] = 25, ["version"] = 1 }),
            new MutationBatchAction(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["minutes"] = 15, ["version"] = 1 }));
        await ExecAsync(
            """
            CREATE FUNCTION refuse_entry() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF OLD.id = 1 THEN RAISE EXCEPTION 'Entry closed: it was invoiced.'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER refuse_entry BEFORE UPDATE ON entries FOR EACH ROW EXECUTE FUNCTION refuse_entry();
            """);

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 1, Conflict("entries", 1, "entry_closed"));
        (await CountAsync("entries", "id = 1 AND minutes = 15")).Should().Be(1);
        (await CountAsync("entries", "id = 2 AND minutes = 20")).Should().Be(1, "the undo went on after the refusal");
    }

    /// <summary>Enough rows to share statements: the undo of the batch puts every one of them back.</summary>
    [Fact]
    public async Task Undo_OfABatchThatSharedStatements_RestoresEveryRow()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO projects (id, name, version) VALUES (1, 'Site', 1)");
        await ExecAsync("INSERT INTO entries (id, project_id, minutes, version) SELECT i, 1, i, i FROM generate_series(1, 90) i");
        var before = await ScalarAsync("SELECT string_agg(concat_ws('/', id, project_id, minutes, note), ',' ORDER BY id) FROM entries");
        var changeSet = await BatchAsync("entries",
            Enumerable.Range(1, 50).Select(i => new MutationBatchAction(MutationIntentAction.Update,
                    new Dictionary<string, object?> { ["id"] = i, ["minutes"] = 500 + i, ["version"] = i }))
                .Concat(Enumerable.Range(51, 40).Select(i => Delete(i)))
                .Concat(Enumerable.Range(201, 10).Select(i => Insert(new() { ["id"] = i, ["project_id"] = 1, ["minutes"] = 1 })))
                .ToArray());
        (await CountAsync("entries", "minutes > 500 OR id > 200")).Should().Be(60);

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 100);
        (await ScalarAsync("SELECT string_agg(concat_ws('/', id, project_id, minutes, note), ',' ORDER BY id) FROM entries")).Should().Be(before);
    }

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "undo");
        return new BifrostQL.Ngsql.PostgresDbConnFactory(_db.ConnectionString);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class MySqlDeferredUndoDialectTests : DeferredUndoDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.MySql);
    protected override string TableSchema => _db!.Name;
    protected override string DateTimeType => "DATETIME(6)";

    protected override string CreateTablesDdl => """
        CREATE TABLE receipts (id INT PRIMARY KEY, account_id VARCHAR(40) NOT NULL, name VARCHAR(200) NULL, attachment VARCHAR(1000) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE clients (id INT PRIMARY KEY, name VARCHAR(200) NOT NULL, note VARCHAR(400) NULL, region VARCHAR(100) NULL, attachment VARCHAR(1000) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INT PRIMARY KEY, client_id INT NULL, parent_id INT NULL, name VARCHAR(200) NOT NULL, note VARCHAR(400) NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (client_id) REFERENCES clients(id), FOREIGN KEY (parent_id) REFERENCES projects(id));
        CREATE TABLE entries (id INT PRIMARY KEY, project_id INT NOT NULL, minutes INT NOT NULL CHECK (minutes >= 0), note VARCHAR(400) NULL, version INT NOT NULL DEFAULT 1, FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE);
        CREATE TABLE readings (id INT PRIMARY KEY, taken DATETIME(6) NULL, amount DECIMAL(19,4) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE notes (id INT PRIMARY KEY, body VARCHAR(400) NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE undo_outbox (id BIGINT AUTO_INCREMENT PRIMARY KEY, aggregate VARCHAR(256) NOT NULL, op VARCHAR(16) NOT NULL, payload LONGTEXT NOT NULL, tenant VARCHAR(128) NULL, created_at DATETIME(6) NOT NULL, dispatched_at DATETIME(6) NULL, attempts INT NOT NULL DEFAULT 0, dead TINYINT(1) NOT NULL DEFAULT 0, change_set_id BIGINT NULL, state VARCHAR(32) NULL);
        CREATE TABLE undo_history (id INT AUTO_INCREMENT PRIMARY KEY, entity VARCHAR(256) NOT NULL, entity_id VARCHAR(512) NOT NULL, op VARCHAR(16) NOT NULL, actor VARCHAR(256) NULL, changed_at DATETIME(6) NOT NULL, `before` LONGTEXT NULL, `after` LONGTEXT NULL, changed_columns LONGTEXT NULL, account_id VARCHAR(40) NULL);
        CREATE TABLE change_sets (id BIGINT AUTO_INCREMENT PRIMARY KEY, state VARCHAR(32) NOT NULL, undo_window_expires_at DATETIME(6) NOT NULL, requester VARCHAR(256) NULL, tenant VARCHAR(128) NULL, tables LONGTEXT NOT NULL, created_at DATETIME(6) NOT NULL, applied_at DATETIME(6) NULL, reversed_at DATETIME(6) NULL);
        CREATE TABLE change_set_deltas (id BIGINT AUTO_INCREMENT PRIMARY KEY, change_set_id BIGINT NOT NULL, `table` VARCHAR(256) NOT NULL, pk LONGTEXT NOT NULL, op VARCHAR(16) NOT NULL, inverse_op VARCHAR(16) NOT NULL, before_image LONGTEXT NULL, after_image LONGTEXT NULL, created_at DATETIME(6) NOT NULL)
        """;

    protected override string TypedTableDdl =>
        "CREATE TABLE typed (id INT PRIMARY KEY, ts DATETIME(6) NOT NULL, amount DECIMAL(10,2) NOT NULL, uid CHAR(36) NOT NULL, bytes VARBINARY(16) NOT NULL, flag TINYINT(1) NOT NULL, version INT NOT NULL DEFAULT 1)";

    protected override string TypedSeedSql =>
        "INSERT INTO typed (id, ts, amount, uid, bytes, flag) VALUES (1, '2026-01-02 03:04:05.123456', 12.50, 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11', X'0102FF', 1)";

    protected override string TypedSeedPredicate =>
        "id = 1 AND ts = '2026-01-02 03:04:05.123456' AND amount = 12.50 AND uid = 'd3b07384-d9a0-4c5b-9b0e-3a8b5f0e9c11' AND bytes = X'0102FF' AND flag = 1";

    protected override Dictionary<string, object?> TypedUpdate => new()
    {
        ["id"] = 1, ["version"] = 1, ["ts"] = new DateTime(2027, 5, 6, 7, 8, 9, 123, DateTimeKind.Unspecified), ["amount"] = 99.95m,
        ["uid"] = "0f8fad5b-d9cb-469f-a165-70867728950e", ["bytes"] = new byte[] { 9, 8, 7 }, ["flag"] = false,
    };

    protected override string FilledTablesDdl => """
        CREATE TABLE numbered (id INT AUTO_INCREMENT PRIMARY KEY, title VARCHAR(200) NOT NULL UNIQUE, version INT NOT NULL DEFAULT 1);
        CREATE TABLE positions (id INT PRIMARY KEY, seq INT NOT NULL AUTO_INCREMENT UNIQUE, title VARCHAR(200) NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE labels (id INT PRIMARY KEY, title VARCHAR(200) NOT NULL, title_length INT GENERATED ALWAYS AS (CHAR_LENGTH(title)) STORED, next_version INT GENERATED ALWAYS AS (version + 1) VIRTUAL, version INT NOT NULL DEFAULT 1)
        """;

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "undo");
        await _db.ExecuteAsync("SET SESSION sql_mode=''; " +
            "CREATE TABLE posts (id INT PRIMARY KEY, title VARCHAR(200) NOT NULL, posted DATETIME NOT NULL DEFAULT '0000-00-00 00:00:00', " +
            "trashed DATETIME NULL, version INT NOT NULL DEFAULT 1); " +
            "INSERT INTO posts (id, title, trashed) VALUES (1, 'draft', '0000-00-00 00:00:00'); SET SESSION sql_mode=DEFAULT;");
        return new BifrostQL.MySql.MySqlDbConnFactory(_db.ConnectionString);
    }

    protected override string[] FilledTableRules => [Deferrable("posts")];

    // ---- A zero date reads as null, which its NOT NULL column does not take back ----

    private const string Draft = "id = 1 AND title = 'draft' AND CAST(posted AS CHAR) = '0000-00-00 00:00:00'";

    [Fact]
    public async Task UndoUpdate_OfARowWithAZeroDate_LeavesTheDateAsItIs()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(Update("posts", new() { ["id"] = 1, ["title"] = "edited", ["version"] = 1 }));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("posts", Draft + " AND CAST(trashed AS CHAR) = '0000-00-00 00:00:00'")).Should().Be(1);
    }

    [Fact]
    public async Task ResumedUndo_OfARowWithAZeroDate_SeesItsInverseApplied()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(Update("posts", new() { ["id"] = 1, ["title"] = "edited", ["version"] = 1 }));

        await CrashAfterTheInverseThenResumeAsync(changeSet);

        (await CountAsync("posts", Draft)).Should().Be(1);
    }

    [Fact]
    public async Task UndoDelete_OfARowWithAZeroDate_StoresTheDeclaredDefaultWhereTheServerTakesIt()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(DeleteOf("posts", 1));

        (await UndoAsync(changeSet, MutationsOver(new PermissiveSessions(ConnFactory))))
            .Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("posts", Draft)).Should().Be(1);
    }

    /// <summary>
    /// In strict mode MySQL stores the column's zero default only while its binary log is on (its own
    /// default, and CI's server); with the log off (docker-compose.test.yml) the row can't come back.
    /// </summary>
    [Fact]
    public async Task UndoDelete_OfARowWithAZeroDate_InStrictModeRestoresItOrReportsAConflict()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(DeleteOf("posts", 1));

        var result = await UndoAsync(changeSet);

        if (Convert.ToInt64(await ScalarAsync("SELECT @@log_bin")) == 1)
        {
            result.Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));
            (await CountAsync("posts", Draft)).Should().Be(1);
            return;
        }
        ShouldBe(result, changeSet, 0, Conflict("posts", 1, BifrostExecutionError.InvalidValueCode));
        (await CountAsync("posts", "1 = 1")).Should().Be(0);
    }

    /// <summary>Sessions as on a server whose own sql_mode permits the zero date.</summary>
    private sealed class PermissiveSessions(IDbConnFactory inner) : IDbConnFactory
    {
        public BifrostQL.Core.QueryModel.ISqlDialect Dialect => inner.Dialect;
        public ISchemaReader SchemaReader => inner.SchemaReader;
        public ITypeMapper TypeMapper => inner.TypeMapper;

        public System.Data.Common.DbConnection GetConnection()
        {
            var connection = inner.GetConnection();
            connection.StateChange += (_, change) =>
            {
                if (change.CurrentState != System.Data.ConnectionState.Open) return;
                using var command = connection.CreateCommand();
                command.CommandText = "SET SESSION sql_mode=''";
                command.ExecuteNonQuery();
            };
            return connection;
        }
    }

    /// <summary>MySQL takes no zero date in strict mode, so the row keeps its date and the undo says so.</summary>
    [Fact]
    public async Task UndoUpdate_ThatGaveAZeroDateAValue_IsAConflict()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(Update("posts", new()
        {
            ["id"] = 1, ["title"] = "published", ["posted"] = new DateTime(2026, 1, 2, 3, 4, 5), ["version"] = 1,
        }));

        ShouldBe(await UndoAsync(changeSet), changeSet, 0, Conflict("posts", 1, BifrostExecutionError.InvalidValueCode));

        (await CountAsync("posts", "title = 'published' AND posted = '2026-01-02 03:04:05'")).Should().Be(1);
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

/// <summary>
/// SQL Server has no RETURNING clause, so the change-set store reads its generated id back with
/// <c>SCOPE_IDENTITY()</c>. A parameterized INSERT runs inside <c>sp_executesql</c>, its own scope,
/// so that read must share the INSERT's batch: from a second command it returned NULL and every
/// write to a deferrable table failed with "Deferred change-set store did not return its generated
/// identity."
/// </summary>
public class SqlServerDeferredUndoDialectTests : DeferredUndoDialectTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.SqlServer);
    protected override string TableSchema => "dbo";
    protected override string DateTimeType => "DATETIME2";

    protected override string CreateTablesDdl => """
        CREATE TABLE receipts (id INT PRIMARY KEY, account_id NVARCHAR(40) NOT NULL, name NVARCHAR(200) NULL, attachment NVARCHAR(1000) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE clients (id INT PRIMARY KEY, name NVARCHAR(200) NOT NULL, note NVARCHAR(400) NULL, region NVARCHAR(100) NULL, attachment NVARCHAR(1000) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INT PRIMARY KEY, client_id INT NULL REFERENCES clients(id), parent_id INT NULL REFERENCES projects(id), name NVARCHAR(200) NOT NULL, note NVARCHAR(400) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE entries (id INT PRIMARY KEY, project_id INT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, minutes INT NOT NULL CHECK (minutes >= 0), note NVARCHAR(400) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE readings (id INT PRIMARY KEY, taken DATETIME2 NULL, amount DECIMAL(19,4) NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE notes (id INT PRIMARY KEY, body NVARCHAR(400) NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE undo_outbox (id BIGINT IDENTITY(1,1) PRIMARY KEY, aggregate NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL, payload NVARCHAR(MAX) NOT NULL, tenant NVARCHAR(128) NULL, created_at DATETIME2 NOT NULL, dispatched_at DATETIME2 NULL, attempts INT NOT NULL DEFAULT 0, dead BIT NOT NULL DEFAULT 0, change_set_id BIGINT NULL, state NVARCHAR(32) NULL);
        CREATE TABLE undo_history (id INT IDENTITY(1,1) PRIMARY KEY, entity NVARCHAR(256) NOT NULL, entity_id NVARCHAR(512) NOT NULL, op NVARCHAR(16) NOT NULL, actor NVARCHAR(256) NULL, changed_at DATETIME2 NOT NULL, before NVARCHAR(MAX) NULL, after NVARCHAR(MAX) NULL, changed_columns NVARCHAR(MAX) NULL, account_id VARCHAR(40) NULL);
        CREATE TABLE change_sets (id BIGINT IDENTITY(1,1) PRIMARY KEY, state NVARCHAR(32) NOT NULL, undo_window_expires_at DATETIME2 NOT NULL, requester NVARCHAR(256) NULL, tenant NVARCHAR(128) NULL, tables NVARCHAR(MAX) NOT NULL, created_at DATETIME2 NOT NULL, applied_at DATETIME2 NULL, reversed_at DATETIME2 NULL);
        CREATE TABLE change_set_deltas (id BIGINT IDENTITY(1,1) PRIMARY KEY, change_set_id BIGINT NOT NULL, [table] NVARCHAR(256) NOT NULL, pk NVARCHAR(MAX) NOT NULL, op NVARCHAR(16) NOT NULL, inverse_op NVARCHAR(16) NOT NULL, before_image NVARCHAR(MAX) NULL, after_image NVARCHAR(MAX) NULL, created_at DATETIME2 NOT NULL)
        """;

    protected override string TypedTableDdl =>
        "CREATE TABLE typed (id INT PRIMARY KEY, ts DATETIME2(7) NOT NULL, tstz DATETIMEOFFSET NOT NULL, amount DECIMAL(10,2) NOT NULL, uid UNIQUEIDENTIFIER NOT NULL, blob VARBINARY(16) NOT NULL, flag BIT NOT NULL, version INT NOT NULL DEFAULT 1)";

    protected override string TypedSeedSql =>
        "INSERT INTO typed (id, ts, tstz, amount, uid, blob, flag) VALUES (1, '2026-01-02T03:04:05.1234567', '2026-01-02T03:04:05.5+02:00', 12.50, 'D3B07384-D9A0-4C5B-9B0E-3A8B5F0E9C11', 0x0102FF, 1)";

    protected override string TypedSeedPredicate =>
        "id = 1 AND ts = '2026-01-02T03:04:05.1234567' AND tstz = '2026-01-02T03:04:05.5+02:00' AND amount = 12.50 " +
        "AND uid = 'D3B07384-D9A0-4C5B-9B0E-3A8B5F0E9C11' AND blob = 0x0102FF AND flag = 1";

    protected override Dictionary<string, object?> TypedUpdate => new()
    {
        ["id"] = 1, ["version"] = 1, ["ts"] = new DateTime(2027, 5, 6, 7, 8, 9, 123, DateTimeKind.Unspecified),
        ["tstz"] = new DateTimeOffset(2027, 5, 6, 7, 8, 9, TimeSpan.FromHours(-5)), ["amount"] = 99.95m,
        ["uid"] = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), ["blob"] = new byte[] { 9, 8, 7 }, ["flag"] = false,
    };

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "undo");
        return CreateFactory(_db.ConnectionString);
    }

    protected override string FilledTablesDdl => """
        CREATE TABLE numbered (id INT IDENTITY(1,1) PRIMARY KEY, title NVARCHAR(200) NOT NULL UNIQUE, version INT NOT NULL DEFAULT 1);
        CREATE TABLE positions (id INT PRIMARY KEY, seq INT IDENTITY(1,1) NOT NULL, title NVARCHAR(200) NOT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE labels (id INT PRIMARY KEY, title NVARCHAR(200) NOT NULL, title_length AS LEN(title), next_version AS version + 1 PERSISTED, version INT NOT NULL DEFAULT 1);
        CREATE TABLE stamped (id INT IDENTITY(1,1) PRIMARY KEY, title NVARCHAR(200) NOT NULL, stamp ROWVERSION);
        CREATE TABLE periods (id INT PRIMARY KEY, title NVARCHAR(200) NOT NULL, version INT NOT NULL DEFAULT 1, valid_from DATETIME2 GENERATED ALWAYS AS ROW START NOT NULL, valid_to DATETIME2 GENERATED ALWAYS AS ROW END NOT NULL, PERIOD FOR SYSTEM_TIME (valid_from, valid_to)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.periods_history))
        """;

    protected override string[] FilledTableRules => [Deferrable("stamped", "stamp"), Deferrable("periods")];

    protected override string? SuppliedNumberRefusal => "Cannot insert explicit value for identity column";

    /// <summary>The concurrency token the docs recommend here: the database assigns it on every write.</summary>
    [Theory]
    [InlineData(MutationIntentAction.Insert)]
    [InlineData(MutationIntentAction.Update)]
    [InlineData(MutationIntentAction.Delete)]
    public async Task Undo_OfARowWhoseTokenIsARowversion_LeavesTheTokenToTheDatabase(MutationIntentAction written)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var changeSet = await ChangeAStampedRowAsync(written);

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("stamped", "id = 1 AND title = 'first'")).Should().Be(1);
        (await CountAsync("stamped", "1 = 1")).Should().Be(1);
    }

    [Theory]
    [InlineData(MutationIntentAction.Update)]
    [InlineData(MutationIntentAction.Delete)]
    public async Task ResumedUndo_OfARowWhoseTokenIsARowversion_RecognisesTheRestoredRow(MutationIntentAction written)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await CrashAfterTheInverseThenResumeAsync(await ChangeAStampedRowAsync(written));

        (await CountAsync("stamped", "id = 1 AND title = 'first'")).Should().Be(1);
    }

    /// <summary>Every step gives the row a stamp no image holds, so each is matched by the stamp the step before it left.</summary>
    [Theory]
    [InlineData(MutationIntentAction.Insert, false)]
    [InlineData(MutationIntentAction.Insert, true)]
    [InlineData(MutationIntentAction.Update, false)]
    [InlineData(MutationIntentAction.Update, true)]
    public async Task Undo_OfARowWrittenThenDeleted_WhoseTokenIsARowversion_PutsItBack(MutationIntentAction written, bool stops)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO stamped (title) VALUES ('first')");
        var isInsert = written == MutationIntentAction.Insert;
        var changeSet = await WriteInTurnAsync("stamped",
            [isInsert
                ? Insert(new() { ["title"] = "second" })
                : new MutationBatchAction(written, new Dictionary<string, object?>
                {
                    ["id"] = 1, ["title"] = "edited", ["stamp"] = await ScalarAsync("SELECT stamp FROM stamped WHERE id = 1"),
                }),
            Delete(isInsert ? 2 : 1)], new Dictionary<string, object?>());
        if (stops)
            await CrashAsync(changeSet, CrashAfterWrite(1));

        ShouldBe(await (stops ? ResumeAsync(changeSet) : UndoAsync(changeSet)), changeSet, 2);

        (await CountAsync("stamped", "id = 1 AND title = 'first'")).Should().Be(1);
        (await CountAsync("stamped", "1 = 1")).Should().Be(1);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    private async Task<long> ChangeAStampedRowAsync(MutationIntentAction written)
    {
        await ExecAsync("INSERT INTO stamped (title) VALUES ('first')");
        return await WriteAsync(written switch
        {
            MutationIntentAction.Insert => Insert("stamped", new() { ["title"] = "second" }),
            MutationIntentAction.Update => Update("stamped", new()
            {
                ["id"] = 1, ["title"] = "edited", ["stamp"] = await ScalarAsync("SELECT stamp FROM stamped WHERE id = 1"),
            }),
            _ => DeleteOf("stamped", 1),
        });
    }

    /// <summary>A delete may name the version it read, as base64 text, and must match only that version.</summary>
    [Fact]
    public async Task ADelete_NamingARowversion_ComparesItWithTheStoredOne()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO stamped (title) VALUES ('first')");
        async Task<int?> DeleteAt(string stamp) => (await Mutations.ExecuteAsync(new MutationIntent
        {
            Table = "stamped", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["id"] = 1, ["stamp"] = stamp }, UserContext = new Dictionary<string, object?>(),
        })).AffectedRows;
        async Task<string> StampAsync() => Convert.ToBase64String((byte[])(await ScalarAsync("SELECT stamp FROM stamped WHERE id = 1"))!);
        var stale = await StampAsync();
        await ExecAsync("UPDATE stamped SET title = 'edited' WHERE id = 1");

        (await DeleteAt(stale)).Should().Be(0);
        (await DeleteAt(await StampAsync())).Should().Be(1);
    }

    /// <summary>The period columns of a system-versioned table, which only the database may write.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_OfARowInASystemVersionedTable_LeavesItsPeriodToTheDatabase(bool deleted)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO periods (id, title) VALUES (1, 'first')");
        var changeSet = await WriteAsync(deleted
            ? DeleteOf("periods", 1)
            : Update("periods", new() { ["id"] = 1, ["title"] = "edited", ["version"] = 1 }));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("periods", "id = 1 AND title = 'first'")).Should().Be(1);
        Model.GetTableFromDbName("periods").ColumnLookup["valid_from"].RequiresInsertValue
            .Should().BeFalse("an insert cannot supply it");
    }

    /// <summary>
    /// A restore that fails ends its permission to supply numbers with it, on the one connection
    /// of the pool: whether the insert's error leaves the batch running (a unique key) or ends
    /// batch and transaction (a trigger that throws).
    /// </summary>
    [Fact]
    public async Task AFailedRestore_LeavesNoPermissionToSupplyNumbers()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var onePooledConnection = CreateFactory(_db!.ConnectionString + ";Max Pool Size=1");
        var mutations = MutationsOver(onePooledConnection);
        Task<DeferredUndoResult> Undo(long id, DateTimeOffset at)
            => new DeferredUndoEngine(Model, onePooledConnection, mutations, () => at).UndoAsync(id, new Dictionary<string, object?>());
        var now = DateTimeOffset.UtcNow;
        await ExecAsync("INSERT INTO numbered (title) VALUES ('taken'), ('refused')");
        var taken = await WriteAsync(DeleteOf("numbered", 1));
        var refused = await WriteAsync(DeleteOf("numbered", 2));
        await ExecAsync("INSERT INTO numbered (title) VALUES ('taken')");

        ShouldBe(await Undo(taken, now), taken, 0, Conflict("numbered", 1, BifrostExecutionError.ConflictCode));
        await ShouldAnswerASuppliedNumberAsync(70, mutations);

        await ExecAsync("CREATE TRIGGER numbered_refuses ON numbered AFTER INSERT AS THROW 50001, 'Not today.', 1");
        var thrown = (await FluentActions.Awaiting(() => Undo(refused, now)).Should().ThrowAsync<BifrostExecutionError>()).Which;
        thrown.InnerException!.Message.Should().Contain("Not today.", "the insert itself ran");
        await ShouldAnswerASuppliedNumberAsync(80, mutations);

        await ExecAsync("DROP TRIGGER numbered_refuses");
        (await Undo(refused, now + TimeSpan.FromMinutes(6))).Should().Be(new DeferredUndoResult(refused, 1, 0, false));
        (await CountAsync("numbered", "id = 2 AND title = 'refused'")).Should().Be(1);
    }

    /// <summary>
    /// SET IDENTITY_INSERT needs ALTER on the table, which a login that only reads and writes rows
    /// lacks. The undo says so, keeps the set, and finishes once the login has it.
    /// </summary>
    [Fact]
    public async Task UndoDelete_ByALoginWithoutAlter_IsPermissionDenied_AndFinishesOnceGranted()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("CREATE USER clerk WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER clerk; ALTER ROLE db_datawriter ADD MEMBER clerk");
        await ExecAsync("INSERT INTO numbered (title) VALUES ('first')");
        var changeSet = await WriteAsync(DeleteOf("numbered", 1));
        // Not pooled: a session that changed its user cannot be handed out again.
        var clerk = new Infrastructure.SessionSqlServerFactory(_db!.ConnectionString + ";Pooling=false", "EXECUTE AS USER = 'clerk'");
        Task<DeferredUndoResult> Undo(DateTimeOffset at)
            => new DeferredUndoEngine(Model, clerk, MutationsOver(clerk), () => at).UndoAsync(changeSet, new Dictionary<string, object?>());
        var now = DateTimeOffset.UtcNow;

        var denied = (await FluentActions.Awaiting(() => Undo(now)).Should().ThrowAsync<BifrostExecutionError>()).Which;

        denied.ErrorCode.Should().Be(BifrostExecutionError.PermissionDeniedCode);
        denied.Message.Should().Be(BifrostExecutionError.PermissionDeniedMessage);
        (await StateAsync(changeSet)).Should().Be("undoing");
        (await CountAsync("numbered", "1 = 1")).Should().Be(0);

        await ExecAsync("GRANT ALTER ON numbered TO clerk");
        (await Undo(now + TimeSpan.FromMinutes(6))).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));
        (await CountAsync("numbered", "id = 1 AND title = 'first'")).Should().Be(1);
    }

    // Taken for the change set's id, the 42 would put the write's deltas under a set that is not there.
    [Fact]
    public async Task A_result_a_trigger_returns_is_not_taken_for_the_change_set()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("CREATE TRIGGER change_sets_talks ON change_sets AFTER INSERT AS SELECT 42");

        var changeSet = await WriteAsync(Insert("clients", new() { ["id"] = 1, ["name"] = "Acme" }));

        (await CountAsync("change_set_deltas", $"change_set_id = {changeSet}")).Should().Be(1);
        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));
    }

    protected virtual IDbConnFactory CreateFactory(string connectionString) => new BifrostQL.SqlServer.SqlServerDbConnFactory(connectionString);

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

/// <summary>
/// The same facts where every connection opens with <c>SET NOCOUNT ON</c>: an undo claims, renews
/// and closes a change set by the rows its UPDATE changed, which the driver then does not report (#206).
/// </summary>
public sealed class SqlServerNoCountDeferredUndoDialectTests : SqlServerDeferredUndoDialectTests
{
    protected override IDbConnFactory CreateFactory(string connectionString) => new Infrastructure.NoCountSqlServerFactory(connectionString);
}
