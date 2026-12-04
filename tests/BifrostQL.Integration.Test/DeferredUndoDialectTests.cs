using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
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
    private string? _dbName;
    private ServiceProvider? _services;

    protected IDbConnFactory ConnFactory { get; private set; } = null!;
    protected IDbModel Model { get; private set; } = null!;
    protected IMutationIntentExecutor Mutations { get; private set; } = null!;

    protected abstract bool Available { get; }
    protected abstract string TableSchema { get; }
    protected abstract string CreateTablesDdl { get; }
    protected abstract Task CreateDatabaseAsync(string dbName);
    protected abstract Task DropDatabaseAsync(string dbName);
    protected abstract IDbConnFactory CreateConnFactory(string dbName);

    public async Task InitializeAsync()
    {
        if (!Available) return;
        _dbName = $"bifrost_undo_{Guid.NewGuid():N}";
        await CreateDatabaseAsync(_dbName);
        ConnFactory = CreateConnFactory(_dbName);
        foreach (var statement in CreateTablesDdl.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await ExecAsync(statement);

        string Deferrable(string table) =>
            $"{TableSchema}.{table} {{ deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }}";
        Model = await new DbModelLoader(ConnFactory, new MetadataLoader(new[]
        {
            Deferrable("clients"), Deferrable("projects"), Deferrable("entries"),
            $":root {{ history-table: {TableSchema}.undo_history }}",
        })).LoadAsync();

        var services = new ServiceCollection();
        services.AddSingleton<HistoryMutationHook>();
        services.AddSingleton<IBeforeCommitMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<IInTransactionMutationHook>(sp => sp.GetRequiredService<HistoryMutationHook>());
        services.AddSingleton<IInTransactionMutationHook, DeferredDeltaMutationHook>();
        services.AddSingleton<BeforeCommitMutationHooks>(sp => new BeforeCommitMutationHooks(sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        services.AddSingleton<InTransactionMutationHooks>(sp => new InTransactionMutationHooks(sp.GetServices<IInTransactionMutationHook>().ToArray()));
        _services = services.BuildServiceProvider();

        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = Model, ["connFactory"] = ConnFactory,
        })));
        Mutations = new MutationIntentExecutor(endpoints, new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new TenantMutationTransformer(), new SoftDeleteMutationTransformer(), new ConcurrencyMutationTransformer() },
        }, _services);
    }

    public async Task DisposeAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        if (_dbName is null) return;
        await DropDatabaseAsync(_dbName);
    }

    // ---- Undo matches a row by key + concurrency token, so NULL columns cannot fake a conflict ----

    [SkippableFact]
    public async Task UndoInsert_OfRowsWithNullColumns_DeletesThem()
    {
        Skip.IfNot(Available, "test database environment variable not set");
        // One change set, two rows: one with every nullable column NULL, one with none.
        var changeSet = await BatchAsync("clients",
            Insert(new() { ["id"] = 1, ["name"] = "Acme", ["note"] = null, ["region"] = null }),
            Insert(new() { ["id"] = 2, ["name"] = "Globex", ["note"] = "n", ["region"] = "west" }));

        var result = await UndoAsync(changeSet);

        result.Should().Be(new DeferredUndoResult(changeSet, 2, 0, false));
        (await CountAsync("clients", "1=1")).Should().Be(0);
        (await StateAsync(changeSet)).Should().Be("undone");
    }

    [SkippableFact]
    public async Task UndoInsert_OfARowEditedSince_StillConflictsThroughTheToken()
    {
        Skip.IfNot(Available, "test database environment variable not set");
        var changeSet = await WriteAsync(Insert("clients", new() { ["id"] = 1, ["name"] = "Acme", ["note"] = null, ["region"] = null }));
        await WriteAsync(Update("clients", new() { ["id"] = 1, ["note"] = "edited", ["version"] = 1 }));

        var result = await UndoAsync(changeSet);

        ShouldBe(result, changeSet, 0, Conflict("clients", 1, BifrostExecutionError.ConflictCode));
        (await CountAsync("clients", "id = 1 AND note = 'edited'")).Should().Be(1, "a row edited since the import is kept");
        (await StateAsync(changeSet)).Should().Be("partial");
    }

    [SkippableFact]
    public async Task UndoUpdate_RestoresNullColumns()
    {
        Skip.IfNot(Available, "test database environment variable not set");
        await ExecAsync("INSERT INTO clients (id, name, note, region, version) VALUES (1, 'Acme', NULL, NULL, 1)");
        var changeSet = await WriteAsync(Update("clients", new() { ["id"] = 1, ["note"] = "set", ["region"] = "east", ["version"] = 1 }));

        (await UndoAsync(changeSet)).Should().Be(new DeferredUndoResult(changeSet, 1, 0, false));

        (await CountAsync("clients", "id = 1 AND note IS NULL AND region IS NULL AND name = 'Acme'")).Should().Be(1);
    }

    [SkippableFact]
    public async Task UndoDelete_RestoresARowWithNullColumns()
    {
        Skip.IfNot(Available, "test database environment variable not set");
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

    // ---- A database refusal is a conflict row with its reason, and the undo goes on ----

    [SkippableFact]
    public async Task UndoDelete_OfAProjectWhoseClientIsGone_IsAForeignKeyConflict_AndTheRestIsUndone()
    {
        Skip.IfNot(Available, "test database environment variable not set");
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

    [SkippableFact]
    public async Task UndoInsert_OfAClientThatNowHasProjects_IsAForeignKeyConflict_AndTheRestIsUndone()
    {
        Skip.IfNot(Available, "test database environment variable not set");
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

    // ---- Undoing an insert never cascades through rows written since ----

    [SkippableFact]
    public async Task UndoInsert_OfAProjectWithEntriesTrackedSince_IsRefused_AndKeepsTheEntries()
    {
        Skip.IfNot(Available, "test database environment variable not set");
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

    [SkippableFact]
    public async Task UndoInsert_OfAParentAndTheChildItImportedWithIt_UndoesBoth_ButNotOneAddedSince()
    {
        Skip.IfNot(Available, "test database environment variable not set");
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

    protected static MutationBatchAction Delete(long id) => new(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = id });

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

    protected Task<DeferredUndoResult> UndoAsync(long changeSet, IMutationIntentExecutor? mutations = null, Func<DateTimeOffset>? clock = null)
        => new DeferredUndoEngine(Model, ConnFactory, mutations ?? Mutations, clock).UndoAsync(changeSet, new Dictionary<string, object?>());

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

    protected override string CreateTablesDdl => """
        CREATE TABLE clients (id INTEGER PRIMARY KEY, name TEXT NOT NULL, note TEXT NULL, region TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INTEGER PRIMARY KEY, client_id INTEGER NULL REFERENCES clients(id), parent_id INTEGER NULL REFERENCES projects(id), name TEXT NOT NULL, note TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE entries (id INTEGER PRIMARY KEY, project_id INTEGER NOT NULL REFERENCES projects(id) ON DELETE CASCADE, minutes INTEGER NOT NULL CHECK (minutes >= 0), note TEXT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE undo_history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);
        CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);
        CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL)
        """;

    private static string ConnectionString(string dbName) => $"Data Source={dbName};Mode=Memory;Cache=Shared";

    protected override async Task CreateDatabaseAsync(string dbName)
    {
        _keepAlive = new SqliteConnection(ConnectionString(dbName));
        await _keepAlive.OpenAsync();
    }

    protected override async Task DropDatabaseAsync(string dbName)
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }

    protected override IDbConnFactory CreateConnFactory(string dbName) => new SqliteDbConnFactory(ConnectionString(dbName));
}

public sealed class PostgresDeferredUndoDialectTests : DeferredUndoDialectTestBase
{
    private static string? Master => Environment.GetEnvironmentVariable("BIFROST_TEST_POSTGRES");

    protected override bool Available => Master is not null;
    protected override string TableSchema => "public";

    protected override string CreateTablesDdl => """
        CREATE TABLE clients (id INT PRIMARY KEY, name TEXT NOT NULL, note TEXT NULL, region TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE projects (id INT PRIMARY KEY, client_id INT NULL REFERENCES clients(id), parent_id INT NULL REFERENCES projects(id), name TEXT NOT NULL, note TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE entries (id INT PRIMARY KEY, project_id INT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, minutes INT NOT NULL CHECK (minutes >= 0), note TEXT NULL, version INT NOT NULL DEFAULT 1);
        CREATE TABLE undo_history (id SERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT, changed_at TIMESTAMPTZ NOT NULL, before TEXT, after TEXT, changed_columns TEXT);
        CREATE TABLE change_sets (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TIMESTAMPTZ NOT NULL, requester TEXT, tenant TEXT, tables TEXT NOT NULL, created_at TIMESTAMPTZ NOT NULL, applied_at TIMESTAMPTZ, reversed_at TIMESTAMPTZ);
        CREATE TABLE change_set_deltas (id BIGINT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, change_set_id BIGINT NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT, after_image TEXT, created_at TIMESTAMPTZ NOT NULL)
        """;

    protected override async Task CreateDatabaseAsync(string dbName)
    {
        await using var conn = new Npgsql.NpgsqlConnection(Master);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override Task DropDatabaseAsync(string dbName) => TestDatabaseDrop.PostgresAsync(Master!, dbName);

    protected override IDbConnFactory CreateConnFactory(string dbName)
        => new BifrostQL.Ngsql.PostgresDbConnFactory(
            new Npgsql.NpgsqlConnectionStringBuilder(Master!) { Database = dbName }.ConnectionString);
}
