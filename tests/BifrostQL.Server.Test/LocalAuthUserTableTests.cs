using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Ngsql;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// What an endpoint serves of the table <c>AddBifrostLocalAuth</c> signs users in from: nothing until
/// a base metadata rule names the table and sets it visible; never the password hash; the role list
/// writable only under <c>write-requires</c>. Driven through the production registrars, signed in with
/// the cookie local auth issues.
/// </summary>
public sealed class LocalAuthUserTableTests : IAsyncLifetime
{
    private const string Sue = "sue@shop.test";
    private const string Uma = "uma@shop.test";
    private const string Password = "correct horse battery";
    private const string NewPassword = "another horse battery 7";

    /// <summary>The ways a host registers the two features; each must end in the same served model.</summary>
    public enum Registration { AuthThenEndpoint, EndpointThenAuth, AuthThenEndpoints, EndpointsThenAuth }

    private static readonly PasswordHasher<string> CheapHasher = new(
        Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = 1_000 }));

    private readonly CapturedLogs _logs = new();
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

    private static string Schema(TestEngine engine) => engine == TestEngine.Postgres ? "public" : "dbo";

    /// <summary>The rules that open the table; the role list has no writer.</summary>
    private static string[] Opened(TestEngine engine) =>
        [$"{Schema(engine)}.app_users {{ visibility: visible; policy-actions: read,create,update }}"];

    public static TheoryData<TestEngine, Registration> EnginesAndRegistrations()
    {
        var data = new TheoryData<TestEngine, Registration>();
        foreach (var engine in new[] { TestEngine.SqlServer, TestEngine.Postgres })
            foreach (var registration in Enum.GetValues<Registration>())
                data.Add(engine, registration);
        return data;
    }

    [Theory, MemberData(nameof(EnginesAndRegistrations))]
    public async Task ByDefault_TheUserTableIsNotServed_AndSignInWorks(TestEngine engine, Registration registration)
    {
        await StartAsync(engine, [], registration);
        var sue = await SignInAsync(Sue);

        (await ErrorsAsync(sue, "{ app_users { data { id } } }")).Should().NotBeEmpty();
        (await ErrorsAsync(sue, "mutation { app_users(update: { id: 1, display_name: \"x\" }) }")).Should().NotBeEmpty();
        (await ErrorsAsync(sue, "{ _table(name: \"app_users\") { rows } }")).Should().NotBeEmpty();
        // The related table is served, without a link into the user table.
        (await ErrorsAsync(sue, "{ notes { data { id body } } }")).Should().BeEmpty("control: other tables are served");
        (await ErrorsAsync(sue, "{ notes { data { id app_users { id } } } }")).Should().NotBeEmpty();
        (await ServedTablesAsync(sue)).Should().Contain("notes").And.NotContain("app_users");
        (await ErrorsAsync(sue, "{ __type(name: \"app_users\") { name } }")).Should().BeEmpty();
        (await GraphQlAsync(sue, "{ __type(name: \"app_users\") { name } }"))
            .GetProperty("data").GetProperty("__type").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, "*.app_users { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.* { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.app_users|has(roles) { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.app_users { label: email; policy-actions: read }")]
    [InlineData(TestEngine.SqlServer, "dbo.app_users { visibility: hidden }", "dbo.* { visibility: visible }")]
    [InlineData(TestEngine.SqlServer, "dbo.app_users { visibility: visible }", "dbo.app_* { visibility: hidden }")]
    [InlineData(TestEngine.Postgres, "*.* { visibility: visible }")]
    [InlineData(TestEngine.Postgres, "public.app_user* { visibility: visible }")]
    public async Task OnlyARuleThatNamesTheTable_OpensIt(TestEngine engine, params string[] rules)
    {
        await StartAsync(engine, rules);

        (await ServedTablesAsync(await SignInAsync(Sue))).Should().Contain("notes").And.NotContain("app_users");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AProfileRule_DoesNotOpenTheTable(TestEngine engine)
    {
        await StartAsync(engine, [], profiles: [new BifrostProfile
        {
            Name = "wide", Modules = [], Metadata = Opened(engine), AllowWidening = true,
        }]);

        (await ServedTablesAsync(await SignInAsync(Sue), profile: "wide")).Should().Contain("notes").And.NotContain("app_users");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AProfileRule_MayHideTheOpenedTable(TestEngine engine)
    {
        await StartAsync(engine, Opened(engine), profiles: [new BifrostProfile
        {
            Name = "narrow", Modules = [], Metadata = [$"{Schema(engine)}.app_users {{ visibility: hidden }}"],
        }]);
        var sue = await SignInAsync(Sue);

        (await ServedTablesAsync(sue)).Should().Contain("app_users");
        (await ServedTablesAsync(sue, profile: "narrow")).Should().Contain("notes").And.NotContain("app_users");
    }

    [Theory, MemberData(nameof(EnginesAndRegistrations))]
    public async Task Opened_TheTableIsRead_AndThePasswordHashIsNeitherReadNorWritten(TestEngine engine, Registration registration)
    {
        await StartAsync(engine, Opened(engine), registration);
        var sue = await SignInAsync(Sue);

        (await GraphQlAsync(sue, "{ app_users(sort: [id_asc]) { data { id email roles } } }"))
            .GetProperty("data").GetProperty("app_users").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("email").GetString()).Should().Equal(Sue, Uma);
        // Each request is sent with another column first, so a refusal is about the column.
        foreach (var (request, control) in new[]
                 {
                     ("{ app_users { data { $ } } }", "email"),
                     ("{ app_users(filter: { $: { _eq: \"A\" } }) { data { id } } }", "email"),
                     ("{ app_users(sort: [$_asc]) { data { id } } }", "email"),
                     ("{ app_usersAggregate(groupBy: [$]) { _count } }", "email"),
                     ("{ notes(filter: { app_users: { $: { _eq: \"A\" } } }) { data { id } } }", "email"),
                     ("{ notes { data { app_users { $ } } } }", "email"),
                     ("mutation { app_users(update: { id: 2, $: \"x\" }) }", "display_name"),
                     ("mutation { app_users(insert: { id: #, email: \"c\", $: \"x\" }) }", "display_name"),
                     ("mutation { app_users(upsert: { id: 2, email: \"uma@shop.test\", $: \"x\" }) }", "display_name"),
                 })
        {
            (await ErrorsAsync(sue, request.Replace("$", control).Replace("#", "3"))).Should().BeEmpty(request);
            (await ErrorsAsync(sue, request.Replace("$", "password_hash").Replace("#", "4"))).Should().NotBeEmpty(request);
        }

        const string byColumn = "query($filter: JSON) { _table(name: \"app_users\", filter: $filter) { rows } }";
        object EqualsA(string column) => new { filter = new Dictionary<string, object> { [column] = new { _eq = "A" } } };
        (await ErrorsAsync(sue, byColumn, EqualsA("email"))).Should().BeEmpty("control");
        (await ErrorsAsync(sue, byColumn, EqualsA("password_hash"))).Should().NotBeEmpty();

        var generic = await GraphQlAsync(sue, "{ _table(name: \"app_users\") { columns { name } rows } }");
        generic.GetRawText().Should().Contain("email", "control").And.NotContain("password_hash");
        (await GraphQlAsync(sue, "{ _dbSchema { graphQlName columns { graphQlName } } }")).GetRawText()
            .Should().Contain("display_name", "control").And.NotContain("password_hash");

        // The adapters' doors, which no GraphQL document check guards.
        var reads = _app!.Services.GetRequiredService<IQueryIntentExecutor>();
        var table = (await reads.GetModelAsync("/graphql")).GetTableFromDbName("app_users");
        QueryIntent Read(params string[] columns)
        {
            var query = new GqlObjectQuery
            {
                DbTable = table, SchemaName = table.TableSchema, TableName = table.DbName,
                GraphQlName = table.GraphQlName, Path = table.GraphQlName, Sort = { "id_asc" },
            };
            foreach (var column in columns)
                query.ScalarColumns.Add(new GqlObjectColumn(column));
            return new QueryIntent { Query = query, Endpoint = "/graphql", UserContext = Support() };
        }
        (await reads.ExecuteAsync(Read("id", "email"))).Rows.Should().HaveCount(3, "control");
        await FluentActions.Awaiting(() => reads.ExecuteAsync(Read("id", "password_hash"))).Should().ThrowAsync<BifrostExecutionError>();

        await FluentActions.Awaiting(() => WriteAsync(1, "password_hash", "x")).Should().ThrowAsync<BifrostExecutionError>();
        (await ColumnAsync(1, "password_hash")).Should().NotBe("x");
        await WriteAsync(1, "display_name", "Susan");
        (await ColumnAsync(1, "display_name")).Should().Be("Susan", "control: the same door writes another column");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, "computed-expr", "app_users { computed-expr: shown:String:lower(password_hash) }")]
    [InlineData(TestEngine.Postgres, "search", "app_users { search: email, Password_Hash }")]
    [InlineData(TestEngine.Postgres, "deferrable", "app_users { deferrable: enabled; undo-window: 1d }")]
    public async Task Opened_ARuleThatWorksOnThePasswordHash_StopsTheModelLoad(TestEngine engine, string key, string rule)
    {
        await StartAsync(engine, [.. Opened(engine), $"{Schema(engine)}.{rule}"]);

        var load = await FluentActions.Awaiting(() =>
            _app!.Services.GetRequiredService<IQueryIntentExecutor>().GetModelAsync("/graphql")).Should().ThrowAsync<Exception>();
        load.Which.ToString().Should().Contain($"'{key}' on '{Schema(engine)}.app_users' is refused");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task AMetadataSource_OpensTheTableByName_AndEndsTheMessage(TestEngine engine)
    {
        await StartAsync(engine, [], sources: [new Source($"{Schema(engine)}.app_users")]);

        var sue = await SignInAsync(Sue);
        (await ErrorsAsync(sue, "{ app_users { data { id } } }")).Should().BeEmpty();
        (await ErrorsAsync(sue, "{ app_users { data { password_hash } } }")).Should().NotBeEmpty();
        _logs.Messages.Should().NotContain(m => m.Contains("The local sign-in table"));
    }

    private sealed class Source(string table) : IMetadataSource
    {
        public int Priority => 100;

        public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync() =>
            Task.FromResult<IDictionary<string, IDictionary<string, object?>>>(new Dictionary<string, IDictionary<string, object?>>
            {
                [table] = new Dictionary<string, object?> { ["visibility"] = "visible", ["policy-actions"] = "read" },
            });
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, false)]
    [InlineData(TestEngine.SqlServer, true)]
    [InlineData(TestEngine.Postgres, false)]
    [InlineData(TestEngine.Postgres, true)]
    public async Task Opened_RolesAreWrittenOnlyByANamedWriter(TestEngine engine, bool writerNamed)
    {
        var rules = Opened(engine).ToList();
        if (writerNamed)
            rules.Add($"{Schema(engine)}.app_users.roles {{ write-requires: user-admin }}");
        await StartAsync(engine, rules);
        var sue = await SignInAsync(Sue);
        var uma = await SignInAsync(Uma);

        foreach (var id in new[] { 1, 2 })
            (await ErrorsAsync(sue, $"mutation {{ app_users(update: {{ id: {id}, roles: \"changed\" }}) }}")).Should().NotBeEmpty();
        (await ErrorsAsync(sue, "mutation { app_users(insert: { id: 3, email: \"c\", roles: \"changed\" }) }")).Should().NotBeEmpty();
        await FluentActions.Awaiting(() => WriteAsync(1, "roles", "changed")).Should().ThrowAsync<BifrostExecutionError>();
        (await ColumnAsync(1, "roles")).Should().Be("support");
        (await ColumnAsync(2, "roles")).Should().Be("user-admin");

        (await ErrorsAsync(sue, "mutation { app_users(update: { id: 1, display_name: \"Susan\" }) }")).Should().BeEmpty("control");

        var byUma = await ErrorsAsync(uma, "mutation { app_users(update: { id: 1, roles: \"support,billing\" }) }");
        if (writerNamed)
            byUma.Should().BeEmpty();
        else
            byUma.Should().NotBeEmpty("no rule names a writer");
        (await ColumnAsync(1, "roles")).Should().Be(writerNamed ? "support,billing" : "support");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    public async Task PasswordChange_Works_WithTheTableOpenedOrNot(TestEngine engine)
    {
        await StartAsync(engine, Opened(engine));

        (await _client.PostAsJsonAsync("/auth/password", new { login = Sue, currentPassword = Password, newPassword = NewPassword }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _client.PostAsJsonAsync("/auth/login", new { login = Sue, password = NewPassword })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _client.PostAsJsonAsync("/auth/login", new { login = Sue, password = Password })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(TestEngine.SqlServer, Registration.EndpointThenAuth, true)]
    [InlineData(TestEngine.Postgres, Registration.EndpointsThenAuth, true)]
    [InlineData(TestEngine.Postgres, Registration.AuthThenEndpoint, true, "public.* { visibility: visible }")]
    [InlineData(TestEngine.Postgres, Registration.AuthThenEndpoint, false, "public.app_users { visibility: visible; policy-actions: read }")]
    [InlineData(TestEngine.SqlServer, Registration.AuthThenEndpoint, false, "dbo.app_users { visibility: hidden }")]
    [InlineData(TestEngine.SqlServer, Registration.AuthThenEndpoint, true, "dbo.app_users { visibility: shown }")]
    public async Task TheStart_SaysWhatToSet_UntilARuleNamesTheTable(
        TestEngine engine, Registration registration, bool warns, params string[] rules)
    {
        await StartAsync(engine, rules, registration);

        // No request was made: the line comes from the start itself.
        var lines = _logs.Messages.Where(m => m.StartsWith("Warning ", StringComparison.Ordinal) && m.Contains("app_users")).ToList();
        if (!warns)
        {
            lines.Should().BeEmpty();
            return;
        }
        lines.Should().ContainSingle().Which.Should().ContainAll(
            "/graphql", "app_users { visibility: visible", "policy-actions", "write-requires", "visibility: hidden");
    }

    // ---- host ----

    private async Task StartAsync(
        TestEngine engine, IReadOnlyList<string> rules, Registration registration = Registration.AuthThenEndpoint,
        IReadOnlyList<BifrostProfile>? profiles = null, IReadOnlyList<IMetadataSource>? sources = null)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        _database = await TestDatabases.CreateAsync(engine, "local auth user table");
        await _database.ExecuteAsync(
            "CREATE TABLE app_users (id INT PRIMARY KEY, email VARCHAR(100) NOT NULL, password_hash VARCHAR(400), " +
            "display_name VARCHAR(100), tenant_id VARCHAR(40), roles VARCHAR(100));" +
            "CREATE TABLE notes (id INT PRIMARY KEY, body VARCHAR(100), author_id INT REFERENCES app_users (id));" +
            $"INSERT INTO app_users VALUES (1, '{Sue}', '{CheapHasher.HashPassword(Sue, Password)}', 'Sue', 't', 'support');" +
            $"INSERT INTO app_users VALUES (2, '{Uma}', '{CheapHasher.HashPassword(Uma, Password)}', 'Uma', 't', 'user-admin');" +
            "INSERT INTO notes VALUES (1, 'hello', 1);");

        string[] allRules = [":root { generic-table: enabled; generic-table-role: support }", .. rules];
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(_logs);

        var authFirst = registration is Registration.AuthThenEndpoint or Registration.AuthThenEndpoints;
        if (authFirst)
            AddAuth(builder.Services);
        if (registration is Registration.AuthThenEndpoint or Registration.EndpointThenAuth)
            AddEndpoint(builder.Services, engine, allRules, profiles ?? [], sources ?? []);
        else
            AddEndpoints(builder.Services, engine, allRules, profiles ?? []);
        if (!authFirst)
            AddAuth(builder.Services);
        builder.Services.AddSingleton(sp => new LocalUserStore(
            sp.GetRequiredService<IDbConnFactory>(), sp.GetRequiredService<LocalAuthOptions>(), CheapHasher));

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseBifrostLocalAuth();
        if (registration is Registration.AuthThenEndpoint or Registration.EndpointThenAuth)
            _app.UseBifrostQL();
        else
            _app.UseBifrostEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private void AddAuth(IServiceCollection services) =>
        services.AddBifrostLocalAuth(_database!.ConnectionString, o => o.RequireMfa = false);

    private static string Provider(TestEngine engine) => engine == TestEngine.Postgres ? "postgres" : "sqlserver";

    private void AddEndpoint(IServiceCollection services, TestEngine engine, string[] rules, IReadOnlyList<BifrostProfile> profiles,
        IReadOnlyList<IMetadataSource> sources)
    {
        var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < rules.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddBifrostQL(o =>
        {
            o.BindConfiguration(config.GetSection("Bifrost"))
                .BindConnectionString(_database!.ConnectionString)
                .BindProvider(Provider(engine))
                .AddMetadataSources(sources);
            foreach (var profile in profiles)
                o.AddProfile(profile);
        });
    }

    private void AddEndpoints(IServiceCollection services, TestEngine engine, string[] rules, IReadOnlyList<BifrostProfile> profiles) =>
        services.AddBifrostEndpoints(o =>
        {
            o.AddEndpoint(e =>
            {
                e.ConnectionString = _database!.ConnectionString;
                e.Provider = Provider(engine);
                e.Path = "/graphql";
                e.PlaygroundPath = "/graphiql";
                e.DisableAuth = true;
                e.Metadata = rules;
            });
            foreach (var profile in profiles)
                o.AddProfile(profile);
        });

    // ---- callers ----

    private static Dictionary<string, object?> Support() => new()
    {
        ["user_id"] = "1",
        ["roles"] = new[] { "support" },
    };

    private Task WriteAsync(int id, string column, string value) =>
        _app!.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "app_users",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { [column] = value },
            PrimaryKey = [id],
            UserContext = Support(),
            Endpoint = "/graphql",
        });

    private async Task<string?> ColumnAsync(int id, string column)
    {
        await using var conn = _database!.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {column} FROM app_users WHERE id = {id}";
        return await cmd.ExecuteScalarAsync() as string;
    }

    private async Task<string> SignInAsync(string login)
    {
        var response = await _client.PostAsJsonAsync("/auth/login", new { login, password = Password });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private async Task<JsonElement> GraphQlAsync(string cookie, string query, string? profile = null, object? variables = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = JsonContent.Create(new { query, variables }) };
        request.Headers.Add("Cookie", cookie);
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<List<string?>> ErrorsAsync(string cookie, string query, object? variables = null) =>
        (await GraphQlAsync(cookie, query, variables: variables)).TryGetProperty("errors", out var errors)
            ? errors.EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToList()
            : [];

    private async Task<List<string?>> ServedTablesAsync(string cookie, string? profile = null) =>
        (await GraphQlAsync(cookie, "{ _dbSchema { graphQlName } }", profile))
            .GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .Select(t => t.GetProperty("graphQlName").GetString()).ToList();
}
