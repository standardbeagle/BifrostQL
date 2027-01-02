using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Statewalk.Driver;

return await DriverHost.RunAsync(new UndoRepeatedRowDriver(postgres: args is ["postgres"]));

/// <summary>
/// Drives models/undo-repeated-row.kdl through BifrostQL's write pipeline and undo engine, on SQLite in memory or on the
/// PostgreSQL server that UNDO_POSTGRES names.
/// </summary>
sealed class UndoRepeatedRowDriver(bool postgres) : IDriverHandler
{
    private const string Endpoint = "/graphql";
    private static readonly Dictionary<string, object?> Ann = new() { ["user_id"] = "ann" };
    private static readonly Dictionary<string, object?> Bob = new() { ["user_id"] = "bob" };

    private readonly PathCache<Inputs> _endpoints = new();
    private IDbConnFactory _database = null!;
    private DbConnection? _keepAlive;
    private IDbModel _model = null!;
    private MutationIntentExecutor _writes = null!;
    private IServiceProvider _hooks = null!;
    private static readonly MutationTransformersWrap Chain = new() { Transformers = [new AuditMutationTransformer(), new ConcurrencyMutationTransformer()] };

    private long? _changeSet;
    private bool _touched;
    /// <summary>The undo's clock. Each undo starts after the claim of the one before it has lapsed.</summary>
    private DateTimeOffset _now;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "undo-repeated-row", Adapters = ["engine"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "no-change-set")
            return DriverHost.Unsupported($"no fixture '{request.Fixture}'");
        if (_keepAlive is null)
            await StartAsync();
        foreach (var table in new[] { "notes", "history", "change_sets", "change_set_deltas" })
            await ScalarAsync($"DELETE FROM {table}");
        await ScalarAsync("INSERT INTO notes (id, title, updated_at, updated_by, version) VALUES (1, 'before', '2026-01-02 03:04:05', 'zoe', 1)");
        _changeSet = null;
        _touched = false;
        _now = DateTimeOffset.UtcNow;
        return DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
    {
        switch (request.Action)
        {
            case "edit":
                await WriteAsync(Edit("first", version: 1));
                break;
            case "editTwice":
                await WriteAsync(Edit("first", version: 1), Edit("second", version: 2));
                break;
            case "insertAndEdit":
                await ScalarAsync("DELETE FROM notes");
                await WriteAsync(Insert("first"), Edit("second", version: 1));
                break;
            case "editAndDelete":
                await WriteAsync(Edit("first", version: 1), Delete());
                break;
            case "insertAndDelete":
                await ScalarAsync("DELETE FROM notes");
                await WriteAsync(Insert("first"), Delete());
                break;
            case "somebodyEdits":
                await ScalarAsync("UPDATE notes SET title = 'foreign', version = version + 1");
                _touched = true;
                break;
            case "somebodyTakesTheKey":
                // The first write left version 2 where it was an edit, and 1 where it was the insert.
                var version = (string)(await ScalarAsync("SELECT op FROM change_set_deltas ORDER BY id LIMIT 1"))! == "insert" ? 1 : 2;
                await ScalarAsync($"INSERT INTO notes (id, title, version) VALUES (1, 'foreign', {version})");
                _touched = true;
                break;
            case "undoOneStep":
                try
                {
                    await UndoAsync(new DroppingAfterOneWrite(_writes), ct);
                    return Reply.Fault("the undo ended without running a step");
                }
                catch (BifrostExecutionError error) when (error.ErrorCode == BifrostExecutionError.ConnectionFailedCode)
                {
                    break;
                }
            case "undo":
                await UndoAsync(_writes, ct);
                break;
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
        return DriverHost.Done();
    }

    public async Task<Reply> ObserveAsync(Request request, CancellationToken ct)
    {
        var title = (string?)await ScalarAsync("SELECT title FROM notes") ?? "gone";
        var state = _changeSet is null ? "none" : (string)(await ScalarAsync($"SELECT state FROM change_sets WHERE id = {_changeSet}"))!;
        return DriverHost.Ok(state switch { "none" => "None", "held" => "Held", "undoing" => "Undoing", "undone" => "Undone", "partial" => "Partial", _ => state }) with
        {
            Fields = new()
            {
                ["row"] = title,
                ["left"] = _changeSet is null ? 0
                    : Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM change_set_deltas WHERE change_set_id = {_changeSet} AND inverse_op <> 'applied'")),
                // The set inserted the row where its oldest write is an insert.
                ["origin"] = (string?)await ScalarAsync("SELECT op FROM change_set_deltas ORDER BY id LIMIT 1") == "insert" ? "gone" : "before",
                ["touched"] = _touched,
                ["lost"] = _touched && title != "foreign",
            },
        };
    }

    public async Task ShutdownAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }

