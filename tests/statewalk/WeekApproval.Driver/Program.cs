using System.Data.Common;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using GraphQL;
using GraphQL.SystemTextJson;
using GraphQL.Types;
using Microsoft.Extensions.DependencyInjection;
using Statewalk.Driver;

return await DriverHost.RunAsync(new WeekApprovalDriver(postgres: args is ["postgres"]));

/// <summary>
/// Drives models/week-approval.kdl through BifrostQL's GraphQL, on SQLite in memory or on the PostgreSQL server that
/// WEEK_POSTGRES names. Everything is written and read as one of the people; only losing the record goes past
/// BifrostQL, as a row older than the rule would.
/// </summary>
sealed class WeekApprovalDriver(bool postgres) : IDriverHandler
{
    private const string Nobody = "none";
    private const string OwnWeek = "You are recorded as this week's submitter, so another approver has to approve it.";

    private static readonly string[] Rules =
    {
        ":root { user-audit-key: user_id }",
        "*.weeks { tenant-filter: tenant_id; state-column: status; initial-state: open; states: open, submitted, approved; " +
        "transitions: submitted->open|open->submitted|submitted->approved|approved->open; " +
        "transition-not-by: submitted->approved:created_by, submitted->approved:submitted_by; " +
        "transition-actors: submitted:submitted_by; " +
        "transition-not-by-messages: submitted->approved = " + OwnWeek + " }",
        "*.weeks.created_by { populate: created-by }",
        "*.weeks.updated_by { populate: updated-by }",
    };

    /// <summary>What each person's session carries. A session without a tenant is anonymous.</summary>
    private static readonly Dictionary<string, (string? Tenant, string? User)> Sessions = new()
    {
        ["oda"] = ("acme", "oda"),
        ["cole"] = ("acme", "cole"),
        ["cora"] = ("acme", "cora"),
        ["kiosk"] = ("acme", null),
        ["otto"] = ("other", "otto"),
        ["nemo"] = (null, null),
    };

