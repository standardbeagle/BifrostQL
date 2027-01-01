using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Two endpoints on one database: <c>/undo</c> has a deferrable table, <c>/plain</c> has none. The undo
/// store is served on <c>/plain</c> only where its base metadata names a table of it and sets it visible,
/// and then for reading only. <c>/undo</c> serves <c>change_sets</c> by its rule and refuses <c>change_set_deltas</c>.
/// </summary>
public sealed class UndoStoreEndpointTests : IDisposable
{
    private const string Sets = "{ change_sets { data { id state } } }";
    private const string Deltas = "{ change_set_deltas { data { id after_image } } }";

    private static readonly string[] Reads =
    [
        Sets, Deltas, "{ change_setsAggregate { _count } }", "{ change_set_deltasAggregate { _count } }",
        "{ _table(name: \"change_sets\") { rows } }", "{ _table(name: \"change_set_deltas\") { rows } }",
    ];

    private static readonly string[] Writes =
    [
        "mutation { change_sets(update: { id: 1, state: \"released\" }) }",
        "mutation { change_sets(delete: { id: 1 }) }",
        "mutation { change_set_deltas(update: { id: 1, after_image: \"{}\" }) }",
        "mutation { change_set_deltas(delete: { id: 1 }) }",
        "mutation { change_set_deltas_batch(actions: [{ delete: { id: 1 } }]) }",
    ];

    private readonly string _db = Path.Combine(Path.GetTempPath(), $"undo-store-{Guid.NewGuid():N}.db");
    private string ConnString => $"Data Source={_db};Pooling=False";
    private HttpClient _client = null!;

    public void Dispose() => File.Delete(_db);

    [Fact]
    public async Task WithoutUndo_TheStoreIsNotServed_AndUndoWorksOnTheOtherEndpoint()
    {
        using var host = await StartAsync();
        var before = await StoreAsync();

        foreach (var request in Reads.Concat(Writes))
            (await GqlAsync("/plain", request)).Should().Contain("\"errors\"", request).And.NotContain("first");
        (await ServedTablesAsync("/plain")).Should().Contain("notes").And.NotContain("change_set");
        (await StoreAsync()).Should().Be(before);

        (await GqlAsync("/undo", Sets)).Should().Contain("\"data\"").And.NotContain("\"errors\"");
        (await GqlAsync("/undo", Deltas)).Should().Contain("Access denied").And.NotContain("first");
        (await GqlAsync("/undo", "mutation { undo(changeSetId: \"1\") { __typename } }")).Should().NotContain("\"errors\"");
        (await ScalarAsync("SELECT count(*) FROM notes")).Should().Be("0");
    }

    [Theory]
    [InlineData("*.change_set_deltas { visibility: visible }")]
    [InlineData("main.* { visibility: visible; policy-actions: read,create }")]
    [InlineData("main.change_set_deltas { policy-actions: read }")]
    public async Task OnlyARuleThatNamesTheTable_OpensIt(string rule)
    {
        using var host = await StartAsync(rule);

        (await ServedTablesAsync("/plain")).Should().Contain("notes").And.NotContain("change_set");
    }

    [Fact]
    public async Task Opened_TheStoreIsRead_AndNotWritten()
    {
        using var host = await StartAsync(
            "main.change_sets { visibility: visible; policy-actions: read,create,update,delete }",
            "main.change_set_deltas { visibility: visible; policy-actions: read,create,update,delete }");
        var before = await StoreAsync();

        foreach (var request in Reads)
            (await GqlAsync("/plain", request)).Should().NotContain("\"errors\"", request);
        (await GqlAsync("/plain", Deltas)).Should().Contain("first");
        foreach (var request in Writes)
            (await GqlAsync("/plain", request)).Should().Contain("is not writable", request);
        (await StoreAsync()).Should().Be(before);
    }

    [Fact]
    public async Task AProfile_DoesNotOpenTheStore()
    {
        using var host = await StartAsync();

        (await ServedTablesAsync("/plain", "wide")).Should().Contain("notes").And.NotContain("change_set");
    }

    private async Task<IHost> StartAsync(params string[] plainRules)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await SqlAsync(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, version INTEGER NULL DEFAULT 1);" +
            "CREATE TABLE __history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);" +
            "CREATE TABLE change_sets (id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);" +
            "CREATE TABLE change_set_deltas (id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, \"table\" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL, inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL);");
        const string root = ":root { generic-table: enabled; generic-table-role: clerk; history-table: main.__history }";

        var host = await new HostBuilder().ConfigureWebHost(web =>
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
                        e.Metadata = [root, .. rules];
                    });
                    Endpoint("/undo", ["main.notes { deferrable: enabled; undo-window: 1h; concurrency-token: version; history: enabled }", "main.change_sets { policy-actions: read }"]);
                    Endpoint("/plain", plainRules);
                    o.AddProfile(new BifrostProfile
                    {
                        Name = "wide", Modules = [], AllowWidening = true,
                        Metadata = ["main.change_sets { visibility: visible }", "main.change_set_deltas { visibility: visible }"],
                    });
                });
                s.RemoveAll<IHostedService>();
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "carl"), new Claim(ClaimTypes.Role, "clerk")], "test"));
                    return next(context);
                });
                app.UseBifrostEndpoints();
            });
        }).StartAsync();
        _client = host.GetTestClient();
        (await GqlAsync("/undo", "mutation { notes(insert: { title: \"first\" }) }")).Should().NotContain("\"errors\"");
        (await ScalarAsync("SELECT count(*) FROM change_set_deltas WHERE after_image LIKE '%first%'")).Should().Be("1", "control: the store holds the row");
        return host;
    }

    private Task<string> ServedTablesAsync(string path, string? profile = null)
        => GqlAsync(path, "{ _dbSchema { dbName } }", profile);

    private async Task<string> GqlAsync(string path, string query, string? profile = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { query }) };
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        return await (await _client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    private Task<string?> StoreAsync() => ScalarAsync(
        "SELECT (SELECT group_concat(id || state) FROM change_sets) || (SELECT group_concat(id || after_image) FROM change_set_deltas)");

    private Task SqlAsync(string sql) => ScalarAsync(sql);

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var conn = new SqliteConnection(ConnString);
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