    private static MutationBatchAction Edit(string title, int version)
        => new(MutationIntentAction.Update, new Dictionary<string, object?> { ["id"] = 1, ["title"] = title, ["version"] = version });
    private static MutationBatchAction Insert(string title)
        => new(MutationIntentAction.Insert, new Dictionary<string, object?> { ["id"] = 1, ["title"] = title });
    private static MutationBatchAction Delete() => new(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = 1 });

    /// <summary>Writes in one transaction, which is one change set.</summary>
    private async Task WriteAsync(params MutationBatchAction[] actions)
    {
        await new WritesInOneOperation("notes", actions).RunAsync(_model, _database, Chain, _hooks, Ann);
        _changeSet = Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM change_sets"));
    }

    private Task UndoAsync(IMutationIntentExecutor writes, CancellationToken ct)
    {
        var now = _now += TimeSpan.FromMinutes(10);
        return new DeferredUndoEngine(_model, _database, writes, () => now).UndoAsync(_changeSet!.Value, Bob, ct);
    }

    /// <summary>Commits one write, then fails as if the connection had dropped.</summary>
    private sealed class DroppingAfterOneWrite(IMutationIntentExecutor writes) : IMutationIntentExecutor
    {
        public async Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            await writes.ExecuteAsync(intent, cancellationToken);
            throw new BifrostExecutionError("The connection dropped.") { ErrorCode = BifrostExecutionError.ConnectionFailedCode };
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => writes.ExecuteBatchAsync(intent, cancellationToken);
    }

    private async Task StartAsync()
    {
        var name = $"undo_repeated_row_{Guid.NewGuid():N}";
        if (postgres)
        {
            var server = Environment.GetEnvironmentVariable("UNDO_POSTGRES") ?? throw new InvalidOperationException("UNDO_POSTGRES names no server");
            _keepAlive = await OpenAsync(new PostgresDbConnFactory(server));
            await ScalarAsync($"CREATE DATABASE {name}");
            await _keepAlive.DisposeAsync();
            _database = new PostgresDbConnFactory($"{server};Database={name}");
        }
        else
            _database = new SqliteDbConnFactory($"Data Source={name};Mode=Memory;Cache=Shared");
        _keepAlive = await OpenAsync(_database);

        var id = postgres ? "BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY" : "INTEGER PRIMARY KEY";
        var time = postgres ? "TIMESTAMP" : "DATETIME";
        await ScalarAsync($"CREATE TABLE notes (id INT PRIMARY KEY, title TEXT NOT NULL, updated_at {time} NULL, updated_by TEXT NULL, version INT NOT NULL DEFAULT 1)");
        await ScalarAsync($"CREATE TABLE history (id {id}, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at {time} NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL)");
        await ScalarAsync($"CREATE TABLE change_sets (id {id}, state TEXT NOT NULL, undo_window_expires_at {time} NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at {time} NOT NULL, applied_at {time} NULL, reversed_at {time} NULL)");
        await ScalarAsync($"CREATE TABLE change_set_deltas (id {id}, change_set_id BIGINT NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at {time} NOT NULL)");

        var schema = postgres ? "public" : "main";
        _model = await new DbModelLoader(_database, new MetadataLoader(new[]
        {
            $"{schema}.notes {{ deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled }}",
            $"{schema}.notes.updated_at {{ populate: updated-on }}",
            $"{schema}.notes.updated_by {{ populate: updated-by }}",
            $":root {{ {WritesInOneOperation.Metadata}; history-table: {schema}.history; user-audit-key: user_id }}",
        })).LoadAsync();
        _endpoints.AddLoader(Endpoint, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["connFactory"] = _database,
        })));

        var history = new HistoryMutationHook();
        _hooks = new ServiceCollection()
            .AddSingleton(history)
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { history, new DeferredDeltaMutationHook() }))
            .BuildServiceProvider();
        _writes = new MutationIntentExecutor(_endpoints, Chain, _hooks);
    }

    private static async Task<DbConnection> OpenAsync(IDbConnFactory database)
    {
        var connection = database.GetConnection();
        await connection.OpenAsync();
        return connection;
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var command = _keepAlive!.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() is { } value and not DBNull ? value : null;
    }
}