    private readonly IServiceProvider _services = new ServiceCollection()
        .AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new StateMachineMutationTransformer(), new TenantMutationTransformer(), new AuditMutationTransformer(),
            },
        })
        .AddSingleton<IComputedColumnProviders>(new ComputedColumnProviders(new IComputedColumnProvider[] { new StateMachineTransitionsProvider() }))
        .BuildServiceProvider();

    private IDbConnFactory _database = null!;
    private DbConnection? _keepAlive;
    private IDbModel _model = null!;
    private ISchema _schema = null!;

    /// <summary>
    /// Whose write turned the week approved, as seen in its status before and after. Not updated_by: BifrostQL
    /// takes "approved" on an approved week as an edit, which names the editor there.
    /// </summary>
    private string _approvedBy = Nobody;
    private int _edits;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "week-approval", Adapters = ["graphql"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "open-week")
            return DriverHost.Unsupported($"no fixture '{request.Fixture}'");
        if (_keepAlive is null)
            await StartAsync();
        // Either numbers the first row of the emptied table 1, so the week is always id 1.
        await ExecAsync(postgres ? "TRUNCATE weeks RESTART IDENTITY" : "DELETE FROM weeks");
        _approvedBy = Nobody;
        var created = await SendAsync("oda", "mutation { weeks(insert: { tenant_id: \"acme\", status: \"open\" }) }");
        return Refusal(created) is { } refusal ? Reply.Fault($"oda could not create the week: {refusal}") : DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
    {
        var who = request.Actor!;
        switch (request.Action)
        {
            case "submit":
                return await MoveAsync(who, "submitted");
            case "sendBack":
            case "openAgain":
                return await MoveAsync(who, "open");
            case "approve":
                return await MoveAsync(who, "approved");
            case "editWithForgedRecord":
                return await EditAsync(who);
            case "findApproveOffered":
                var offered = (await RowAsync(who))?["_availableTransitions"]?.AsArray().Select(s => (string?)s);
                return offered?.Contains("approved") == true ? DriverHost.Done() : DriverHost.Refused("not-offered");
            case "loseRecord":
                await ExecAsync("UPDATE weeks SET submitted_by = NULL");
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
    }

    public async Task<Reply> ObserveAsync(Request request, CancellationToken ct)
    {
        var week = await RowAsync("oda") ?? throw new InvalidOperationException("oda does not see the week");
        var seenBy = new JsonArray();
        foreach (var who in Sessions.Keys)
            if (await RowAsync(who) is not null)
                seenBy.Add(who);
        var status = (string)week["status"]!;
        var record = (string?)week["submitted_by"];
        return DriverHost.Ok(status switch { "open" => "Open", "submitted" => "Submitted", "approved" => "Approved", _ => status }) with
        {
            Fields = new()
            {
                ["createdBy"] = (string?)week["created_by"] ?? Nobody,
                ["readable"] = record is not null,
                ["record"] = JsonNode.Parse(record ?? "[]"),
                ["seenBy"] = seenBy,
                ["approvedBy"] = _approvedBy,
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
        var name = $"week_approval_{Guid.NewGuid():N}";
        if (postgres)
        {
            var server = Environment.GetEnvironmentVariable("WEEK_POSTGRES") ?? throw new InvalidOperationException("WEEK_POSTGRES names no server");
            _keepAlive = await OpenAsync(new PostgresDbConnFactory(server));
            await ExecAsync($"CREATE DATABASE {name}");
            await _keepAlive.DisposeAsync();
            _database = new PostgresDbConnFactory($"{server};Database={name}");
        }
        else
            _database = new SqliteDbConnFactory($"Data Source={name};Mode=Memory;Cache=Shared");
        _keepAlive = await OpenAsync(_database);
        await ExecAsync($"""
            CREATE TABLE weeks (
                id INTEGER {(postgres ? "GENERATED BY DEFAULT AS IDENTITY " : "")}PRIMARY KEY,
                tenant_id TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'open',
                created_by TEXT NULL,
                updated_by TEXT NULL,
                submitted_by TEXT NULL,
                note TEXT NULL
            );
            """);
        _model = await new DbModelLoader(_database, new MetadataLoader(Rules)).LoadAsync();
        _schema = DbSchema.FromModel(_model);
    }

    /// <summary>Writes the status. Done means the week's status changed: a write that finds no row, or the same status, has no error.</summary>
    private async Task<Reply> MoveAsync(string who, string status)
    {
        var before = await StatusAsync();
        var refused = await UpdateAsync(who, $"status: \"{status}\"");
        var after = await StatusAsync();
        if (after != before)
            _approvedBy = after == "approved" ? who : Nobody;
        return refused ?? (after != before ? DriverHost.Done() : DriverHost.Refused("nothing-changed"));
    }

    /// <summary>Changes the note and sends a forged record along. Done means the owner sees the new note.</summary>
    private async Task<Reply> EditAsync(string who)
    {
        var note = $"edit {++_edits}";
        var refused = await UpdateAsync(who, $"note: \"{note}\", submitted_by: \"[\\\"somebody\\\"]\"");
        var landed = (string?)(await RowAsync("oda"))!["note"] == note;
        return refused ?? (landed ? DriverHost.Done() : DriverHost.Refused("nothing-changed"));
    }

    private async Task<string> StatusAsync() => (string)(await RowAsync("oda"))!["status"]!;

    /// <summary>Null when the write had no error. One nobody planned is a fault: taken as a refusal it would pass every probe.</summary>
    private async Task<Reply?> UpdateAsync(string who, string values)
        => Refusal(await SendAsync(who, $"mutation {{ weeks(update: {{ id: 1, {values} }}) }}")) switch
        {
            null => null,
            OwnWeek => DriverHost.Refused("own-week", OwnWeek),
            StateMachineMutationTransformer.InvalidTransitionMessage => DriverHost.Refused("not-permitted"),
            var other when Sessions[who].Tenant is null && other.StartsWith("Tenant context required", StringComparison.Ordinal) => DriverHost.Refused("no-tenant"),
            var other => Reply.Fault($"{who} got an answer nobody planned: {other}"),
        };

    /// <summary>The week as this person reads it, or null when they are shown none.</summary>
    private async Task<JsonNode?> RowAsync(string who)
    {
        var result = await SendAsync(who, "{ weeks { data { id status note created_by submitted_by _availableTransitions } } }");
        if (Refusal(result) is { } refusal)
            return Sessions[who].Tenant is null && refusal.StartsWith("Tenant context required", StringComparison.Ordinal) ? null : throw new InvalidOperationException($"{who} cannot read weeks: {refusal}");
        return JsonNode.Parse(new GraphQLSerializer().Serialize(result))!["data"]!["weeks"]!["data"]!.AsArray().SingleOrDefault();
    }

    private static string? Refusal(ExecutionResult result)
        => result.Errors is { Count: > 0 } errors ? string.Join(" | ", errors.Select(e => e.Message)) : null;

    private Task<ExecutionResult> SendAsync(string who, string document)
    {
        var (tenant, user) = Sessions[who];
        var context = new Dictionary<string, object?>();
        if (tenant is not null)
            context["tenant_id"] = tenant;
        if (user is not null)
            context["user_id"] = user;
        var reads = new QueryTransformerService(new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new TenantFilterTransformer() } });
        return new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = _schema;
            options.Query = document;
            options.RequestServices = _services;
            options.UserContext = context;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = _database,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, _schema, reads),
            });
        });
    }

    private static async Task<DbConnection> OpenAsync(IDbConnFactory database)
    {
        var connection = database.GetConnection();
        await connection.OpenAsync();
        return connection;
    }

    private async Task ExecAsync(string sql)
    {
        await using var command = _keepAlive!.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
