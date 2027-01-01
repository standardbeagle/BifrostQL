using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using GraphQL;
using GraphQL.SystemTextJson;
using GraphQL.Types;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Statewalk.Driver;

return await DriverHost.RunAsync(new SoftDeleteRowDriver());

/// <summary>
/// Drives models/soft-delete-row.kdl through BifrostQL's GraphQL on SQLite in memory. The state is read
/// from the table itself, since a query lists no deleted row.
/// </summary>
sealed class SoftDeleteRowDriver : IDriverHandler
{
    private static readonly string[] Rules =
    {
        ":root { user-audit-key: user_id }",
        "*.notes { soft-delete: deleted_at; soft-delete-by: deleted_by; soft-delete-hard-role: purger; " +
        "policy-actions: read, create, update, delete[deleter,purger] }",
    };

    private static readonly Dictionary<string, string> Roles = new()
    {
        ["edna"] = "editor", ["della"] = "deleter", ["piers"] = "purger",
    };

    private readonly IServiceProvider _services = new ServiceCollection()
        .AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new PolicyMutationTransformer(), new AuditMutationTransformer(), new SoftDeleteMutationTransformer(),
            },
        })
        .BuildServiceProvider();

    private readonly string _connectionString = $"Data Source=soft_delete_row_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;
    private SqliteDbConnFactory _database = null!;
    private IDbModel _model = null!;
    private ISchema _schema = null!;
    private int _edits;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "soft-delete-row", Adapters = ["graphql"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "one-row")
            return DriverHost.Unsupported($"no fixture '{request.Fixture}'");
        if (_keepAlive is null)
            await StartAsync();
        await ScalarAsync("DELETE FROM notes; INSERT INTO notes (id, note) VALUES (1, 'first')");
        return DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
        => request.Action switch
        {
            "edit" => await EditAsync(request.Actor!, ""),
            "editWithDeletionColumns" => await EditAsync(request.Actor!, ", deleted_at: \"2020-01-01T00:00:00\", deleted_by: \"somebody\""),
            "editWithEmptyDeletionColumns" => await EditAsync(request.Actor!, ", deleted_at: null, deleted_by: null"),
            "delete" => await RemoveAsync(request.Actor!, "delete: { id: 1 }"),
            "purge" => await RemoveAsync(request.Actor!, "delete: { id: 1 }, _hardDelete: true"),
            _ => DriverHost.Unsupported($"no binding for {request.Action}"),
        };

    public async Task<Reply> ObserveAsync(Request request, CancellationToken ct)
    {
        var listed = await SendAsync("edna", "{ notes { total } }");
        if (listed.Errors is { Count: > 0 } errors)
            return Reply.Fault($"edna cannot read notes: {errors[0].Message}");
        var total = System.Text.Json.Nodes.JsonNode.Parse(new GraphQLSerializer().Serialize(listed))!["data"]!["notes"]!["total"]!.GetValue<int>();
        return DriverHost.Ok(await StateAsync()) with
        {
            Fields = new()
            {
                ["deletedBy"] = await ScalarAsync("SELECT deleted_by FROM notes") ?? "none",
                ["listed"] = total == 1,
            },
        };
    }

    public async Task ShutdownAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }

    private async Task StartAsync()
    {
        _database = new SqliteDbConnFactory(_connectionString);
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await ScalarAsync("CREATE TABLE notes (id INTEGER PRIMARY KEY, note TEXT NOT NULL, deleted_at TEXT NULL, deleted_by TEXT NULL)");
        _model = await new DbModelLoader(_database, new MetadataLoader(Rules)).LoadAsync();
        _schema = DbSchema.FromModel(_model);
    }

    /// <summary>Changes the note and sends <paramref name="more"/> along. Done means the new note is stored.</summary>
    private async Task<Reply> EditAsync(string who, string more)
    {
        var note = $"edit {++_edits}";
        return await WriteAsync(who, $"update: {{ id: 1, note: \"{note}\"{more} }}",
            async () => await ScalarAsync("SELECT note FROM notes") == note);
    }

    /// <summary>Done means the row moved to another state.</summary>
    private async Task<Reply> RemoveAsync(string who, string arguments)
    {
        var before = await StateAsync();
        return await WriteAsync(who, arguments, async () => await StateAsync() != before);
    }

    /// <summary>A refusal nobody planned is a fault: taken as a refusal it would pass every probe.</summary>
    private async Task<Reply> WriteAsync(string who, string arguments, Func<Task<bool>> landed)
    {
        var result = await SendAsync(who, $"mutation {{ notes({arguments}) }}");
        if (result.Errors is { Count: > 0 } errors)
            return errors[0].Code == BifrostExecutionError.AccessDeniedCode
                   || errors[0].InnerException is BifrostExecutionError { ErrorCode: BifrostExecutionError.AccessDeniedCode }
                ? DriverHost.Refused("not-permitted")
                : Reply.Fault($"{who} got an answer nobody planned: {errors[0].Message}");
        return await landed() ? DriverHost.Done() : DriverHost.Refused("nothing-changed");
    }

    private async Task<string> StateAsync()
        => await ScalarAsync("SELECT CASE WHEN deleted_at IS NULL THEN 'Live' ELSE 'Deleted' END FROM notes") ?? "Purged";

    private Task<ExecutionResult> SendAsync(string who, string document)
    {
        var reads = new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[] { new PolicyFilterTransformer(), new SoftDeleteFilterTransformer() },
        });
        return new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = _schema;
            options.Query = document;
            options.RequestServices = _services;
            options.UserContext = new Dictionary<string, object?> { ["user_id"] = who, ["roles"] = new[] { Roles[who] } };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = _database,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, _schema, reads),
            });
        });
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var command = _keepAlive!.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() is { } value and not DBNull ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    }
}
