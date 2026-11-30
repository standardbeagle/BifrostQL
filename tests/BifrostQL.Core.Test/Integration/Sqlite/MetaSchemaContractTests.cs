using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using GraphQL.Types;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// The <c>_dbSchema</c> introspection contract, executed through GraphQL against a real model:
/// <list type="bullet">
/// <item><c>dbJoinSchema.metadata</c> was declared non-null but never projected, so selecting it
/// failed the whole query;</item>
/// <item>the <c>AggregateOperations</c> enum offered <c>None</c>, which is not an operation;</item>
/// <item>a polymorphic link whose discriminator column the caller may not read was still listed,
/// naming that column as <c>polymorphicTypeColumn</c>;</item>
/// <item><c>display-format-preview</c>, which the edit-db client reads, refused model load as an
/// unknown key and was never returned to a non-admin caller.</item>
/// </list>
/// </summary>
public sealed class MetaSchemaContractTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=meta_schema_contract_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private const string Polymorphic =
        "main.notes { polymorphic-type-column: owner_type; polymorphic-id-column: owner_id; polymorphic-map: post=posts }";

    public async Task InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            """
            CREATE TABLE authors (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE posts (id INTEGER PRIMARY KEY, author_id INTEGER NOT NULL REFERENCES authors(id), title TEXT NOT NULL);
            CREATE TABLE notes (id INTEGER PRIMARY KEY, owner_type TEXT NOT NULL, owner_id INTEGER NOT NULL, body TEXT NULL);
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<(IDbModel Model, ISchema Schema, SqliteDbConnFactory Factory)> LoadAsync(params string[] rules)
    {
        var factory = new SqliteDbConnFactory(_connString);
        var model = await new DbModelLoader(factory, new MetadataLoader(rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        schema.Initialize();
        return (model, schema, factory);
    }

    private static async Task<JsonElement> ExecuteAsync((IDbModel Model, ISchema Schema, SqliteDbConnFactory Factory) env, string document)
    {
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = env.Schema;
            options.Query = document;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = env.Factory,
                ["model"] = env.Model,
                ["tableReaderFactory"] = new SqlExecutionManager(env.Model, env.Schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
        execution.Errors.Should().BeNullOrEmpty($"document: {document}");
        var json = new GraphQLSerializer().Serialize(execution);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").Clone();
    }

    private static JsonElement Table(JsonElement data, string graphQlName) =>
        data.GetProperty("_dbSchema").EnumerateArray().First(t => t.GetProperty("graphQlName").GetString() == graphQlName);

    [Fact]
    public async Task JoinMetadata_IsSelectable_AndEmpty()
    {
        var env = await LoadAsync();

        var data = await ExecuteAsync(env,
            "{ _dbSchema { graphQlName singleJoins { name metadata { key value } } multiJoins { name metadata { key value } } } }");

        var posts = Table(data, "posts");
        var single = posts.GetProperty("singleJoins").EnumerateArray().ToList();
        single.Should().NotBeEmpty("control: posts has a foreign key to authors");
        single.Should().OnlyContain(j => j.GetProperty("metadata").GetArrayLength() == 0);
        Table(data, "authors").GetProperty("multiJoins").EnumerateArray()
            .Should().NotBeEmpty().And.OnlyContain(j => j.GetProperty("metadata").GetArrayLength() == 0);
    }

    [Fact]
    public async Task AggregateOperationsEnum_DoesNotOfferNone()
    {
        var env = await LoadAsync();

        var values = ((EnumerationGraphType)env.Schema.AllTypes["AggregateOperations"]!).Values.Select(v => v.Name);

        values.Should().BeEquivalentTo(new[] { "Count", "Sum", "Avg", "Max", "Min" });
    }

    [Fact]
    public async Task PolymorphicLink_IsListed_WhenTheDiscriminatorIsReadable()
    {
        var env = await LoadAsync(Polymorphic);

        var data = await ExecuteAsync(env, "{ _dbSchema { graphQlName multiJoins { name polymorphicTypeColumn } } }");

        Table(data, "posts").GetProperty("multiJoins").EnumerateArray()
            .Select(j => j.GetProperty("polymorphicTypeColumn").GetString())
            .Should().Contain("owner_type", "control: the polymorphic link is published");
    }

    [Fact]
    public async Task PolymorphicLink_IsDropped_WhenTheDiscriminatorIsNotReadable()
    {
        var env = await LoadAsync(Polymorphic, "main.notes { policy-actions: read; policy-read-deny: owner_type }");

        var data = await ExecuteAsync(env, "{ _dbSchema { graphQlName multiJoins { name polymorphicTypeColumn } } }");

        Table(data, "posts").GetProperty("multiJoins").EnumerateArray()
            .Select(j => j.GetProperty("polymorphicTypeColumn").GetString())
            .Should().NotContain("owner_type");
    }

    [Fact]
    public async Task DisplayFormatPreview_Loads_AndReachesANonAdminCaller()
    {
        var env = await LoadAsync("main.posts.title { display-format: raw; display-format-preview: number; label: Title }");

        var data = await ExecuteAsync(env, "{ _dbSchema { graphQlName columns { dbName metadata { key value } } } }");

        var title = Table(data, "posts").GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("dbName").GetString() == "title");
        var keys = title.GetProperty("metadata").EnumerateArray().Select(m => m.GetProperty("key").GetString()).ToList();
        keys.Should().Contain(new[] { "display-format", "display-format-preview" });
        keys.Should().NotContain("label", "control: other pairs stay admin-only");
    }
}
