using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Statewalk.Driver;

return await DriverHost.RunAsync(new ErasedUndoDriver(postgres: args is ["postgres"]));

/// <summary>
/// Drives models/erased-undo.kdl through BifrostQL's write pipeline, retention pass and undo engine, on SQLite in
/// memory or on the PostgreSQL server that ERASED_POSTGRES names.
/// </summary>
sealed class ErasedUndoDriver(bool postgres) : IDriverHandler
{
    private const string Endpoint = "/graphql";
    private const string NewHousehold = "INSERT INTO households (id, expires_at) VALUES (1, '2100-01-01 00:00:00')";
    private static readonly Dictionary<string, object?> Nobody = new();

    private readonly PathCache<Inputs> _endpoints = new();
    private IDbConnFactory _database = null!;
    private DbConnection? _keepAlive;
    private IDbModel _model = null!;
    private MutationIntentExecutor _writes = null!;
    private RetentionPurgeEngine _retention = null!;

    /// <summary>The change set of the last edit or delete.</summary>
    private long? _change;
    private int _people;
    private readonly List<string> _erased = [];

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "erased-undo", Adapters = ["engine"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "one-person")
            return DriverHost.Unsupported($"no fixture '{request.Fixture}'");
        if (_keepAlive is null)
            await StartAsync();
        foreach (var table in new[] { "people", "households", "history", "change_sets", "change_set_deltas" })
            await ScalarAsync($"DELETE FROM {table}");
        _change = null;
        _erased.Clear();
        await ScalarAsync(NewHousehold);
        await SignUpAsync();
        return DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
    {
        switch (request.Action)
        {
            case "signUp":
                await SignUpAsync();
                return DriverHost.Done();
            case "edit":
                await WriteAsync(MutationIntentAction.Update, new()
                {
                    ["code"] = "p1", ["note"] = $"edit {Guid.NewGuid():N}", ["version"] = await ScalarAsync("SELECT version FROM people"),
                });
                _change = await LatestChangeAsync();
                return DriverHost.Done();
            case "delete":
                await WriteAsync(MutationIntentAction.Delete, new() { ["code"] = "p1" });
                _change = await LatestChangeAsync();
                return DriverHost.Done();
            case "purge":
                return await PurgeAsync(ct);
            case "purgeHousehold":
                // The person's own ttl is far off, so that the pass removes the household alone.
                await ScalarAsync("UPDATE people SET expires_at = '2100-01-01 00:00:00'");
                await ScalarAsync("UPDATE households SET expires_at = '2000-01-01 00:00:00'");
                var reply = await PurgeAsync(ct);
                await ScalarAsync(NewHousehold);
                return reply;
            case "undo":
                await new DeferredUndoEngine(_model, _database, _writes).UndoAsync(_change!.Value, Nobody, ct);
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
    }

    private async Task<Reply> PurgeAsync(CancellationToken ct)
    {
        var email = (string?)await ScalarAsync("SELECT email FROM people");
        var outcome = await _retention.PurgeOnceAsync(_model, _database, Endpoint, ct);
        if (outcome.RowsPurged != 1)
            return Reply.Fault($"the retention pass purged {outcome.RowsPurged} rows");
        _erased.Add(email!);
        return DriverHost.Done();
    }

    public async Task<Reply> ObserveAsync(Request request, CancellationToken ct)
    {
        var email = (string?)await ScalarAsync("SELECT email FROM people");
        var purged = Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM history WHERE op = 'erase'")) > 0
            && (string?)await ScalarAsync("SELECT op FROM history ORDER BY id DESC LIMIT 1") == "erase";
        var kept = false;
        foreach (var erased in _erased)
            kept |= Convert.ToInt64(await ScalarAsync(
                $"SELECT COUNT(*) FROM change_set_deltas WHERE before_image LIKE '%{erased}%' OR after_image LIKE '%{erased}%'")) > 0;
        return DriverHost.Ok(email is not null ? "Live" : purged ? "Erased" : "Deleted") with
        {
            Fields = new()
            {
                ["change"] = await ChangeAsync(),
                ["kept"] = kept,
                ["back"] = email is not null && _erased.Contains(email),
            },
        };
    }

    public async Task ShutdownAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }

