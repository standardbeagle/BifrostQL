using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Ngsql;
using BifrostQL.Server.Hooks;
using BifrostQL.Server.OData;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test.Hooks;

/// <summary>
/// What the host serves of the table <c>Hooks:Inbox:Table</c> names: nothing until a base metadata rule
/// names the table and sets it visible, and then its rows for reading only. A signed call is stored and
/// handled by the table's trigger in every case.
/// </summary>
public sealed class InboxTableTests : IAsyncLifetime
{
    private const string Served = "/graphql";
    private const string Second = "/reports";
    private const string Secret = "made-up-secret";

    private static readonly string[] Reads =
    [
        "{ webhook_inbox { data { id source payload } } }",
        "{ webhook_inboxAggregate { _count } }",
        "{ inbox_notes { data { id webhook_inbox { source } } } }",
        "{ _table(name: \"webhook_inbox\") { rows } }",
    ];

    private static readonly string[] Writes =
    [
        "mutation { webhook_inbox(insert: { source: \"shop\", received_at: \"2026-12-31T00:00:00Z\", payload: \"{}\" }) }",
        "mutation { webhook_inbox(update: { id: 1, error: \"none\" }) }",
        "mutation { webhook_inbox(upsert: { id: 1, source: \"shop\", received_at: \"2026-12-31T00:00:00Z\", payload: \"{}\" }) }",
        "mutation { webhook_inbox(delete: { id: 1 }) }",
        "mutation { webhook_inbox_batch(actions: [{ delete: { id: 1 } }]) }",
    ];

    private static readonly MutationIntentAction[] IntentWrites =
        [MutationIntentAction.Insert, MutationIntentAction.Update, MutationIntentAction.Delete];

