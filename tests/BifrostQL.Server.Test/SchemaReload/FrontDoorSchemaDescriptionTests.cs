using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.OData;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Test.OData;
using BifrostQL.Server.Test.Pgwire;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// The front doors that describe their schema (GraphQL introspection, OData <c>$metadata</c>, the
/// PostgreSQL catalog) describe the caller's own model: a profile that hides a column and a table
/// leaves both out, and a reload that tightens the metadata applies to the next description. gRPC
/// reflection has the same facts in GrpcReflectionModelTests, the MCP tools in
/// McpProfileSchemaListingTests.
/// </summary>
public sealed class FrontDoorSchemaDescriptionTests : IAsyncLifetime
{
    private const string Curated = "curated";
    private const string Endpoint = "/graphql";
    private static readonly string[] AllColumns = { "id", "email", "name" };
    private static readonly string[] CuratedColumns = { "id", "name" };

    private readonly SwitchableMetadataSource _source = new();
    private SchemaReloadHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await SchemaReloadHost.StartAsync(
        "CREATE TABLE customers (id INTEGER PRIMARY KEY, email TEXT NULL, name TEXT NOT NULL);" +
        "CREATE TABLE order_items (id INTEGER PRIMARY KEY, sku TEXT NOT NULL);",
        Array.Empty<string>(),
        options => options
            .AddMetadataSources(new[] { _source })
            .AddProfile(new BifrostProfile
            {
                Name = Curated,
                Metadata = new[] { "*.customers.email { visibility: hidden }", "*.order_items { visibility: hidden }" },
            }));

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private IQueryIntentExecutor Reads => _host.Services.GetRequiredService<IQueryIntentExecutor>();

    /// <summary>Hides, for every caller, what the profile hides for its own.</summary>
    private async Task TightenAsync()
    {
        _source.Tables = new Dictionary<string, IDictionary<string, object?>>
        {
            ["main.customers"] = new Dictionary<string, object?>
            {
                ["policy-actions"] = "read", ["policy-read-deny"] = "email",
            },
            ["main.order_items"] = new Dictionary<string, object?> { ["visibility"] = "hidden" },
        };
        (await _host.Services.GetRequiredService<BifrostQL.Server.SchemaReload.IBifrostSchemaReloader>()
            .ReloadAsync(Endpoint)).Succeeded.Should().BeTrue();
    }

    /// <summary>
    /// <paramref name="describe"/> answers the described columns of each table, by table name,
    /// for a caller under the given profile (null for none).
    /// </summary>
    private async Task AssertDescribesTheCallersModelAsync(
        Func<string?, Task<IReadOnlyDictionary<string, string[]>>> describe)
    {
        var open = await describe(null);
        open.Keys.Should().BeEquivalentTo("customers", "order_items");
        open["customers"].Should().BeEquivalentTo(AllColumns);

        var curated = await describe(Curated);
        curated.Keys.Should().BeEquivalentTo("customers");
        curated["customers"].Should().BeEquivalentTo(CuratedColumns);

        await TightenAsync();

        var reloaded = await describe(null);
        reloaded.Keys.Should().BeEquivalentTo("customers");
        reloaded["customers"].Should().BeEquivalentTo(CuratedColumns);
    }

    [Fact]
    public Task OData_metadata_describes_the_callers_model() => AssertDescribesTheCallersModelAsync(async profile =>
    {
        var middleware = new ODataMiddleware(
            _ => throw new InvalidOperationException("the OData endpoint terminates the request"),
            new ODataOptions { Endpoint = Endpoint },
            new ODataAuthenticator(new ProfileStampingFactory(_host.Services, profile), null),
            Reads, NullLogger<ODataMiddleware>.Instance);
        var context = new DefaultHttpContext { User = ODataTestAuth.Principal() };
        context.Request.Method = "GET";
        context.Request.Path = "/$metadata";
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        context.Response.StatusCode.Should().Be(200);
        context.Response.Body.Position = 0;
        var document = XDocument.Load(context.Response.Body);
        return document.Descendants().Where(e => e.Name.LocalName == "EntityType").ToDictionary(
            e => e.Attribute("Name")!.Value,
            e => e.Elements().Where(p => p.Name.LocalName == "Property").Select(p => p.Attribute("Name")!.Value).ToArray());
    });

