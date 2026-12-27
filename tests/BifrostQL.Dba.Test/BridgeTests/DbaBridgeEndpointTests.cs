using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace BifrostQL.Dba.Test.BridgeTests;

/// <summary>
/// Every dba-* kind answers on the HTTP bridge under its CSRF rules (header + JSON) and on the
/// desktop dispatcher, and a malformed payload is the caller's error (400), never a 500. The
/// SQLite stubs answer each read with the "not implemented yet" section, so a 200 here proves
/// the whole route: parse, session, provider, serialisation.
/// </summary>
public sealed class DbaBridgeEndpointTests : IAsyncLifetime
{
    private static readonly string OrdersRef = DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', "main").Name('t', "orders").Build();

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-bridge-{Guid.NewGuid():N}.db");
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var seed = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_file};Pooling=False"))
        {
            await seed.OpenAsync();
            await using var cmd = seed.CreateCommand();
            cmd.CommandText = "CREATE TABLE orders (id INTEGER PRIMARY KEY); INSERT INTO orders VALUES (1), (2), (3);";
            await cmd.ExecuteNonQueryAsync();
        }
        var state = new ConnectionState();
        state.SetInitial($"Data Source={_file}", BifrostDbProvider.Sqlite);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        HttpBridgeEndpoint.Map(_app, state);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string kind, string json, bool header = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/_bridge/{kind}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (header)
            request.Headers.Add("X-Bifrost-Bridge", "1");
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Capabilities_answers_200_with_the_bridge_header_and_403_without()
    {
        var (ok, body) = await PostAsync("dba-capabilities", "{}");
        ok.Should().Be(HttpStatusCode.OK);
        body.GetProperty("result").GetProperty("engine").GetString().Should().Be("sqlite");

        var (refused, _) = await PostAsync("dba-capabilities", "{}", header: false);
        refused.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Every_dba_kind_answers_over_http()
    {
        var node = $$"""{"kind":"table","id":"{{OrdersRef}}"}""";
        var answered = new List<string>();

        async Task<JsonElement> Ok(string kind, string json)
        {
            var (status, body) = await PostAsync(kind, json);
            status.Should().Be(HttpStatusCode.OK, $"{kind} answers {body}");
            answered.Add(kind);
            return body.GetProperty("result");
        }

        await Ok("dba-capabilities", """{"refresh":true}""");
        await Ok("dba-tree-children", "{}");
        await Ok("dba-node-detail", $$"""{"node":{{node}}}""");
        (await Ok("dba-exact-count", $$"""{"node":{{node}}}""")).GetProperty("data").GetProperty("rows").GetInt64().Should().Be(3);
        await Ok("dba-space", "{}");
        await Ok("dba-index-health", """{"mode":"quick"}""");
        (await Ok("dba-top-queries", $$"""{"source":"{{DbaTopQueriesRequest.Sources[0]}}"}"""))
            .GetProperty("status").GetString().Should().Be("unavailable");
        await Ok("dba-query-detail", $$"""{"queryRef":"{{Queries.QueryRef.Make(Queries.QueryRef.Recorded, "", "fp")}}"}""");
        await Ok("dba-plan", """{"statement":"SELECT 1"}""");
        var started = await Ok("dba-recording-start", """{"includeServer":false}""");
        var id = started.GetProperty("recordingId").GetString();
        await Ok("dba-recording-poll", $$"""{"recordingId":"{{id}}"}""");
        await Ok("dba-recording-list", "{}");
        await Ok("dba-recording-stop", $$"""{"recordingId":"{{id}}"}""");
        await Ok("dba-monitor-snapshot", "{}");
        await Ok("dba-index-suggestions", "{}");
        // create-index renders only a suggestion the host stored (slice E): one it never made is the
        // caller's 400, which still proves the route.
        var (previewed, previewBody) = await PostAsync("dba-ddl-preview", $$"""{"action":"create-index","target":{{node}},"suggestionId":"sg_0000000000000000"}""");
        previewed.Should().Be(HttpStatusCode.BadRequest, previewBody.ToString());
        previewBody.ToString().Should().Contain("no longer available");
        answered.Add("dba-ddl-preview");

        // Apply runs only a stored preview: an unknown token is the caller's 400, which still proves the route.
        var (applied, applyBody) = await PostAsync("dba-ddl-apply", """{"previewToken":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","confirm":true}""");
        applied.Should().Be(HttpStatusCode.BadRequest, applyBody.ToString());
        answered.Add("dba-ddl-apply");

        answered.Should().BeEquivalentTo(DbaBridgeHandlers.Kinds);
    }

    [Theory]
    [InlineData("dba-capabilities", """{"refresh":"yes"}""")]
    [InlineData("dba-capabilities", """{"unknown":1}""")]
    [InlineData("dba-tree-children", """{"limit":999999}""")]
    [InlineData("dba-tree-children", """{"parent":{"kind":"table","id":"pg:d5"}}""")]
    [InlineData("dba-tree-children", """{"parent":{"kind":"table","id":"sqlite:t%27"}}""")]
    [InlineData("dba-node-detail", "{}")]
    [InlineData("dba-node-detail", """{"node":{"kind":"bogus","id":"sqlite"}}""")]
    [InlineData("dba-space", """{"depth":9}""")]
    [InlineData("dba-index-health", """{"mode":"everything"}""")]
    [InlineData("dba-top-queries", "{}")]
    [InlineData("dba-query-detail", """{"queryRef":"q1"}""")]
    [InlineData("dba-query-detail", """{"queryRef":"mq:!!"}""")]
    [InlineData("dba-plan", """{"planRef":"mcp:AA:AA"}""")]
    [InlineData("dba-plan", """{"statement":"SELECT 1; DROP TABLE orders"}""")]
    [InlineData("dba-plan", """{"statement":"SELECT 1","planRef":"x"}""")]
    [InlineData("dba-plan", """{"statement":"DELETE FROM orders","mode":"actual"}""")]
    [InlineData("dba-recording-poll", """{"recordingId":"no-such"}""")]
    [InlineData("dba-recording-start", """{"sampleIntervalMs":1}""")]
    [InlineData("dba-ddl-preview", """{"action":"drop-database"}""")]
    [InlineData("dba-ddl-apply", """{"previewToken":"x"}""")]
    [InlineData("dba-monitor-snapshot", "[]")]
    [InlineData("dba-column-search", "{}")]
    [InlineData("dba-column-search", """{"term":"email","match":"regex"}""")]
    [InlineData("dba-column-search", """{"term":"email","typeFamilies":["text","blob"]}""")]
    [InlineData("dba-search", "{}")]
    [InlineData("dba-search", """{"clauses":[{"anyOf":[{"text":"orders","mode":"regex"}]}]}""")]
    [InlineData("dba-search", """{"kinds":["table"],"limit":0}""")]
    [InlineData("dba-search", """{"kinds":["table"],"sql":"DROP TABLE orders"}""")]
    [InlineData("dba-view-diff", """{"schema":"main"}""")]
    [InlineData("dba-view-diff", """{"schema":"main","table":"orders","limit":501}""")]
    [InlineData("dba-find-orphans", """{"schema":"main","include":"all"}""")]
    [InlineData("dba-find-duplicates", """{"schema":"main","table":"orders","columns":[]}""")]
    [InlineData("dba-find-duplicates", """{"schema":"main","table":"orders","columns":["a","b","c","d","e","f","g","h","i"]}""")]
    [InlineData("dba-find-duplicates", """{"schema":"main","table":"orders","columns":["a","a"]}""")]
    [InlineData("dba-profile-columns", """{"schema":"main","table":"orders","sample":"some"}""")]
    public async Task A_malformed_payload_is_the_callers_400(string kind, string json)
    {
        var (status, body) = await PostAsync(kind, json);
        status.Should().Be(HttpStatusCode.BadRequest, body.ToString());
    }

    [Fact]
    public async Task The_desktop_dispatcher_registers_every_kind()
    {
        var state = new ConnectionState();
        state.SetInitial($"Data Source={_file}", BifrostDbProvider.Sqlite);
        var dispatcher = new BridgeDispatcher(_ => { });
        new DbaBridgeHandlers(state, DbaServices.Create(state)).Register(new DispatcherRegistry(dispatcher));

        foreach (var kind in DbaBridgeHandlers.Kinds)
        {
            using var doc = JsonDocument.Parse("""{"unknown-probe":1}""");
            var (found, _, error) = await dispatcher.InvokeAsync(kind, doc.RootElement, CancellationToken.None);
            found.Should().BeTrue(kind);
            error!.ClientCaused.Should().BeTrue($"{kind} refuses an unknown property as the caller's error");
        }
    }

    [Fact]
    public void Both_transports_register_the_handlers()
    {
        // The desktop shell builds its dispatcher inside the Photino window callback; the
        // registration line itself is the contract, next to the HTTP endpoint's.
        var root = FindRepoRoot();
        foreach (var file in new[] { "src/BifrostQL.UI/Web/DesktopShell.cs", "src/BifrostQL.UI/Web/HttpBridgeEndpoint.cs" })
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            text.Should().MatchRegex(@"new\s+DbaBridgeHandlers\s*\([^;]*\)\s*\.\s*Register\s*\(", file);
            text.Should().MatchRegex(@"new\s+DataToolsBridgeHandlers\s*\([^;]*\)\s*\.\s*Register\s*\(", file);
        }
    }

    /// <summary>What NativeBridgeHost does for the webview: registrations land on its dispatcher.</summary>
    private sealed class DispatcherRegistry(BridgeDispatcher dispatcher) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => dispatcher.Register(kind, handler);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("BifrostQL.sln not found above the test output.");
    }
}
