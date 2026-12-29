using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.SavedObjects;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A projection that fails because the server's own dependency failed (the database the
/// user-context function reads is unreachable, its pool is exhausted, a pooled connection was
/// killed) is not a refused identity. It used to be answered 403 "The caller identity is not
/// accepted by this deployment." on every surface, which a client takes as final and signs the
/// user out on. It is now <see cref="BifrostIdentityOutcome.Unavailable"/>, answered 503 with
/// <c>Retry-After</c>, still failing closed. An identity the rules refuse (an unmapped issuer, a
/// function that answered no person) keeps its 403.
/// </summary>
public sealed class IdentityGateUnavailableTests : IAsyncLifetime
{
    private const string WirePath = "/wire";
    private string _dbPath = null!;
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"identity-unavailable-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    // ---- the classification ----

    public static TheoryData<string> InfrastructureFaults() => new()
    {
        "db", "db-wrapped-by-server-fault", "timeout", "pool-timeout", "socket", "internal-cancel", "aggregate-db",
    };

    public static TheoryData<string> IdentityRefusals() => new()
    {
        "unmapped-issuer", "no-person", "contract-violation", "case-colliding-keys", "function-raised", "missing-function",
    };

    [Theory]
    [MemberData(nameof(InfrastructureFaults))]
    public async Task A_projection_a_server_dependency_failed_under_is_Unavailable(string fault)
    {
        var http = Request(new ThrowingFactory(fault));

        var (outcome, userContext) = await BifrostIdentityGate.ProjectAsync(http);

        outcome.Should().Be(BifrostIdentityOutcome.Unavailable);
        userContext.Should().BeEmpty("an unavailable projection carries no identity");
        BifrostIdentityGate.Refuses(outcome, requireAuth: false).Should().BeTrue("it still fails closed");
    }

    [Theory]
    [MemberData(nameof(IdentityRefusals))]
    public async Task A_projection_the_identity_rules_refuse_stays_Unprojectable(string fault)
    {
        var http = Request(new ThrowingFactory(fault));

        var (outcome, _) = await BifrostIdentityGate.ProjectAsync(http);

        outcome.Should().Be(BifrostIdentityOutcome.Unprojectable);
    }

    [Fact]
    public async Task A_database_fault_after_the_client_left_is_not_reported_as_the_servers_fault()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        var http = Request(new ThrowingFactory("db"));
        http.RequestAborted = aborted.Token;

        var (outcome, _) = await BifrostIdentityGate.ProjectAsync(http);