    [Fact]
    public Task Postgres_catalog_describes_the_callers_model() => AssertDescribesTheCallersModelAsync(async profile =>
    {
        async Task<SimpleQueryResult> QueryAsync(string sql)
        {
            var result = await PgWireLoopback.RunAsync(
                Reads, ODataTestAuth.Principal(), sql, Endpoint, TimeSpan.FromSeconds(20),
                new ProfileStampingFactory(_host.Services, profile));
            result.HasError.Should().BeFalse(result.ErrorMessage);
            return result;
        }

        var tables = (await QueryAsync("SELECT table_name FROM information_schema.tables")).Rows.Select(r => r[0]!).ToList();
        (await QueryAsync("SELECT relname FROM pg_catalog.pg_class")).Rows.Select(r => r[0]).Should().BeEquivalentTo(tables);
        var columns = await QueryAsync("SELECT table_name, column_name FROM information_schema.columns");
        return tables.ToDictionary(t => t, t => columns.Rows.Where(r => r[0] == t).Select(r => r[1]!).ToArray());
    });

    [Fact]
    public async Task GraphQL_introspection_describes_the_callers_model()
    {
        async Task<(IReadOnlyList<string> Roots, IReadOnlyList<string> Types, string[] Customer)> IntrospectAsync(string? profile)
        {
            using var reply = await _host.QueryAsync(
                "{ __schema { queryType { fields { name } } types { name } } __type(name: \"customers\") { fields { name } } }",
                profile);
            SchemaReloadHost.AssertNoErrors(reply);
            static string[] Names(JsonElement list)
                => list.EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToArray();
            var data = reply.RootElement.GetProperty("data");
            var schema = data.GetProperty("__schema");
            return (Names(schema.GetProperty("queryType").GetProperty("fields")), Names(schema.GetProperty("types")),
                Names(data.GetProperty("__type").GetProperty("fields")));
        }

        var open = await IntrospectAsync(null);
        open.Roots.Should().Contain("customers").And.Contain("order_items");
        open.Customer.Should().Contain(AllColumns);

        var curated = await IntrospectAsync(Curated);
        curated.Roots.Concat(curated.Types).Should().Contain("customers").And.NotContain(n => n.Contains("order_items"));
        curated.Customer.Should().Contain(CuratedColumns).And.NotContain("email");

        // Introspection is one document per model, not per role, so the tightening here is `hidden`.
        _source.Tables = new Dictionary<string, IDictionary<string, object?>>
        {
            ["main.order_items"] = new Dictionary<string, object?> { ["visibility"] = "hidden" },
        };
        await _host.ExecAsync("ALTER TABLE customers DROP COLUMN email");
        (await _host.Services.GetRequiredService<BifrostQL.Server.SchemaReload.IBifrostSchemaReloader>()
            .ReloadAsync(Endpoint)).Succeeded.Should().BeTrue();

        var reloaded = await IntrospectAsync(null);
        reloaded.Roots.Concat(reloaded.Types).Should().Contain("customers").And.NotContain(n => n.Contains("order_items"));
        reloaded.Customer.Should().Contain(CuratedColumns).And.NotContain("email");
    }

    /// <summary>The host's own identity projection plus the profile a host stamps on this caller.</summary>
    private sealed class ProfileStampingFactory(IServiceProvider services, string? profile) : IBifrostAuthContextFactory
    {
        public IDictionary<string, object?> CreateUserContext(HttpContext context)
        {
            var user = BifrostAuthContextFactory.Instance.CreateUserContext(context);
            if (profile is not null)
                user[BifrostProfile.UserContextKey] = services.GetRequiredService<BifrostProfileRegistry>().Get(profile);
            return user;
        }

        public IDictionary<string, object?> CreateUserContext(HttpContext context, IDictionary<string, object?> existing)
            => CreateUserContext(context);
    }
}
