using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The tables BifrostQL writes itself, on the endpoint whose metadata names them (<c>/main</c>) and on a second
/// endpoint of the host over the same database that configures none of them (<c>/plain</c>). Every caller is signed in
/// and holds no right to them.
/// </summary>
public sealed class EngineWrittenTableTests : IDisposable
{
    private const string Transition = "mutation { tickets(update: { id: 1, status: \"closed\" }) }";

    /// <summary>Each table with its key, an insert of a whole row, and a text column.</summary>
    private static readonly Dictionary<string, (string Key, string Insert, string Text)> Stores = new()
    {
        ["audit_log"] = ("audit_id: 1", "action: \"forged\", entity_type: \"t\", entity_id: \"1\"", "action"),
        ["trail"] = ("id: 1", "what: \"forged\", whose: \"t\", which: \"1\"", "what"),
        ["change_sets"] = ("id: 1", "state: \"forged\", undo_window_expires_at: \"2030-01-01\", tables: \"[]\", created_at: \"2030-01-01\"", "state"),
        ["change_set_deltas"] = ("id: 1", "change_set_id: 1, table: \"t\", pk: \"{}\", op: \"forged\", inverse_op: \"x\", created_at: \"2030-01-01\"", "op"),
        ["notes_trail"] = ("id: 1", "entity: \"forged\", entity_id: \"1\", op: \"insert\", changed_at: \"2030-01-01\"", "entity"),
        ["lists_trail"] = ("id: 1", "entity: \"forged\", entity_id: \"1\", op: \"insert\", changed_at: \"2030-01-01\"", "entity"),
        ["operations"] = ("id: 1", "tenant: \"\", caller: \"forged\", operation_id: \"o\", field_name: \"f\", table_name: \"t\", action: \"insert\", " +
            "target_key: \"{}\", input_hash: \"h\", result: \"1\", created_at: \"2030-01-01\"", "caller"),
        ["uploads"] = ("token_hash: \"secret-hash\"", "token_hash: \"forged\", tenant: \"\", caller: \"c\", table_name: \"t\", column_name: \"c\", " +
            "file_key: \"k\", size: 1, content_type: \"c\", created_at: \"2030-01-01\", expires_at: \"2030-01-01\"", "caller"),
    };

    private readonly string _db = Path.Combine(Path.GetTempPath(), $"engine-written-{Guid.NewGuid():N}.db");
    private string ConnString => $"Data Source={_db};Pooling=False";
    private IHost _host = null!;
    private HttpClient _client = null!;

    public void Dispose()
    {
        _host?.Dispose();
        File.Delete(_db);
    }

