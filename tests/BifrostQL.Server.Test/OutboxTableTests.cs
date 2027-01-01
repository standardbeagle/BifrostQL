using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Ngsql;
using BifrostQL.Server.OData;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// What an endpoint serves of the table <c>outbox-table</c> names: nothing until a base metadata rule
/// names the table and sets it visible; then its rows are read under the table's own filters and
/// policy, and no rule lets the API write one. Driven through the production registrars.
/// </summary>
public sealed class OutboxTableTests : IAsyncLifetime
{
    private const string Served = "/graphql";
    private const string Second = "/reports";

    /// <summary>Every way a document can name the outbox; each has a control that the table works once opened.</summary>
    private static readonly string[] Reads =
    [
        "{ event_outbox { data { id payload } } }",
        "{ event_outboxAggregate { _count } }",
        "{ outbox_notes { data { id event_outbox { payload } } } }",
        "{ _table(name: \"event_outbox\") { rows } }",
    ];

    private static readonly string[] Writes =
    [
        "mutation { event_outbox(insert: { aggregate: \"shop.orders\", op: \"update\", payload: \"{}\", created_at: \"2026-12-31T00:00:00Z\", attempts: 0, dead: false }) }",
        "mutation { event_outbox(update: { id: 1, payload: \"{}\" }) }",
        "mutation { event_outbox(upsert: { id: 1, aggregate: \"shop.orders\", op: \"update\", payload: \"{}\", created_at: \"2026-12-31T00:00:00Z\", attempts: 0, dead: false }) }",
        "mutation { event_outbox(delete: { id: 1 }) }",
        "mutation { event_outbox_batch(actions: [{ delete: { id: 1 } }]) }",
    ];

    private readonly CapturedLogs _logs = new();
    private TestEngine _engine;
    private TestDatabase? _database;
    private WebApplication? _app;
    private WebApplication? _receiver;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        if (_receiver is not null)
            await _receiver.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private string Schema => _engine == TestEngine.Postgres ? "public" : "dbo";