    private TestDatabase? _database;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Theory]
    [InlineData("public.webhook_inbox", false)]
    [InlineData("webhook_inbox", true)]
    public async Task ByDefault_TheInboxIsNotServed_AndASignedCallIsHandled(string table, bool multiEndpoint)
    {
        await StartAsync([], table, multiEndpoint);

        foreach (var request in Reads.Concat(Writes))
            (await ErrorsAsync(request)).Should().NotBeEmpty(request);
        (await ServedTablesAsync()).Should().Contain("orders").And.NotContain("webhook_inbox");
        (await ScalarAsync("SELECT count(*) FROM webhook_inbox")).Should().Be(1L);
        await TheAdaptersCannotReachItAsync(Served);

        await ASignedCallIsStoredOnceAndHandledAsync();
    }

    [Fact]
    public async Task ByDefault_TheODataDoorServesNoInbox()
    {
        await StartAsync([]);

        (await ODataAsync("/odata/$metadata")).Body.Should().Contain("orders").And.NotContain("webhook_inbox");
        (await ODataAsync("/odata/orders")).Status.Should().Be(HttpStatusCode.OK, "control");
        (await ODataAsync("/odata/webhook_inbox")).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("*.webhook_inbox { visibility: visible }")]
    [InlineData("public.* { visibility: visible; policy-actions: read,create }")]
    [InlineData("public.webhook_inbox { policy-actions: read,create }")]
    [InlineData("public.webhook_inbox { visibility: hidden }")]
    public async Task OnlyARuleThatNamesTheTable_OpensIt(string rule)
    {
        await StartAsync([rule]);

        (await ServedTablesAsync()).Should().Contain("orders").And.NotContain("webhook_inbox");
        await ASignedCallIsStoredOnceAndHandledAsync();
    }

    [Theory]
    [InlineData("read")]
    [InlineData("read,create,update,delete")]
    public async Task Opened_TheInboxIsRead_AndNotWritten(string actions)
    {
        await StartAsync([":root { policy-admin-role: clerk }", $"public.webhook_inbox {{ visibility: visible; policy-actions: {actions} }}"]);

        foreach (var request in Reads)
            (await ErrorsAsync(request)).Should().BeEmpty(request);
        foreach (var request in Writes)
            (await ErrorsAsync(request)).Should().ContainSingle(request).Which.Should().Contain("is not writable");
        foreach (var action in IntentWrites)
            (await FluentActions.Awaiting(() => WriteAsync(action, Served)).Should().ThrowAsync<BifrostExecutionError>())
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT count(*) FROM webhook_inbox WHERE error IS NULL")).Should().Be(1L);
        (await GraphQlAsync("{ _dbSchema(graphQlName: \"webhook_inbox\") { allowedActions } }")).GetRawText()
            .Should().Contain("read").And.NotContain("create").And.NotContain("update").And.NotContain("delete");

        await ASignedCallIsStoredOnceAndHandledAsync();
    }

    [Fact]
    public async Task AProfile_DoesNotOpenTheInbox()
    {
        await StartAsync([], profiles:
            [new BifrostProfile { Name = "wide", Modules = [], AllowWidening = true, Metadata = ["public.webhook_inbox { visibility: visible }"] }]);

        (await ServedTablesAsync(profile: "wide")).Should().Contain("orders").And.NotContain("webhook_inbox");
    }

    [Fact]
    public async Task AProfile_MayHideTheOpenedInbox()
    {
        await StartAsync(["public.webhook_inbox { visibility: visible }"], profiles:
            [new BifrostProfile { Name = "narrow", Modules = [], Metadata = ["public.webhook_inbox { visibility: hidden }"] }]);

        (await ServedTablesAsync()).Should().Contain("webhook_inbox");
        (await ServedTablesAsync(profile: "narrow")).Should().Contain("orders").And.NotContain("webhook_inbox");
    }

    [Fact]
    public async Task AnotherEndpointOfTheHost_DoesNotServeTheInbox()
    {
        await StartAsync(["public.webhook_inbox { visibility: visible }"], multiEndpoint: true);

        (await ServedTablesAsync()).Should().Contain("webhook_inbox", "control: its own endpoint opens it");
        (await ServedTablesAsync(Second)).Should().Contain("orders").And.NotContain("webhook_inbox");
        foreach (var request in Reads.Concat(Writes))
            (await ErrorsAsync(request, Second)).Should().NotBeEmpty(request);
        await TheAdaptersCannotReachItAsync(Second);
    }

    [Theory]
    [InlineData("")]
    [InlineData("visibility: visible;")]
    public async Task Retention_TrimsTheInbox(string visibility)
    {
        await StartAsync([$"public.webhook_inbox {{ {visibility} ttl: 1d after received_at }}"]);
        await _database!.ExecuteAsync("INSERT INTO webhook_inbox (source, received_at, payload) VALUES ('old', now() - interval '9 days', '{}');");
        var reads = _app!.Services.GetRequiredService<IQueryIntentExecutor>();
        var engine = new RetentionPurgeEngine(
            reads, _app.Services.GetRequiredService<IMutationIntentExecutor>(),
            _app.Services.GetRequiredService<BifrostQL.Core.Schema.PathCache<GraphQL.Inputs>>());

        await engine.PurgeOnceAsync(
            await reads.GetModelAsync(Served), new PostgresDbConnFactory(_database.ConnectionString), Served, CancellationToken.None);

        (await ScalarAsync("SELECT string_agg(source, ',') FROM webhook_inbox")).Should().Be("seed");
    }

    private async Task ASignedCallIsStoredOnceAndHandledAsync()
    {
        foreach (var expected in new[] { "received", "duplicate" })
        {
            const string body = "{\"id\":\"evt_1\",\"type\":\"order.paid\"}";
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/shop") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Signature", "sha256=" + HookSignature.Hex(Secret, null, Encoding.UTF8.GetBytes(body)));
            using var response = await _client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Contain(expected);
        }
        (await ScalarAsync("SELECT count(*) FROM webhook_inbox WHERE delivery_id = 'evt_1' AND processed_at IS NOT NULL")).Should().Be(1L);

        using var unsigned = await _client.PostAsync("/hooks/shop", new StringContent("{\"id\":\"evt_2\"}", Encoding.UTF8, "application/json"));
        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ScalarAsync("SELECT count(*) FROM webhook_inbox WHERE delivery_id = 'evt_2'")).Should().Be(0L);
    }

    // ---- host ----

    private async Task StartAsync(
        string[] rules, string table = "public.webhook_inbox", bool multiEndpoint = false, IReadOnlyList<BifrostProfile>? profiles = null)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        _database = await TestDatabases.CreateAsync(TestEngine.Postgres, "inbox table");
        await _database.ExecuteAsync("""
            CREATE TABLE webhook_inbox (
              id bigserial PRIMARY KEY, source text NOT NULL, received_at timestamptz NOT NULL DEFAULT now(), delivery_id text,
              payload jsonb NOT NULL, processed_at timestamptz, error text, UNIQUE (source, delivery_id));
            CREATE TABLE orders (id int PRIMARY KEY, item varchar(40));
            CREATE TABLE inbox_notes (id int PRIMARY KEY, inbox_id bigint REFERENCES webhook_inbox (id) ON DELETE CASCADE);
            INSERT INTO webhook_inbox (source, payload) VALUES ('seed', '{}');
            INSERT INTO inbox_notes VALUES (1, 1);
            CREATE FUNCTION handle_call() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN UPDATE webhook_inbox SET processed_at = now() WHERE id = NEW.id; RETURN NULL; END $$;
            CREATE TRIGGER handle_call AFTER INSERT ON webhook_inbox FOR EACH ROW EXECUTE FUNCTION handle_call();
            """);

        string[] served = [":root { generic-table: enabled; generic-table-role: clerk }", .. rules];
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = Served,
            ["Hooks:Inbox:Table"] = table,
            ["Hooks:Endpoint"] = multiEndpoint ? Served : null,
            ["Hooks:Routes:0:Name"] = "shop",
            ["Hooks:Routes:0:Auth"] = "anonymous",
            ["Hooks:Routes:0:Handler"] = "inbox",
            ["Hooks:Routes:0:DeliveryIdPath"] = "id",
            ["Hooks:Routes:0:Signature:Scheme"] = "hmac-sha256",
            ["Hooks:Routes:0:Signature:Header"] = "X-Signature",
            ["Hooks:Routes:0:Signature:Secrets"] = Secret,
        };
        for (var i = 0; i < served.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = served[i];
        builder.Configuration.AddInMemoryCollection(settings);

        if (multiEndpoint)
            builder.Services.AddBifrostEndpoints(o =>
            {
                foreach (var (path, metadata) in new[] { (Second, served[..1]), (Served, served) })
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = _database.ConnectionString;
                        e.Provider = "postgres";
                        e.Path = path;
                        e.PlaygroundPath = path + "-play";
                        e.DisableAuth = true;
                        e.Metadata = metadata;
                    });
            });
        else
            builder.Services.AddBifrostQL(o =>
            {
                o.BindConfiguration(builder.Configuration.GetSection("Bifrost"))
                    .BindConnectionString(_database.ConnectionString)
                    .BindProvider("postgres")
                    .AddODataEndpoint(d => d.RoutePrefix = "/odata");
                foreach (var profile in profiles ?? [])
                    o.AddProfile(profile);
            });

        _app = builder.Build();
        // Stands in for the host's authentication: every caller is a clerk.
        _app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "ben"), new Claim(ClaimTypes.Role, "clerk")], "test"));
            return next(context);
        });
        if (multiEndpoint)
            _app.UseBifrostEndpoints();
        else
        {
            _app.UseBifrostOData();
            _app.UseBifrostQL();
        }
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    // ---- callers ----

    private static Dictionary<string, object?> Clerk() => new() { ["user_id"] = "ben", ["roles"] = new[] { "clerk" } };

    /// <summary>The seam every protocol adapter reads the table list, reads rows and writes through.</summary>
    private async Task TheAdaptersCannotReachItAsync(string endpoint)
    {
        var reads = _app!.Services.GetRequiredService<IQueryIntentExecutor>();
        var model = await reads.GetModelAsync(endpoint);
        model.Tables.Select(t => t.DbName).Should().Contain("orders").And.NotContain("webhook_inbox");
        var table = model.HiddenTables.Single(t => t.DbName == "webhook_inbox");
        var query = new GqlObjectQuery
        {
            DbTable = table, SchemaName = table.TableSchema, TableName = table.DbName,
            GraphQlName = table.GraphQlName, Path = table.GraphQlName, ScalarColumns = { new GqlObjectColumn("source") },
        };
        await FluentActions.Awaiting(() => reads.ExecuteAsync(new QueryIntent { Query = query, Endpoint = endpoint, UserContext = Clerk() }))
            .Should().ThrowAsync<BifrostExecutionError>();
        foreach (var action in IntentWrites)
            await FluentActions.Awaiting(() => WriteAsync(action, endpoint)).Should().ThrowAsync<BifrostExecutionError>();
    }

    private Task WriteAsync(MutationIntentAction action, string endpoint) =>
        _app!.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "public.webhook_inbox",
            Action = action,
            Data = action == MutationIntentAction.Delete
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?> { ["source"] = "shop", ["payload"] = "{}", ["received_at"] = DateTimeOffset.UtcNow },
            PrimaryKey = action == MutationIntentAction.Insert ? null : [1L],
            UserContext = Clerk(),
            Endpoint = endpoint,
        });

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = _database!.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private async Task<(HttpStatusCode Status, string Body)> ODataAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> GraphQlAsync(string query, string endpoint = Served, string? profile = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(new { query }) };
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<List<string?>> ErrorsAsync(string query, string endpoint = Served) =>
        (await GraphQlAsync(query, endpoint)).TryGetProperty("errors", out var errors)
            ? errors.EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToList()
            : [];

    private async Task<List<string?>> ServedTablesAsync(string endpoint = Served, string? profile = null) =>
        (await GraphQlAsync("{ _dbSchema { graphQlName } }", endpoint, profile))
            .GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .Select(t => t.GetProperty("graphQlName").GetString()).ToList();
}
