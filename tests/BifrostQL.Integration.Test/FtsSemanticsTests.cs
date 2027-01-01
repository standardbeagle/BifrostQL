using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Xunit;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What <c>_search</c> finds on the two server engines whose full-text index leaves words out:
/// a stopword beside another term is ignored instead of emptying the result, a search of
/// stopwords alone still finds nothing, and a phrase lies within one column.
/// </summary>
public sealed class FtsSemanticsTests
{
    [Theory]
    [InlineData("the fox", new[] { 1, 2 })]
    [InlineData("fox THE", new[] { 1, 2 })]
    [InlineData("quick the dog", new[] { 1 })]
    [InlineData("\"of the\" fox", new[] { 1, 2 })]
    [InlineData("the zebra", new int[0])]
    [InlineData("the", new int[0])]
    [InlineData("the of", new int[0])]
    public async Task Postgres_ignores_a_stopword_beside_another_term(string search, int[] expected) =>
        (await SearchPostgresAsync(search)).Should().Equal(expected);

    [Theory]
    [InlineData("the fox", new[] { 1, 2 })]
    [InlineData("fox THE", new[] { 1, 2 })]
    [InlineData("quick the dog", new[] { 1 })]
    [InlineData("\"of the\" fox", new[] { 1, 2 })]
    [InlineData("the zebra", new int[0])]
    [InlineData("the", new int[0])]
    [InlineData("the of", new int[0])]
    public async Task MySql_ignores_a_stopword_beside_another_term(string search, int[] expected) =>
        (await SearchMySqlAsync(search)).Should().Equal(expected);

    [Theory]
    [InlineData("\"fox lazy\"", new int[0])] // row 2 ends its title with 'fox' and starts its body with 'lazy'
    [InlineData("\"lazy dog\"", new[] { 1 })]
    [InlineData("quick \"lazy bones\"", new[] { 2 })]
    [InlineData("\"brown fox\" \"lazy dog\"", new[] { 1 })]
    public async Task Postgres_matches_a_phrase_within_one_column(string search, int[] expected) =>
        (await SearchPostgresAsync(search)).Should().Equal(expected);

    [Theory]
    [InlineData("\"fox lazy\"", new int[0])]
    [InlineData("\"lazy dog\"", new[] { 1 })]
    [InlineData("quick \"lazy bones\"", new[] { 2 })]
    [InlineData("\"brown fox\" \"lazy dog\"", new[] { 1 })]
    public async Task MySql_matches_a_phrase_within_one_column(string search, int[] expected) =>
        (await SearchMySqlAsync(search)).Should().Equal(expected);

    private static async Task<int[]> SearchPostgresAsync(string search)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "fts semantics");
        return await SearchAsync(new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString),
            "CREATE TABLE articles (id INT PRIMARY KEY, title TEXT, body TEXT)",
            "*.articles { search: title,body; search-language: english }", search);
    }

    private static async Task<int[]> SearchMySqlAsync(string search)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "fts semantics");
        return await SearchAsync(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString),
            "CREATE TABLE articles (id INT PRIMARY KEY, title TEXT, body TEXT, FULLTEXT INDEX articles_fts (title, body))",
            "*.articles { search: title,body }", search);
    }

    private static async Task<int[]> SearchAsync(IDbConnFactory factory, string createTable, string metadata, string search)
    {
        await using (var conn = factory.GetConnection())
        {
            await conn.OpenAsync();
            foreach (var sql in new[]
            {
                createTable,
                "INSERT INTO articles (id, title, body) VALUES (1, 'Quick brown fox', 'The lazy dog sleeps'), "
                + "(2, 'quick fox', 'lazy bones'), (3, 'dog', 'nothing'), (4, 'The end', 'of the road')",
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var model = await new DbModelLoader(factory, new MetadataLoader(new[] { metadata })).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "query($q: String) { articles(filter: { _search: $q }, sort: [id_asc]) { data { id } } }";
            options.Variables = new Inputs(new Dictionary<string, object?> { ["q"] = search });
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
        result.Errors.Should().BeNullOrEmpty();

        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return doc.RootElement.GetProperty("data").GetProperty("articles").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).ToArray();
    }
}
