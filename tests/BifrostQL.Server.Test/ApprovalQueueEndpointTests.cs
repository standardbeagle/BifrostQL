using System.Net.Http.Json;
using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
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
/// Two endpoints on one database: <c>/gate</c> has a table that requires approval, <c>/plain</c> has
/// none. On both, only the approval engine writes <c>pending_changes</c>, and a read returns only the
/// changes the caller may see.
/// </summary>
public sealed class ApprovalQueueEndpointTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"approval-queue-{Guid.NewGuid():N}.db");
    private string ConnString => $"Data Source={_db};Pooling=False";
    private HttpClient _client = null!;

    public void Dispose() => File.Delete(_db);

    private async Task<IHost> StartAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await SqlAsync(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, \"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);");

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddBifrostEndpoints(o =>
                {
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = ConnString; e.Provider = "sqlite"; e.Path = "/gate"; e.PlaygroundPath = "/p1"; e.DisableAuth = true;
                        e.Metadata = new[]
                        {
                            "main.notes { approval: enabled; approver-role: manager; policy-actions: read, create, update, delete }",
                        };
                    });
                    o.AddEndpoint(e => { e.ConnectionString = ConnString; e.Provider = "sqlite"; e.Path = "/plain"; e.PlaygroundPath = "/p2"; e.DisableAuth = true; e.Metadata = Array.Empty<string>(); });
                });
                s.RemoveAll<IHostedService>();
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    var who = context.Request.Headers["X-Who"].ToString().Split(':');
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, who[0]), new Claim(ClaimTypes.Role, who[1]),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostEndpoints();
            });
        }).StartAsync();
        _client = host.GetTestClient();
        return host;
    }

    [Theory]
    [InlineData("/gate")]
    [InlineData("/plain")]
    public async Task EveryEndpoint_RefusesWritesToTheQueue_AndScopesItsReads(string path)
    {
        using var host = await StartAsync();
        const string other = "olga:clerk", boss = "dana:manager", clerk = "carl:clerk";
        await GqlAsync("/gate", clerk, "mutation { notes(insert: { title: \"first\" }) }");
        var id = (await ReadAsync("SELECT max(id) FROM pending_changes"))[0];
        var before = await ReadAsync(QueueRows);

        foreach (var write in new[]
        {
            "pending_changes(insert: { table: \"main.notes\", op: \"insert\", intended_payload: \"{}\", state: \"pending\" })",
            "pending_changes(update: { id: " + id + ", intended_payload: \"{}\" })",
            "pending_changes(update: { id: " + id + ", state: \"approved\" })",
            "pending_changes(delete: { id: " + id + " })",
            "pending_changes_batch(actions: [{ delete: { id: " + id + " } }])",
        })
            Assert.Contains("ACCESS_DENIED", await GqlAsync(path, other, "mutation { " + write + " }"));
        Assert.Equal(before, await ReadAsync(QueueRows));

        const string read = "{ pending_changes { data { id intended_payload } } }";
        Assert.DoesNotContain("first", await GqlAsync(path, other, read));
        Assert.Contains("first", await GqlAsync(path, clerk, read));

        await GqlAsync("/gate", boss, "mutation { approve(pendingChangeId: \"" + id + "\") }");
        Assert.Equal(new[] { "first" }, await ReadAsync("SELECT title FROM notes"));
    }

    private const string QueueRows = "SELECT id || ':' || op || ':' || intended_payload || ':' || state FROM pending_changes ORDER BY id";

    private async Task<string> GqlAsync(string path, string who, string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { query }) };
        request.Headers.Add("X-Who", who);
        return await (await _client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    private async Task SqlAsync(string sql)
    {
        await using var conn = new SqliteConnection(ConnString);
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> ReadAsync(string sql)
    {
        await using var conn = new SqliteConnection(ConnString);
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetValue(0).ToString()!);
        return rows;
    }
}