    private async Task<string> ChangeAsync()
    {
        if (_change is null)
            return "none";
        var state = (string)(await ScalarAsync($"SELECT state FROM change_sets WHERE id = {_change}"))!;
        var inverse = (string)(await ScalarAsync($"SELECT inverse_op FROM change_set_deltas WHERE change_set_id = {_change}"))!;
        return state == "held" && inverse == "erased" ? "cleared" : state;
    }

    private Task SignUpAsync() => WriteAsync(MutationIntentAction.Insert, new()
    {
        ["code"] = "p1", ["email"] = $"person{++_people}@example.com", ["expires_at"] = new DateTime(2000, 1, 1), ["household_id"] = 1,
    });

    private async Task WriteAsync(MutationIntentAction action, Dictionary<string, object?> data)
    {
        var result = await _writes.ExecuteAsync(new MutationIntent { Table = "people", Action = action, Data = data, UserContext = Nobody });
        if (result.AffectedRows != 1)
            throw new InvalidOperationException($"{action} changed {result.AffectedRows} rows");
    }

    private async Task<long> LatestChangeAsync() => Convert.ToInt64(await ScalarAsync("SELECT MAX(id) FROM change_sets"));

    private async Task StartAsync()
    {
        var name = $"erased_undo_{Guid.NewGuid():N}";
        if (postgres)
        {
            var server = Environment.GetEnvironmentVariable("ERASED_POSTGRES") ?? throw new InvalidOperationException("ERASED_POSTGRES names no server");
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
        await ScalarAsync($"CREATE TABLE households (id INT PRIMARY KEY, expires_at {time} NOT NULL)");
        await ScalarAsync($"CREATE TABLE people (code TEXT PRIMARY KEY, email TEXT NOT NULL, note TEXT NULL, expires_at {time} NOT NULL, version INT NOT NULL DEFAULT 1, household_id INT NOT NULL REFERENCES households(id) ON DELETE CASCADE)");
        await ScalarAsync($"CREATE TABLE history (id {id}, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at {time} NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL)");
        await ScalarAsync($"CREATE TABLE change_sets (id {id}, state TEXT NOT NULL, undo_window_expires_at {time} NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at {time} NOT NULL, applied_at {time} NULL, reversed_at {time} NULL)");
        await ScalarAsync($"CREATE TABLE change_set_deltas (id {id}, change_set_id BIGINT NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at {time} NOT NULL)");

        var schema = postgres ? "public" : "main";
        _model = await new DbModelLoader(_database, new MetadataLoader(new[]
        {
            $"{schema}.people {{ deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled; ttl: 1d after expires_at }}",
            $"{schema}.households {{ ttl: 1d after expires_at }}",
            $":root {{ history-table: {schema}.history }}",
        })).LoadAsync();
        _endpoints.AddLoader(Endpoint, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["dbSchema"] = DbSchema.FromModel(_model), ["connFactory"] = _database,
        })));

        var history = new HistoryMutationHook();
        var cascades = new CascadeErasureHook(history);
        _writes = new MutationIntentExecutor(_endpoints, new MutationTransformersWrap { Transformers = [new ConcurrencyMutationTransformer()] },
            new ServiceCollection()
                .AddSingleton(history)
                .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history, cascades }))
                .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { history, cascades, new DeferredDeltaMutationHook() }))
                .BuildServiceProvider());
        _retention = new RetentionPurgeEngine(
            new QueryIntentExecutor(_endpoints, new QueryTransformerService(new FilterTransformersWrap { Transformers = [] })), _writes, _endpoints);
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
