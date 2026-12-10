using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>:root { user-context-function-args }</c> on PostgreSQL behind the production registrar: a
/// function that records its arguments receives the request's cookie and header and the identity's
/// claims as bound text, a missing or over-long value as NULL, and a front door with no HTTP request
/// (the adapter contract pgwire, RESP and LDAP use) NULL for both selectors. A function whose
/// parameter count does not match the list fails model load naming both counts.
/// </summary>
public sealed class UserContextFunctionArgsIntegrationTests
{
    private const string Ddl =
        """
        CREATE TABLE calls (id serial PRIMARY KEY, subject text, account text, api_account text, amr text, org text);
        CREATE TABLE memos (id serial PRIMARY KEY, body text NOT NULL);
        INSERT INTO memos (body) VALUES ('memo');
        CREATE FUNCTION public.sign_in_context(
            p_subject text, p_email text, p_account text, p_api_account text, p_amr text, p_org text)
        RETURNS TABLE (tenant_id text) LANGUAGE plpgsql VOLATILE AS $fn$
        BEGIN
          INSERT INTO calls (subject, account, api_account, amr, org)
          VALUES (p_subject, p_account, p_api_account, p_amr, p_org);
          RETURN QUERY SELECT coalesce(p_account, 'default')::text;
        END $fn$;
        """;

    private static readonly string[] Metadata =
    {
        ":root { user-context-function: public.sign_in_context; " +
        "user-context-function-args: cookie:five_account, header:X-Five-Account, claim:amr, claim:organization }",
    };

    [SkippableFact]
    public async Task ACookie_AHeader_AndClaims_ReachTheFunction_AsText()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartAsync(Ddl, Metadata);

        var status = await host.QueryAsync(cookie: "acct-b", header: "acct-api",
            amr: new[] { "pwd", "otp" }, organization: "{\"acme\":{\"id\":\"o1\"},\"beta\":{}}");

        status.Should().Be(HttpStatusCode.OK);
        var call = await host.LastCallAsync();
        call.Should().Equal("google|ann", "acct-b", "acct-api", "pwd otp", "acme beta");
    }

    [SkippableFact]
    public async Task AMissingCookie_IsNull_AndAnOverLongHeader_IsNull()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartAsync(Ddl, Metadata);

        (await host.QueryAsync(cookie: null, header: new string('h', 300), amr: Array.Empty<string>(), organization: null))
            .Should().Be(HttpStatusCode.OK);

        (await host.LastCallAsync()).Should().Equal("google|ann", null, null, null, null);
    }

    [SkippableFact]
    public async Task AFrontDoorWithoutAnHttpRequest_PassesNullSelectors_ButTheClaims()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartAsync(Ddl, Metadata);

        var context = await host.Adapter.ProjectAsync(Principal("google|cat", new[] { "hwk" }, null));

        context["tenant_id"].Should().Be("default");
        (await host.LastCallAsync()).Should().Equal("google|cat", null, null, "hwk", null);
    }

    [SkippableFact]
    public async Task AFunctionWhoseParametersDoNotMatchTheList_FailsModelLoad_NamingBothCounts()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "ucf_args_arity");
        await ExecAsync(database.ConnectionString,
            """
            CREATE TABLE memos (id serial PRIMARY KEY, body text NOT NULL);
            CREATE FUNCTION public.sign_in_context(p_subject text, p_email text, p_account text)
            RETURNS TABLE (tenant_id text) LANGUAGE sql AS $fn$ SELECT p_account $fn$;
            """);

        var loader = new DbModelLoader(new PostgresDbConnFactory(database.ConnectionString), new MetadataLoader(new[]
        {
            ":root { user-context-function: public.sign_in_context; " +
            "user-context-function-args: cookie:five_account, header:X-Five-Account }",
        }));
        var act = () => loader.LoadAsync();

        (await act.Should().ThrowAsync<ModelConfigValidationException>())
            .Which.Message.Should().Contain("takes 3 parameters").And.Contain("called with 4");
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static ClaimsPrincipal Principal(string subject, string[] amr, string? organization)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, subject),
            new(ClaimTypes.Email, subject.Replace("google|", "") + "@example.com"),
        };
        claims.AddRange(amr.Select(a => new Claim("amr", a)));
        if (organization is not null)
            claims.Add(new Claim("organization", organization, "JSON"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>The probe front door: projects a principal on a carrier with no request, as the raw wire logins do.</summary>
    public sealed class ProbeAdapter : IProtocolAdapter
    {
        private readonly IBifrostAuthContextFactory _auth;
        private readonly IServiceProvider _services;

        public ProbeAdapter(IBifrostAuthContextFactory auth, IServiceProvider services)
        {
            _auth = auth;
            _services = services;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async ValueTask<IDictionary<string, object?>> ProjectAsync(ClaimsPrincipal principal)
        {
            await using var scope = _services.CreateAsyncScope();
            var carrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = principal };
            return await _auth.CreateUserContextAsync(carrier, scope.ServiceProvider, CancellationToken.None);
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly HttpClient _client;
        private readonly TestDatabase _database;

        private Host(IHost host, TestDatabase database)
        {
            _host = host;
            _client = host.GetTestClient();
            _database = database;
        }

        public ProbeAdapter Adapter => _host.Services.GetRequiredService<ProbeAdapter>();

        public static async Task<Host> StartAsync(string ddl, string[] metadata)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "ucf_args");
            await ExecAsync(database.ConnectionString, ddl);
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, c => new PostgresDbConnFactory(c));
            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(database.ConnectionString)
                        .BindProvider("postgres")
                        .AddProtocolAdapter<ProbeAdapter>());
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        var headers = context.Request.Headers;
                        if (headers.TryGetValue("X-Test-User", out var user))
                            context.User = Principal(user.ToString(), headers["X-Test-Amr"].Select(a => a!).ToArray(),
                                headers.TryGetValue("X-Test-Org", out var org) ? org.ToString() : null);
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
            return new Host(host, database);
        }

        public async Task<HttpStatusCode> QueryAsync(string? cookie, string? header, string[] amr, string? organization)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query = "{ memos { data { body } } }" }), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Test-User", "google|ann");
            foreach (var value in amr)
                request.Headers.Add("X-Test-Amr", value);
            if (organization is not null)
                request.Headers.Add("X-Test-Org", organization);
            if (cookie is not null)
                request.Headers.Add("Cookie", "five_account=" + cookie);
            if (header is not null)
                request.Headers.Add("X-Five-Account", header);
            using var response = await _client.SendAsync(request);
            return response.StatusCode;
        }

        public async Task<string?[]> LastCallAsync()
        {
            await using var conn = new NpgsqlConnection(_database.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT subject, account, api_account, amr, org FROM calls ORDER BY id DESC LIMIT 1", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("the function was called");
            return Enumerable.Range(0, 5).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i)).ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await _database.DisposeAsync();
        }
    }
}