        outcome.Should().Be(BifrostIdentityOutcome.Unprojectable);
    }

    [Fact]
    public async Task The_workflow_helper_throws_the_unavailable_exception_not_the_rejected_one()
    {
        var http = Request(new ThrowingFactory("db"));

        var act = async () => await http.GetBifrostUserContextAsync();

        await act.Should().ThrowAsync<BifrostIdentityUnavailableException>();
    }

    // ---- the surfaces ----

    [Fact]
    public async Task The_GraphQL_mount_answers_a_database_fault_503_with_Retry_After()
    {
        await StartAsync(new ThrowingFactory("db"));

        using var response = await PostAsync("/graphql");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
        var message = await ErrorMessageAsync(response);
        message.Should().Be(BifrostIdentityGate.UnavailableMessage);
        message.Should().NotContain("not accepted");
    }

    [Fact]
    public async Task The_GraphQL_mount_still_answers_an_identity_it_refuses_403()
    {
        await StartAsync(new ThrowingFactory("unmapped-issuer"));

        using var response = await PostAsync("/graphql");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.RetryAfter.Should().BeNull();
        (await ErrorMessageAsync(response)).Should().Be(BifrostIdentityRejectedException.WireMessage);
    }

    [Fact]
    public async Task The_frontend_mount_answers_a_database_fault_503_with_Retry_After()
    {
        await StartAsync(new ThrowingFactory("db"));

        using var response = await PostAsync(WirePath);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task The_saved_objects_mount_answers_a_database_fault_503_with_Retry_After()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"saved-objects-unavailable-{Guid.NewGuid():N}");
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostSavedObjects(new FileSavedObjectStore(dir));
                services.AddSingleton<IBifrostAuthContextFactory>(new ThrowingFactory("db"));
            });
            web.Configure(app =>
            {
                app.Use((context, next) => { context.User = Signed(); return next(context); });
                app.UseBifrostSavedObjects();
            });
        }).StartAsync();

        using var response = await _host.GetTestClient().GetAsync("/_saved-objects/query");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
        Directory.Exists(dir).Should().BeFalse("nothing reached the store");
    }

    // ---- fixtures ----

    private static ClaimsPrincipal Signed()
        => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u-1") }, "test"));

    private static DefaultHttpContext Request(IBifrostAuthContextFactory factory)
    {
        var services = new ServiceCollection().AddSingleton(factory).BuildServiceProvider();
        return new DefaultHttpContext { User = Signed(), RequestServices = services };
    }

    private async Task StartAsync(IBifrostAuthContextFactory factory)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        }).Build();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite"));
                services.AddBifrostEngine();
                services.AddSingleton(factory);
            });
            web.Configure(app =>
            {
                app.Use((context, next) => { context.User = Signed(); return next(context); });
                app.UseBifrostQL();
                app.UseBifrostFrontend(WirePath, new GraphQLFrontend(new GraphQL.SystemTextJson.GraphQLSerializer()),
                    requireAuthentication: false);
            });
        }).StartAsync();
    }

    private Task<HttpResponseMessage> PostAsync(string path)
        => _host!.GetTestClient().SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = "{ __typename }" }), Encoding.UTF8, "application/json"),
        });

    private static async Task<string?> ErrorMessageAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("errors")[0].GetProperty("message").GetString();
    }

    /// <summary>A driver error, as Npgsql raises for a killed connection or an exhausted pool.</summary>
    private sealed class FakeDbException(string? sqlState, Exception? inner = null) : DbException("driver error", inner)
    {
        public override string? SqlState => sqlState;
    }

    /// <summary>A host's factory whose projection fails with the named fault.</summary>
    private sealed class ThrowingFactory(string fault) : IBifrostAuthContextFactory
    {
        public IDictionary<string, object?> CreateUserContext(HttpContext context) => fault switch
        {
            // 57P01: terminating connection due to administrator command.
            "db" => throw new FakeDbException("57P01"),
            // As UserContextFunction.RunAsync throws it: the wire-safe error, the driver error inside.
            "db-wrapped-by-server-fault" => throw new BifrostExecutionError(
                "The caller's user context could not be loaded.", new FakeDbException("57P01")),
            "timeout" => throw new TimeoutException("timed out"),
            // Npgsql's "The connection pool has been exhausted": no SQLSTATE, a TimeoutException inside.
            "pool-timeout" => throw new FakeDbException(null, new TimeoutException()),
            "socket" => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused),
            "internal-cancel" => throw new OperationCanceledException("an internal deadline"),
            "aggregate-db" => throw new AggregateException(new FakeDbException("08006")),
            // A function that raises on purpose (P0001), or one that does not exist (42883).
            "function-raised" => throw new BifrostExecutionError(
                "The caller's user context could not be loaded.", new FakeDbException("P0001")),
            "missing-function" => throw new FakeDbException("42883"),
            "unmapped-issuer" => throw new InvalidOperationException("unmapped issuer"),
            "no-person" => throw new UserContextRefusedException(),
            "contract-violation" => throw BifrostErrorSink.ServerFault(
                "The caller's user context could not be loaded.", "column 'sub' names a reserved identity key", "test"),
            "case-colliding-keys" => new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = "u", ["org"] = "a", ["ORG"] = "b" },
            _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
        };
    }
}