    [Theory]
    [InlineData(TestEngine.SqlServer, false)]
    [InlineData(TestEngine.SqlServer, true)]
    [InlineData(TestEngine.Postgres, false)]
    [InlineData(TestEngine.Postgres, true)]
    public async Task ByDefault_TheOutboxIsNotServed_AndEventsAreWritten(TestEngine engine, bool multiEndpoint)
    {
        await StartAsync(engine, multiEndpoint: multiEndpoint);

        foreach (var request in Reads.Concat(Writes))
            (await ErrorsAsync(request)).Should().NotBeEmpty(request);
        (await ServedTablesAsync()).Should().Contain("orders").And.NotContain("event_outbox");
        (await GraphQlAsync("{ __type(name: \"event_outbox\") { name } }"))
            .GetProperty("data").GetProperty("__type").ValueKind.Should().Be(JsonValueKind.Null);
        (await CountAsync()).Should().Be(2, "no request changed the table");
        await TheAdaptersCannotReachItAsync();

        (await ErrorsAsync("mutation { orders(insert: { id: 7, org: \"acme\", item: \"nails\" }) }")).Should().BeEmpty();
        (await CountAsync()).Should().Be(3, "the writer records the change");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task ByDefault_TheODataDoorServesNoOutbox(TestEngine engine)
    {
        await StartAsync(engine, odata: true);

        (await ODataAsync(HttpMethod.Get, "/odata/$metadata")).Body.Should().Contain("orders").And.NotContain("event_outbox");
        (await ODataAsync(HttpMethod.Get, "/odata/orders")).Status.Should().Be(200, "control");
        (await ODataAsync(HttpMethod.Get, "/odata/event_outbox")).Status.Should().Be(404);
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, "*.event_outbox { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.* { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.event_outbox { label: op; policy-actions: read,create }")]
    [InlineData(TestEngine.SqlServer, "dbo.event_outbox { visibility: hidden }")]
    [InlineData(TestEngine.SqlServer, "dbo.event_outbox { policy-default: deny }")]
    [InlineData(TestEngine.Postgres, "public.event_outbox { policy-default: deny }")]
    [InlineData(TestEngine.Postgres, "*.*|has(payload) { visibility: visible }")]
    [InlineData(TestEngine.Postgres, "public.* { visibility: visible; policy-actions: read,create }")]
    public async Task OnlyARuleThatNamesTheTable_OpensIt(TestEngine engine, string rule)
    {
        await StartAsync(engine, [rule]);

        (await ServedTablesAsync()).Should().Contain("orders").And.NotContain("event_outbox");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, "read")]
    [InlineData(TestEngine.SqlServer, "read,create,update,delete")]
    [InlineData(TestEngine.Postgres, "read")]
    [InlineData(TestEngine.Postgres, "read,create,update,delete")]
    public async Task Opened_TheCallersTenantIsRead_AndNothingIsWritten(TestEngine engine, string actions)
    {
        await StartAsync(engine,
            [":root { policy-admin-role: clerk }", $"{{0}}.event_outbox {{ visibility: visible; tenant-filter: tenant; policy-actions: {actions} }}"]);

        foreach (var request in Reads)
            (await ErrorsAsync(request)).Should().BeEmpty(request);
        (await PayloadsAsync("acme")).Should().Equal("{\"id\":1}");
        (await PayloadsAsync("globex")).Should().Equal("{\"id\":2}");

        foreach (var request in Writes)
            (await ErrorsAsync(request)).Should().ContainSingle(request).Which.Should().Contain("is not writable");
        foreach (var action in new[] { MutationIntentAction.Insert, MutationIntentAction.Update, MutationIntentAction.Delete })
            (await FluentActions.Awaiting(() => WriteAsync(action)).Should().ThrowAsync<BifrostExecutionError>())
                .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await CountAsync()).Should().Be(2);
        (await ScalarAsync("SELECT payload FROM event_outbox WHERE id = 1")).Should().Be("{\"id\":1}");

        (await GraphQlAsync("{ _dbSchema(graphQlName: \"event_outbox\") { allowedActions } }")).GetRawText()
            .Should().Contain("read").And.NotContain("create").And.NotContain("update").And.NotContain("delete");
        (await ErrorsAsync("mutation { orders(insert: { id: 7, org: \"acme\", item: \"nails\" }) }")).Should().BeEmpty();
        (await CountAsync()).Should().Be(3, "the writer records the change");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AProfile_DoesNotOpenTheOutbox_AndMayHideIt(TestEngine engine)
    {
        await StartAsync(engine, profiles: schema =>
        [
            new BifrostProfile { Name = "wide", Modules = [], AllowWidening = true, Metadata = [$"{schema}.event_outbox {{ visibility: visible }}"] },
            new BifrostProfile { Name = "other", Modules = [], AllowWidening = true, Metadata = [$":root {{ outbox-table: {schema}.second_outbox }}"] },
        ]);

        foreach (var profile in new[] { null, "wide", "other" })
            (await ServedTablesAsync(profile: profile)).Should().Contain("orders")
                .And.NotContain("event_outbox").And.NotContain("second_outbox", "the profile '{0}'", profile);
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AProfile_MayHideTheOpenedOutbox(TestEngine engine)
    {
        await StartAsync(engine, ["{0}.event_outbox { visibility: visible }"], profiles: schema =>
            [new BifrostProfile { Name = "narrow", Modules = [], Metadata = [$"{schema}.event_outbox {{ visibility: hidden }}"] }]);

        (await ServedTablesAsync()).Should().Contain("event_outbox");
        (await ServedTablesAsync(profile: "narrow")).Should().Contain("orders").And.NotContain("event_outbox");
    }

    /// <summary>A second endpoint over the same database whose own rules name no outbox.</summary>
    [Theory]
    [InlineData(TestEngine.SqlServer, false, "{0}.event_outbox")]
    [InlineData(TestEngine.SqlServer, true, "event_outbox")]
    [InlineData(TestEngine.Postgres, false, "event_outbox")]
    [InlineData(TestEngine.Postgres, true, "{0}.event_outbox")]
    public async Task AnotherEndpointOfTheHost_DoesNotServeTheOutbox(TestEngine engine, bool fromSource, string reference)
    {
        await StartAsync(engine, multiEndpoint: true, secondRules: [], outboxReference: reference, outboxFromSource: fromSource);

        (await ServedTablesAsync(Second)).Should().Contain("orders").And.NotContain("event_outbox");
        foreach (var request in Reads.Concat(Writes))
            (await ErrorsAsync(request, Second)).Should().NotBeEmpty(request);
        (await CountAsync()).Should().Be(2);
        await TheAdaptersCannotReachItAsync(Second);
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AnotherEndpointOfTheHost_OpensTheOutboxForItself_ForReading(TestEngine engine)
    {
        await StartAsync(engine, multiEndpoint: true, secondRules: ["{0}.event_outbox { visibility: visible }"]);

        (await ErrorsAsync(Reads[0], Second)).Should().BeEmpty();
        (await ServedTablesAsync()).Should().NotContain("event_outbox", "the first endpoint's own rules do not open it");
        foreach (var request in Writes)
            (await ErrorsAsync(request, Second)).Should().ContainSingle(request).Which.Should().Contain("is not writable");
        (await CountAsync()).Should().Be(2);
    }

    /// <summary>
    /// The HTTP connector and email sinks send what the database queued. The receiver is this test's own.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSinksSendWhatTheDatabaseQueued_AndNothingFromTheApi(bool opened)
    {
        var received = new ConcurrentQueue<string>();
        var address = await StartReceiverAsync(received);
        await StartAsync(TestEngine.Postgres,
            opened ? ["{0}.event_outbox { visibility: visible; policy-actions: read,create,update,delete }"] : [],
            configuration: new Dictionary<string, string?>
            {
                ["Cdc:Postmark:ServerToken"] = "made-up-token",
                ["Cdc:Postmark:From"] = "shop@example.test",
                ["Cdc:Postmark:BaseAddress"] = address,
                ["Cdc:Http:ResultFunction"] = "public.http_result",
                ["Connectors:Providers:parts:BaseUrl"] = address,
                ["Connectors:Providers:parts:Auth"] = "none",
            });

        var refusals = new List<List<string?>>();
        foreach (var (aggregate, payload) in new[]
                 {
                     ("http.parts.order", HttpPayload("from-the-api")),
                     ("email.invitation", EmailPayload("from-the-api@example.test")),
                 })
        {
            const string insert =
                "mutation($aggregate: String!, $payload: String!) { event_outbox(insert: { aggregate: $aggregate, op: \"insert\", " +
                "payload: $payload, created_at: \"2026-12-31T00:00:00Z\", attempts: 0, dead: false }) }";
            refusals.Add(await ErrorsAsync(insert, variables: new { aggregate, payload }));
        }

        // Rows the database queued: later ids, so a row from the API would have gone out before them.
        await _database!.ExecuteAsync(
            $"INSERT INTO event_outbox (aggregate, op, payload) VALUES ('http.parts.order', 'insert', '{HttpPayload("from-the-database")}');" +
            $"INSERT INTO event_outbox (aggregate, op, payload) VALUES ('email.invitation', 'insert', '{EmailPayload("from-the-database@example.test")}');");
        for (var i = 0; i < 300 && await CountAsync("dispatched_at IS NULL AND aggregate LIKE '%.%r%' AND payload LIKE '%from-the-database%'") > 0; i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        received.Should().Contain(r => r.StartsWith("POST /orders/from-the-database"), "control: the HTTP connector sink runs");
        received.Should().Contain(r => r.StartsWith("POST /email/withTemplate") && r.Contains("from-the-database"), "control: the email sink runs");
        received.Should().NotContain(r => r.Contains("from-the-api"));
        refusals.Should().HaveCount(2).And.OnlyContain(errors => errors.Count > 0);
    }

    private static string HttpPayload(string id) => JsonSerializer.Serialize(new
    {
        request_id = id, provider = "parts", request = new { method = "POST", path = "orders/" + id, body = new { item = "nails" } },
    });

    private static string EmailPayload(string to) => JsonSerializer.Serialize(new { To = to, TemplateModel = new { name = "Ada" } });

    // ---- host ----

    private async Task<string> StartReceiverAsync(ConcurrentQueue<string> received)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _receiver = builder.Build();
        _receiver.Run(async context =>
        {
            using var body = new StreamReader(context.Request.Body);
            received.Enqueue($"{context.Request.Method} {context.Request.Path} {await body.ReadToEndAsync()}");
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"ErrorCode\":0,\"Message\":\"OK\"}");
        });
        await _receiver.StartAsync();
        return _receiver.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    private static string OutboxDdl(TestEngine engine, string name) => engine == TestEngine.Postgres
        ? $"CREATE TABLE {name} (id BIGSERIAL PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT, " +
          "created_at TIMESTAMPTZ NOT NULL DEFAULT now(), dispatched_at TIMESTAMPTZ, attempts INT NOT NULL DEFAULT 0, dead BOOLEAN NOT NULL DEFAULT false);"
        : $"CREATE TABLE {name} (id BIGINT IDENTITY PRIMARY KEY, aggregate NVARCHAR(200) NOT NULL, op NVARCHAR(20) NOT NULL, payload NVARCHAR(MAX) NOT NULL, tenant NVARCHAR(40), " +
          "created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(), dispatched_at DATETIME2, attempts INT NOT NULL DEFAULT 0, dead BIT NOT NULL DEFAULT 0);";

    private async Task StartAsync(
        TestEngine engine, string[]? rules = null, bool multiEndpoint = false, string[]? secondRules = null,
        string outboxReference = "{0}.event_outbox", bool outboxFromSource = false, bool odata = false,
        Func<string, IReadOnlyList<BifrostProfile>>? profiles = null, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        _engine = engine;
        _database = await TestDatabases.CreateAsync(engine, "outbox table");
        await _database.ExecuteAsync(
            OutboxDdl(engine, "event_outbox") + OutboxDdl(engine, "second_outbox") +
            "CREATE TABLE orders (id INT PRIMARY KEY, org VARCHAR(40) NOT NULL, item VARCHAR(40));" +
            "CREATE TABLE outbox_notes (id INT PRIMARY KEY, body VARCHAR(40), event_id BIGINT REFERENCES event_outbox (id));" +
            "INSERT INTO event_outbox (aggregate, op, payload, tenant) VALUES ('shop.orders', 'insert', '{\"id\":1}', 'acme');" +
            "INSERT INTO event_outbox (aggregate, op, payload, tenant) VALUES ('shop.orders', 'insert', '{\"id\":2}', 'globex');" +
            "INSERT INTO outbox_notes VALUES (1, 'checked', 1);");
        if (engine == TestEngine.Postgres)
            await _database.ExecuteAsync(
                "CREATE FUNCTION public.http_result(payload jsonb, status int, headers jsonb, body text) RETURNS void LANGUAGE sql AS $$ SELECT $$;");

        string InSchema(string rule) => rule.Replace("{0}", Schema);
        var outbox = InSchema(outboxReference);
        const string shared = "tenant-context-key: org_id; generic-table: enabled; generic-table-role: clerk";
        var root = outboxFromSource ? $":root {{ {shared} }}" : $":root {{ {shared}; outbox-table: {outbox} }}";
        string[] served = [root, $"{Schema}.orders {{ tenant-filter: org; emit-events: insert }}", .. (rules ?? []).Select(InSchema)];
        IReadOnlyList<IMetadataSource> sources = outboxFromSource ? [new Source(outbox)] : [];

        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(_logs);
        var settings = new Dictionary<string, string?>(configuration ?? new Dictionary<string, string?>())
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = Served,
        };
        for (var i = 0; i < served.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = served[i];
        builder.Configuration.AddInMemoryCollection(settings);

        void Endpoint(BifrostMultiDbOptions options, string path, string[] metadata, IReadOnlyList<IMetadataSource> from) =>
            options.AddEndpoint(e =>
            {
                e.ConnectionString = _database!.ConnectionString;
                e.Provider = Provider;
                e.Path = path;
                e.PlaygroundPath = path + "-play";
                e.DisableAuth = true;
                e.Metadata = metadata;
                e.MetadataSources = from;
            });
        if (multiEndpoint)
            builder.Services.AddBifrostEndpoints(o =>
            {
                if (secondRules is not null)
                    Endpoint(o, Second, [$":root {{ {shared} }}", .. secondRules.Select(InSchema)], []);
                Endpoint(o, Served, served, sources);
            });
        else
            builder.Services.AddBifrostQL(o =>
            {
                o.BindConfiguration(builder.Configuration.GetSection("Bifrost"))
                    .BindConnectionString(_database.ConnectionString)
                    .BindProvider(Provider)
                    .AddMetadataSources(sources);
                foreach (var profile in profiles?.Invoke(Schema) ?? [])
                    o.AddProfile(profile);
                if (odata)
                    o.AddODataEndpoint(d => d.RoutePrefix = "/odata");
            });

        _app = builder.Build();
        // Stands in for the host's authentication: a clerk of the organization the header names.
        _app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "ben"), new Claim(ClaimTypes.Role, "clerk"),
                new Claim("org_id", context.Request.Headers["X-Test-Org"].FirstOrDefault() ?? "acme"),
            ], "test"));
            return next(context);
        });
        if (odata)
            _app.UseBifrostOData();
        if (multiEndpoint)
            _app.UseBifrostEndpoints();
        else
            _app.UseBifrostQL();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private string Provider => _engine == TestEngine.Postgres ? "postgres" : "sqlserver";

    private sealed class Source(string outbox) : IMetadataSource
    {
        public int Priority => 100;

        public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync() =>
            Task.FromResult<IDictionary<string, IDictionary<string, object?>>>(new Dictionary<string, IDictionary<string, object?>>
            {
                [":root"] = new Dictionary<string, object?> { ["outbox-table"] = outbox },
            });
    }

    // ---- callers ----

    private static Dictionary<string, object?> Clerk() => new()
    {
        ["user_id"] = "ben", ["roles"] = new[] { "clerk" }, ["org_id"] = "acme",
    };

    /// <summary>The seam every protocol adapter reads the table list, reads rows and writes through.</summary>
    private async Task TheAdaptersCannotReachItAsync(string endpoint = Served)
    {
        var reads = _app!.Services.GetRequiredService<IQueryIntentExecutor>();
        var model = await reads.GetModelAsync(endpoint);
        model.Tables.Select(t => t.DbName).Should().Contain("orders").And.NotContain("event_outbox");
        var table = model.HiddenTables.Single(t => t.DbName == "event_outbox");
        var query = new GqlObjectQuery
        {
            DbTable = table, SchemaName = table.TableSchema, TableName = table.DbName,
            GraphQlName = table.GraphQlName, Path = table.GraphQlName, ScalarColumns = { new GqlObjectColumn("payload") },
        };
        await FluentActions.Awaiting(() => reads.ExecuteAsync(new QueryIntent { Query = query, Endpoint = endpoint, UserContext = Clerk() }))
            .Should().ThrowAsync<BifrostExecutionError>();
        foreach (var action in Enum.GetValues<MutationIntentAction>())
            await FluentActions.Awaiting(() => WriteAsync(action, endpoint)).Should().ThrowAsync<BifrostExecutionError>();
    }

    private Task WriteAsync(MutationIntentAction action, string endpoint = Served) =>
        _app!.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = $"{Schema}.event_outbox",
            Action = action,
            Data = action == MutationIntentAction.Delete
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?>
                {
                    ["aggregate"] = "shop.orders", ["op"] = "update", ["payload"] = "{}", ["created_at"] = DateTime.UtcNow, ["attempts"] = 0, ["dead"] = false,
                },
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

    private async Task<long> CountAsync(string where = "1 = 1") =>
        Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM event_outbox WHERE {where}"));

    private async Task<(int Status, string Body)> ODataAsync(HttpMethod method, string path)
    {
        using var response = await _client.SendAsync(new HttpRequestMessage(method, path));
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> GraphQlAsync(
        string query, string endpoint = Served, string? profile = null, string org = "acme", object? variables = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(new { query, variables }) };
        request.Headers.Add("X-Test-Org", org);
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<List<string?>> ErrorsAsync(string query, string endpoint = Served, object? variables = null) =>
        (await GraphQlAsync(query, endpoint, variables: variables)).TryGetProperty("errors", out var errors)
            ? errors.EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToList()
            : [];

    private async Task<List<string?>> PayloadsAsync(string org) =>
        (await GraphQlAsync("{ event_outbox { data { payload } } }", org: org))
            .GetProperty("data").GetProperty("event_outbox").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("payload").GetString()).ToList();

    private async Task<List<string?>> ServedTablesAsync(string endpoint = Served, string? profile = null) =>
        (await GraphQlAsync("{ _dbSchema { graphQlName } }", endpoint, profile))
            .GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .Select(t => t.GetProperty("graphQlName").GetString()).ToList();
}
