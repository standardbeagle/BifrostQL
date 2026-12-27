using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// A caller picks a profile by header or query parameter. A profile whose overlay relaxes a base
/// rule (here: un-hides a base-hidden column) must not give that caller the wider schema unless the
/// operator set <see cref="BifrostProfile.AllowWidening"/>: the request is refused, through the real
/// <see cref="BifrostHttpMiddleware"/>, on both selection channels.
/// </summary>
public sealed class WideningProfileSelectionTests : IAsyncLifetime
{
    private const string GraphQlPath = "/graphql";
    private static readonly string[] BaseRules = { "*.companies.secret { visibility: hidden }" };
    private static readonly string[] Unhide = { "*.companies.secret { visibility: visible }" };

    private string _connectionString = null!;
    private SqliteConnection _keepAlive = null!;
    private SqliteDbConnFactory _connFactory = null!;
    private ProfileModelCache _profileCache = null!;
    private BifrostProfileRegistry _registry = null!;

    public async ValueTask InitializeAsync()
    {
        _connectionString = $"Data Source=bifrost_widening_profile_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        _connFactory = new SqliteDbConnFactory(_connectionString);
        await using (var ddl = new SqliteCommand(
            "CREATE TABLE companies (id INTEGER PRIMARY KEY, name TEXT NOT NULL, secret TEXT NULL);" +
            "INSERT INTO companies VALUES (1, 'Acme', 'launch-codes');", _keepAlive))
            await ddl.ExecuteNonQueryAsync();

        _registry = new BifrostProfileRegistry();
        _registry.Add(new BifrostProfile { Name = "wide", Modules = Array.Empty<string>(), Metadata = Unhide });
        _registry.Add(new BifrostProfile
        {
            Name = "opted", Modules = Array.Empty<string>(), Metadata = Unhide, AllowWidening = true,
        });

        var loader = new DbModelLoader(_connFactory, new MetadataLoader(BaseRules));
        var read = await loader.ReadAsync();
        _profileCache = new ProfileModelCache(loader, read, BaseRules, additionalMetadata: null, registry: _registry);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private ServiceProvider Services()
    {
        var filters = new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() };
        var pathCache = new PathCache<Inputs>();
        var (model, schema) = _profileCache.GetFor(null);
        pathCache.AddLoader(GraphQlPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            { "connFactory", _connFactory },
            { "model", model },
            { "dbSchema", schema },
            { "profileModelCache", _profileCache },
        })));
        var services = new ServiceCollection();
        services.AddSingleton<IFilterTransformers>(filters);
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });
        services.AddSingleton<IQueryTransformerService>(new QueryTransformerService(filters));
        services.AddSingleton(pathCache);
        services.AddSingleton(_registry);
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        return services.BuildServiceProvider();
    }

    private async Task<string> PostAsync(string query, string? profile, bool viaHeader)
    {
        var middleware = new BifrostHttpMiddleware(
            next: _ => Task.CompletedTask,
            serializer: new GraphQLSerializer(),
            documentExecutor: new DocumentExecuter(),
            logger: NullLogger<BifrostHttpMiddleware>.Instance);

        await using var provider = Services();
        var context = new DefaultHttpContext { RequestServices = provider };
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        context.Request.Method = HttpMethods.Post;
        context.Request.PathBase = GraphQlPath;
        context.Request.Path = PathString.Empty;
        if (profile != null)
        {
            if (viaHeader)
                context.Request.Headers["X-BifrostQL-Profile"] = profile;
            else
                context.Request.QueryString = new QueryString($"?profile={profile}");
        }
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { query })));
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    private const string Introspection = "query { __type(name: \"companies\") { fields { name } } }";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_choosing_a_widening_profile_is_refused(bool viaHeader)
    {
        var body = await PostAsync(Introspection, "wide", viaHeader);

        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("The requested profile failed to load.");
        body.Should().NotContain("\"secret\"", "the caller never sees the column the base hides");
    }

    [Fact]
    public async Task The_same_overlay_with_allowWidening_serves_the_wider_schema()
    {
        // Control: the operator's explicit opt-in publishes the column, so the refusal above is
        // the guard's, not a broken overlay's.
        var body = await PostAsync(Introspection, "opted", viaHeader: true);

        body.Should().Contain("\"secret\"").And.NotContain("errors");
    }

    [Fact]
    public async Task The_base_schema_still_hides_the_column()
    {
        var body = await PostAsync(Introspection, profile: null, viaHeader: false);

        body.Should().Contain("\"name\"").And.NotContain("\"secret\"");
    }
}
