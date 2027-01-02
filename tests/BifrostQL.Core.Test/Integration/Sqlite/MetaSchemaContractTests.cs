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
/// unknown key and was never returned to a non-admin caller;</item>
/// <item>a column's display <c>label</c> reached only admin callers, so generated lists, forms and
/// export headers showed everyone else the raw column name. A table's <c>label</c> (which names the
/// label column, possibly one the caller cannot read) stays admin-only.</item>
/// </list>
/// </summary>
public sealed class MetaSchemaContractTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=meta_schema_contract_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private const string Polymorphic =
        "main.notes { polymorphic-type-column: owner_type; polymorphic-id-column: owner_id; polymorphic-map: post=posts }";

    public async ValueTask InitializeAsync()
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

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<(IDbModel Model, ISchema Schema, SqliteDbConnFactory Factory)> LoadAsync(params string[] rules)
    {
        var factory = new SqliteDbConnFactory(_connString);
        var model = await new DbModelLoader(factory, new MetadataLoader(rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        schema.Initialize();
        return (model, schema, factory);
    }

    private static async Task<JsonElement> ExecuteAsync((IDbModel Model, ISchema Schema, SqliteDbConnFactory Factory) env, string document, params string[] roles)
    {
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = env.Schema;
            options.Query = document;
            if (roles.Length > 0)
                options.UserContext = new Dictionary<string, object?> { ["user_id"] = "user-1", ["roles"] = roles };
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

    // UI review R1-22: the delete confirm needs each link's ON DELETE rule, and an SDL field the
    // projection omits fails the whole query, so both join lists carry it.
    [Fact]
    public async Task Joins_CarryTheForeignKeysDeleteRule_AndALinkWithNoKeyHasNone()
    {
        var env = await LoadAsync(Polymorphic);

        var data = await ExecuteAsync(env,
            "{ _dbSchema { graphQlName singleJoins { fieldName onDelete } multiJoins { fieldName onDelete } } }");

        Table(data, "authors").GetProperty("multiJoins").EnumerateArray()
            .Single(j => j.GetProperty("fieldName").GetString() == "posts")
            .GetProperty("onDelete").GetString().Should().Be("NO ACTION");
        Table(data, "posts").GetProperty("singleJoins").EnumerateArray()
            .Single(j => j.GetProperty("fieldName").GetString() == "authors")
            .GetProperty("onDelete").GetString().Should().Be("NO ACTION");
        // Control: the polymorphic link is not a database key, so it reports no rule.
        Table(data, "posts").GetProperty("multiJoins").EnumerateArray()
            .Should().NotBeEmpty().And.OnlyContain(j => j.GetProperty("onDelete").ValueKind == JsonValueKind.Null);
    }

    [Theory]
    [InlineData("CASCADE", "CASCADE")]
    [InlineData("SET_NULL", "SET NULL")]
    [InlineData("set default", "SET DEFAULT")]
    [InlineData("r", "RESTRICT")]
    [InlineData("NO_ACTION", "NO ACTION")]
    [InlineData("a", "NO ACTION")]
    [InlineData("c", "CASCADE")]
    [InlineData("n", "SET NULL")]
    [InlineData("d", "SET DEFAULT")]
    [InlineData("SOMETHING", null)]
    [InlineData(null, null)]
    public void ForeignKeyDeleteRule_HasOneSpelling(string? raw, string? rule)
        => ForeignKeyDeleteRule.Normalize(raw).Should().Be(rule);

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
        var env = await LoadAsync("main.posts.title { display-format: raw; display-format-preview: number; label: Title; readonly: true }");

        var data = await ExecuteAsync(env, "{ _dbSchema { graphQlName columns { dbName metadata { key value } } } }");

        var title = Table(data, "posts").GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("dbName").GetString() == "title");
        var keys = title.GetProperty("metadata").EnumerateArray().Select(m => m.GetProperty("key").GetString()).ToList();
        keys.Should().Contain(new[] { "display-format", "display-format-preview" });
        keys.Should().NotContain("readonly", "control: other pairs stay admin-only");
    }

    private static List<(string? Key, string? Value)> Pairs(JsonElement owner) =>
        owner.GetProperty("metadata").EnumerateArray()
            .Select(m => (m.GetProperty("key").GetString(), m.GetProperty("value").GetString()))
            .ToList();

    private static JsonElement Column(JsonElement table, string dbName) =>
        table.GetProperty("columns").EnumerateArray().First(c => c.GetProperty("dbName").GetString() == dbName);

    private static readonly string[] LabelRules =
    {
        ":root { policy-admin-role: admin }",
        "main.posts { label: author_id }",
        "main.posts.title { label: Headline; readonly: true }",
        "main.posts.author_id { visibility: hidden }",
    };

    private const string LabelDocument =
        "{ _dbSchema { graphQlName labelColumn metadata { key value } columns { dbName metadata { key value } } } }";

    [Fact]
    public async Task ColumnLabel_ReachesANonAdminCaller_WithItsValue()
    {
        var env = await LoadAsync(LabelRules);

        var data = await ExecuteAsync(env, LabelDocument, "member");

        var pairs = Pairs(Column(Table(data, "posts"), "title"));
        pairs.Should().ContainSingle(p => p.Key == "label").Which.Value.Should().Be("Headline");
        pairs.Select(p => p.Key).Should().NotContain("readonly", "control: other column pairs stay admin-only");
    }

    [Fact]
    public async Task TableLabel_StaysAdminOnly_BecauseItCanNameAColumnTheCallerCannotSee()
    {
        var env = await LoadAsync(LabelRules);

        var member = Table(await ExecuteAsync(env, LabelDocument, "member"), "posts");
        Pairs(member).Select(p => p.Key).Should().NotContain("label",
            "the table label names author_id, a hidden column");
        member.GetProperty("labelColumn").GetString().Should().NotBe("author_id",
            "the resolved label column falls back when the configured one is hidden");

        var admin = Table(await ExecuteAsync(env, LabelDocument, "admin"), "posts");
        Pairs(admin).Should().Contain(("label", "author_id"), "control: the admin caller sees the table label pair");
    }

    [Theory]
    [InlineData("", "member", true)]
    [InlineData("main.posts.author_id { visibility: hidden }", "member", false)]
    [InlineData("main.posts { policy-actions: read; policy-read-deny: author_id }", "member", false)]
    [InlineData("main.posts { policy-actions: read; policy-read-deny: author_id; deny-mode: null }", "member", false)]
    [InlineData("main.posts.author_id { visibility: hidden }", "admin", true)]
    public async Task ConcurrencyToken_IsNamedToACallerWhoReadsTheColumn(string rule, string role, bool named)
    {
        var env = await LoadAsync(new[] { ":root { policy-admin-role: admin }", "main.posts { concurrency-token: author_id }", rule }
            .Where(r => r.Length > 0).ToArray());

        var pairs = Pairs(Table(await ExecuteAsync(env, LabelDocument, role), "posts"));

        if (named) pairs.Should().Contain(("concurrency-token", "author_id"));
        else pairs.Select(p => p.Key).Should().NotContain("concurrency-token");
    }

    [Fact]
    public async Task TableTitle_ReachesANonAdminCaller_WithItsValue()
    {
        var env = await LoadAsync(":root { policy-admin-role: admin }", "main.posts { title: Articles; label: title }");

        var member = Table(await ExecuteAsync(env, LabelDocument, "member"), "posts");

        Pairs(member).Should().Contain(("title", "Articles"));
        Pairs(member).Select(p => p.Key).Should().NotContain("label", "control: other table pairs stay admin-only");
    }
}