    public static TheoryData<string, string> EveryTableOnBothEndpoints()
    {
        var data = new TheoryData<string, string>();
        foreach (var table in Stores.Keys)
            foreach (var path in new[] { "/main", "/plain" })
                data.Add(path, table);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryTableOnBothEndpoints))]
    public async Task ByDefault_TheTableIsClosed(string path, string table)
    {
        await StartAsync();
        var before = await RowsAsync(table);
        before.Should().NotBeNullOrEmpty("control: the table holds a row");

        foreach (var request in Reads(table).Concat(Writes(table)).Append(Insert(table)))
            (await GqlAsync(path, request)).Should().Contain("\"errors\"", request);

        (await RowsAsync(table)).Should().Be(before);
        (await GqlAsync(path, "{ tickets { data { id } } }")).Should().NotContain("\"errors\"", "control");
    }

    /// <summary>The audit table opens per action, where a base rule names it; a grant in brackets names the action too.</summary>
    [Theory]
    [InlineData("/main")]
    [InlineData("/plain")]
    public async Task TheAuditTable_OpensForReadAndCreate_NeverForUpdateOrDelete(string path)
    {
        await StartAsync("main.audit_log { policy-actions: read, create[workflow.audit], update, delete }");

        (await GqlAsync(path, Reads("audit_log")[0])).Should().Contain("seed");
        (await GqlAsync(path, Insert("audit_log"))).Should().Contain("\"errors\"", "carl does not hold the grant");
        (await GqlAsync(path, Insert("audit_log"), role: "workflow.audit")).Should().NotContain("\"errors\"");
        var before = await RowsAsync("audit_log");
        foreach (var request in Writes("audit_log"))
            (await GqlAsync(path, request, role: "workflow.audit")).Should().Contain("is not writable", request);
        (await RowsAsync("audit_log")).Should().Be(before).And.Contain("forged");
    }

    /// <summary>Only the action the base rules name opens, whatever a wildcard rule or a profile adds.</summary>
    [Theory]
    [InlineData("main.audit_log { policy-actions: read }", null, true, false)]
    [InlineData("main.audit_log { visibility: visible }", null, true, false)]
    [InlineData("main.audit_log { policy-actions: create }", null, false, true)]
    [InlineData("main.audit_log { policy-actions: create }", "wide", false, true)]
    [InlineData("main.audit_log { visibility: hidden; policy-actions: read, create }", "wide", false, false)]
    [InlineData("main.audit_log { policy-actions: update, delete }", "wide", false, false)]
    [InlineData("main.audit_log { tenant-filter: tenant_id }", "wide", false, false)]
    [InlineData("main.audit_* { policy-actions: read, create; visibility: visible }", "wide", false, false)]
    public async Task OnlyTheNamedAction_Opens(string rule, string? profile, bool reads, bool creates)
    {
        await StartAsync(rule);

        foreach (var request in Reads("audit_log"))
            (await GqlAsync("/main", request, profile)).Contains("\"errors\"").Should().Be(!reads, request);
        (await GqlAsync("/main", Insert("audit_log"), profile)).Contains("\"errors\"").Should().Be(!creates);
        (await GqlAsync("/main", "mutation { audit_log_batch(actions: [{ insert: { " + Stores["audit_log"].Insert + " } }]) }", profile))
            .Contains("\"errors\"").Should().Be(!creates);
    }

    /// <summary>The documented recipe for the undo store, and the switch every engine table has.</summary>
    [Theory]
    [InlineData("main.change_sets { tenant-filter: tenant; policy-actions: read }", "acme", "other")]
    [InlineData("main.change_sets { visibility: visible }", "acme", null)]
    public async Task ChangeSets_OpenForReading(string rule, string visible, string? scopedAway)
    {
        await StartAsync(rule);

        foreach (var path in new[] { "/main", "/plain" })
        {
            var answer = await GqlAsync(path, "{ change_sets { data { id tenant } } }");
            answer.Should().Contain(visible).And.NotContain("\"errors\"");
            if (scopedAway is not null)
                answer.Should().NotContain(scopedAway);
            foreach (var request in Writes("change_sets").Append(Insert("change_sets")))
                (await GqlAsync(path, request)).Should().Contain("is not writable", request);
        }
    }

    /// <summary>A store opens on the second endpoint by <c>visibility: visible</c> alone, and for reading only.</summary>
    [Theory]
    [InlineData("notes_trail")]
    [InlineData("lists_trail")]
    [InlineData("operations")]
    [InlineData("uploads")]
    public async Task AStore_OpensOnTheSecondEndpoint_ForReading(string table)
    {
        await StartSecondAsync($"main.{table} {{ visibility: visible; policy-actions: read,create,update,delete }}");

        (await GqlAsync("/plain", Reads(table)[0])).Should().NotContain("\"errors\"");
        foreach (var request in Writes(table).Append(Insert(table)))
            (await GqlAsync("/plain", request)).Should().Contain("is not writable", request);
    }

    [Fact]
    public async Task PolicyActionsAlone_DoNotOpenAStore()
    {
        await StartSecondAsync("main.notes_trail, main.operations, main.uploads { policy-actions: read }");

        (await GqlAsync("/plain", "{ _dbSchema { dbName } }")).Should().Contain("tickets")
            .And.NotContain("trail").And.NotContain("operations").And.NotContain("uploads");
    }

    /// <summary>The trail of a tracked table stays readable through its own field.</summary>
    [Fact]
    public async Task TheHistoryField_IsServedWhereTheTableIsTracked()
    {
        await StartAsync();

        (await GqlAsync("/main", "mutation { notes(insert: { title: \"b\" }) }")).Should().NotContain("\"errors\"");
        (await GqlAsync("/main", "{ notesHistory { data { op } } }")).Should().Contain("insert");
    }

    /// <summary>The engine writes its audit rows whether the table is closed or opened for reading.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("main.audit_log { policy-actions: read }")]
    [InlineData("main.audit_log { visibility: visible }")]
    [InlineData("main.audit_log { visibility: hidden }")]
    public async Task TheEngine_WritesItsAuditRows(string? rule)
    {
        await StartAsync(rule is null ? [] : [rule]);

        (await GqlAsync("/main", Transition)).Should().NotContain("\"errors\"");
        (await GqlAsync("/main", "mutation { orders(update: { id: 1, status: \"closed\" }) }")).Should().NotContain("\"errors\"");

        (await ScalarAsync("SELECT count(*) FROM audit_log WHERE action LIKE '%tickets%'")).Should().Be("1", "audited after the commit");
        (await ScalarAsync("SELECT count(*) FROM trail WHERE what LIKE '%orders%'")).Should().Be("1", "audited in the transaction");
    }

    /// <summary>What the workflow audit step writes, by itself and as a step of a transaction that fails.</summary>
    [Fact]
    public async Task AnEngineInsert_ReachesTheClosedTable_AndBelongsToItsTransaction()
    {
        await StartAsync();
        var executor = _host.Services.GetRequiredService<IBifrostWorkflowExecutor>();
        var caller = new Dictionary<string, object?> { ["user_id"] = "carl", ["roles"] = new[] { "clerk" } };
        var engine = new Dictionary<string, object?>(caller) { [PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker };
        object Row(string action) => new { action, entity_type = "t", entity_id = "1" };

        await executor.InsertAsync("audit_log", Row("step"), engine);
        await FluentActions.Awaiting(() => executor.InsertAsync("audit_log", Row("forged"), caller)).Should().ThrowAsync<Exception>();
        await FluentActions.Awaiting(() => executor.InsertAsync("audit_log", Row("forged"),
            new Dictionary<string, object?>(caller) { [PolicyIdentity.EngineContextKey] = "true" })).Should().ThrowAsync<Exception>("a claim is not the mark");
        await FluentActions.Awaiting(() => executor.RunInTransactionAsync<bool>(async tx =>
        {
            await tx.InsertAsync("audit_log", Row("undone"), engine);
            throw new InvalidOperationException("the next step failed");
        })).Should().ThrowAsync<InvalidOperationException>().WithMessage("the next step failed");

        (await ScalarAsync("SELECT group_concat(action) FROM audit_log")).Should().Be("seed,step");
    }

    /// <summary>Host code with the capability no API caller holds may still rewrite a stored audit row (key rotation), host code without it not.</summary>
    [Fact]
    public async Task HostCodeWithoutTheCapability_DoesNotWriteTheClosedTable()
    {
        await StartAsync("main.audit_log { policy-actions: read, create, update }");
        var writer = _host.Services.GetRequiredService<IMutationIntentExecutor>();
        MutationIntent Update(HiddenTableAccess? access) => new()
        {
            Table = "main.audit_log", Action = MutationIntentAction.Update, Endpoint = "/main", HiddenTableAccess = access,
            Data = new Dictionary<string, object?> { ["action"] = "rotated" }, PrimaryKey = [1L],
            UserContext = new Dictionary<string, object?> { ["user_id"] = "carl", ["roles"] = new[] { "clerk" } },
        };

        (await FluentActions.Awaiting(() => writer.ExecuteAsync(Update(null))).Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await writer.ExecuteAsync(Update(HiddenTableAccess.Granted))).AffectedRows.Should().Be(1);
    }

    private static string[] Reads(string table) =>
    [
        $"{{ {table} {{ data {{ {Stores[table].Text} }} }} }}", $"{{ {table}Aggregate {{ _count }} }}", $"{{ _table(name: \"{table}\") {{ rows }} }}",
    ];

    private static string Insert(string table) => $"mutation {{ {table}(insert: {{ {Stores[table].Insert} }}) }}";

    private static string[] Writes(string table)
    {
        var (key, _, text) = Stores[table];
        return
        [
            $"mutation {{ {table}(update: {{ {key}, {text}: \"edited\" }}) }}",
            $"mutation {{ {table}(delete: {{ {key} }}) }}",
            $"mutation {{ {table}_batch(actions: [{{ delete: {{ {key} }} }}]) }}",
        ];
    }

    private Task StartAsync(params string[] rules) => StartAsync(rules, rules);

    private Task StartSecondAsync(string plain) => StartAsync([], [plain]);

    private async Task StartAsync(string[] main, string[] plain)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        const string history = "(id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);";
        const string historyRow = " (entity, entity_id, op, changed_at) VALUES ('main.x', '{}', 'insert', '2026-01-01');";
        await ScalarAsync(
            "CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL); INSERT INTO tickets VALUES (1, 'open');" +
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL); INSERT INTO orders VALUES (1, 'open');" +
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, version INTEGER NULL DEFAULT 1);" +
            "CREATE TABLE lists (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "CREATE TABLE audit_log (audit_id INTEGER PRIMARY KEY, tenant_id TEXT NULL, actor_user_id TEXT NULL, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NOT NULL, summary TEXT NULL, created_at TEXT NULL);" +
            "INSERT INTO audit_log (action, entity_type, entity_id) VALUES ('seed', 't', '1');" +
            "CREATE TABLE trail (id INTEGER PRIMARY KEY, what TEXT NOT NULL, whose TEXT NOT NULL, which TEXT NOT NULL);" +
            "INSERT INTO trail (what, whose, which) VALUES ('seed', 't', '1');" +
            $"CREATE TABLE notes_trail {history} INSERT INTO notes_trail{historyRow} CREATE TABLE lists_trail {history} INSERT INTO lists_trail{historyRow}" +
            "CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);" +
            "INSERT INTO change_sets (state, undo_window_expires_at, tenant, tables, created_at) VALUES ('held', '2030-01-01', 'acme', '[]', '2026-01-01'), ('held', '2030-01-01', 'other', '[]', '2026-01-01');" +
            "CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL);" +
            "INSERT INTO change_set_deltas (change_set_id, \"table\", pk, op, inverse_op, created_at) VALUES (1, 'main.notes', '{}', 'insert', 'delete', '2026-01-01');" +
            "CREATE TABLE operations (id INTEGER PRIMARY KEY, tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL, table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL, result TEXT NULL, created_at TEXT NOT NULL, UNIQUE (tenant, caller, operation_id, field_name));" +
            "INSERT INTO operations (tenant, caller, operation_id, field_name, table_name, action, target_key, input_hash, result, created_at) VALUES ('', 'dana', 'o1', 'f', 't', 'insert', '{}', 'h', '1', '2026-01-01');" +
            "CREATE TABLE uploads (token_hash TEXT PRIMARY KEY, tenant TEXT NOT NULL, caller TEXT NOT NULL, table_name TEXT NOT NULL, column_name TEXT NOT NULL, file_key TEXT NOT NULL, size INTEGER NOT NULL, content_type TEXT NOT NULL, original_name TEXT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT NULL);" +
            // Far from expired, so the host's sweep leaves it.
            "INSERT INTO uploads VALUES ('secret-hash', '', 'dana', 't', 'c', 'k', 1, 'c', NULL, '2026-01-01', '2099-01-01', NULL);");

        string[] engine =
        [
            ":root { history-table: main.notes_trail; operation-id-store: main.operations; file-upload-store: main.uploads }",
            "main.uploads { visibility: hidden }",
            "main.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed }",
            "main.orders { state-column: status; initial-state: open; states: open,closed; transitions: open->closed; " +
                "state-audit: in-transaction; state-audit-table: main.trail; state-audit-columns: action=what, entity=whose, entity-id=which }",
            "main.notes { history: enabled; deferrable: enabled; undo-window: 1h; concurrency-token: version }",
            "main.lists { history: enabled; history-table: main.lists_trail }",
        ];
        _host = await new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Workflows:Endpoint"] = "/main" }))
            .ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddBifrostEndpoints(o =>
                {
                    void Endpoint(string path, string[] rules) => o.AddEndpoint(e =>
                    {
                        e.ConnectionString = ConnString;
                        e.Provider = "sqlite";
                        e.Path = path;
                        e.PlaygroundPath = path + "-play";
                        e.DisableAuth = true;
                        e.Metadata = [":root { generic-table: enabled; generic-table-role: clerk }", .. rules];
                    });
                    Endpoint("/main", [.. engine, .. main]);
                    Endpoint("/plain", plain);
                    o.AddProfile(new BifrostProfile
                    {
                        Name = "wide", AllowWidening = true, Metadata = ["main.audit_log { visibility: visible; policy-actions: read, create, update, delete }"],
                    });
                });
                s.RemoveAll<IHostedService>();
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    var claims = new List<Claim>
                    {
                        new(ClaimTypes.NameIdentifier, "carl"), new(ClaimTypes.Role, "clerk"), new(Auth.LocalAuthClaims.Tenant, "acme"),
                    };
                    if (context.Request.Headers["X-Role"].ToString() is { Length: > 0 } role)
                        claims.Add(new Claim(ClaimTypes.Role, role));
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    return next(context);
                });
                app.UseBifrostEndpoints();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    private async Task<string> GqlAsync(string path, string query, string? profile = null, string? role = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { query }) };
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        if (role is not null)
            request.Headers.Add("X-Role", role);
        return await (await _client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    private Task<string?> RowsAsync(string table) => ScalarAsync(
        $"SELECT group_concat(rowid || '/' || \"{Stores[table].Text}\") FROM {table}");

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var conn = new SqliteConnection(ConnString);
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
