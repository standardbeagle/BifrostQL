using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Eav;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// End-to-end proof that the dead <c>_meta</c> stub on EAV-parent tables now
/// resolves through the provider-computed-column pipeline (the same mechanism as
/// <see cref="StateMachineTransitionsProvider"/>). The <see cref="EavMetaProvider"/>
/// reads each parent row's primary key, queries the linked meta table for that
/// row's attribute rows, and returns them as a raw JSON object string — which the
/// registered <c>JSON</c> scalar serializes into a real nested object in the response.
///
/// Covers:
///  - An EAV parent row with attributes returns <c>_meta</c> as a JSON object of
///    that row's key/value pairs.
///  - An EAV parent row with no attribute rows returns <c>_meta</c> as an empty object.
///  - A non-EAV table is unaffected (no <c>_meta</c> field on the type).
/// </summary>
public sealed class EavMetaProviderTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_eav_meta_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS postmeta");
        await Exec("DROP TABLE IF EXISTS posts");
        await Exec("DROP TABLE IF EXISTS widgets");

        await Exec(
            """
            CREATE TABLE posts (
                id INTEGER PRIMARY KEY,
                title TEXT NOT NULL
            )
            """);
        await Exec(
            """
            CREATE TABLE postmeta (
                id INTEGER PRIMARY KEY,
                post_id INTEGER NOT NULL,
                meta_key TEXT NOT NULL,
                meta_value TEXT,
                FOREIGN KEY (post_id) REFERENCES posts(id)
            )
            """);
        // A plain non-EAV table to prove it stays unaffected.
        await Exec(
            """
            CREATE TABLE widgets (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            )
            """);

        await Exec("INSERT INTO posts(id, title) VALUES (1, 'first'), (2, 'second')");
        // Post 1 has two attributes; post 2 has none.
        await Exec(
            """
            INSERT INTO postmeta(id, post_id, meta_key, meta_value) VALUES
                (1, 1, 'color', 'red'),
                (2, 1, 'size', 'L')
            """);
        await Exec("INSERT INTO widgets(id, name) VALUES (1, 'gadget')");
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private static readonly string[] EavRules =
    {
        "*.postmeta { eav-parent: posts; eav-fk: post_id; eav-key: meta_key; eav-value: meta_value }",
    };

    private async Task<IDbModel> LoadModelAsync(params string[] rules)
    {
        var factory = new SqliteDbConnFactory(ConnString);
        var loader = new DbModelLoader(factory, new MetadataLoader(rules));
        return await loader.LoadAsync();
    }

    [Fact]
    public async Task EavParentRow_WithAttributes_ReturnsMetaAsJsonObject()
    {
        var model = await LoadModelAsync(EavRules);

        var result = await ExecuteQueryAsync(model, "{ posts(filter: { id: { _eq: 1 } }) { data { id _meta } } }");

        result.Errors.Should().BeNullOrEmpty();
        var meta = ExtractMeta(result, postIndex: 0);

        // _meta is the JSON scalar — a real nested object in the response, not a string.
        meta.ValueKind.Should().Be(JsonValueKind.Object);
        meta.GetProperty("color").GetString().Should().Be("red");
        meta.GetProperty("size").GetString().Should().Be("L");
    }

    [Fact]
    public async Task EavParentRow_WithNoAttributes_ReturnsEmptyJsonObject()
    {
        var model = await LoadModelAsync(EavRules);

        var result = await ExecuteQueryAsync(model, "{ posts(filter: { id: { _eq: 2 } }) { data { id _meta } } }");

        result.Errors.Should().BeNullOrEmpty();
        var meta = ExtractMeta(result, postIndex: 0);
        meta.ValueKind.Should().Be(JsonValueKind.Object);
        meta.EnumerateObject().Should().BeEmpty("a row with no attribute rows yields an empty JSON object");
    }

    [Fact]
    public async Task APage_OfParents_ReadsTheirAttributesInOneMetaQuery()
    {
        var model = await LoadModelAsync(EavRules);
        var log = new List<string>();

        var result = await ExecuteQueryAsync(model, "{ posts(sort: [id_asc]) { data { id _meta } } }", log);

        result.Errors.Should().BeNullOrEmpty();
        var first = ExtractMeta(result, postIndex: 0);
        first.GetProperty("color").GetString().Should().Be("red");
        first.GetProperty("size").GetString().Should().Be("L");
        ExtractMeta(result, postIndex: 1).EnumerateObject().Should().BeEmpty("post 2's attributes are not post 1's");
        log.Count(sql => sql.Contains("postmeta", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1, "the page's parents share one meta-table read, not one per row");
    }

    [Fact]
    public async Task NonEavTable_DoesNotExposeMetaField()
    {
        var model = await LoadModelAsync(EavRules);
        var schema = DbSchema.FromModel(model);

        // The _meta field is synthesized only for EAV parents; widgets has none.
        var widgetsType = schema.AllTypes["widgets"] as GraphQL.Types.IComplexGraphType;
        widgetsType.Should().NotBeNull();
        widgetsType!.Fields.Any(f => f.Name == "_meta").Should().BeFalse();

        // And posts (the EAV parent) does expose it.
        var postsType = schema.AllTypes["posts"] as GraphQL.Types.IComplexGraphType;
        postsType.Should().NotBeNull();
        postsType!.Fields.Any(f => f.Name == "_meta").Should().BeTrue();
    }

    private static JsonElement ExtractMeta(ExecutionResult result, int postIndex)
    {
        var json = new GraphQLSerializer().Serialize(result);
        // Clone so the element survives the JsonDocument being disposed.
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("data")
            .GetProperty("posts")
            .GetProperty("data")
            .EnumerateArray()
            .ElementAt(postIndex)
            .GetProperty("_meta")
            .Clone();
    }

    private async Task<ExecutionResult> ExecuteQueryAsync(IDbModel model, string query, List<string>? sqlLog = null)
    {
        var schema = DbSchema.FromModel(model);
        IDbConnFactory factory = sqlLog is null
            ? new SqliteDbConnFactory(ConnString)
            : new SqlLoggingConnFactory(new SqliteDbConnFactory(ConnString), sqlLog);

        var services = new ServiceCollection();
        services.AddSingleton<IComputedColumnProvider, EavMetaProvider>();
        services.AddSingleton<IComputedColumnProviders>(sp =>
            new ComputedColumnProviders(sp.GetServices<IComputedColumnProvider>()));
        await using var provider = services.BuildServiceProvider();

        var executor = new DocumentExecuter();
        return await executor.ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }
}
