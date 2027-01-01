using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A <c>;</c> inside a text literal of a computed column is part of the value a read returns, not
/// the end of the metadata entry.
/// </summary>
public sealed class ComputedColumnLiteralSemicolonTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_computed_literal_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("DROP TABLE IF EXISTS customers");
        await Exec("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL)");
        await Exec("INSERT INTO customers (id, name, email) VALUES (1, 'Ada Park', 'ada@example.com')");

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(new[]
        {
            ":root { raw-sql: enabled }",
            "*.customers { computed-expr: `c:String:name || '; ' || email; q:String:name || '''; ' || email`; " +
            "computed-sql: `s:String:{name} || '; ' || {email}` }",
        }));
        _model = await loader.LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ReadAsync(string field)
    {
        var schema = DbSchema.FromModel(_model);
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ customers {{ data {{ {field} }} }} }}";
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(
                    _model, schema, new QueryTransformerService(new FilterTransformersWrap
                    {
                        Transformers = Array.Empty<IFilterTransformer>(),
                    })),
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return doc.RootElement.GetProperty("data").GetProperty("customers").GetProperty("data")[0]
            .GetProperty(field).GetString();
    }

    [Theory]
    [InlineData("c", "Ada Park; ada@example.com")]
    [InlineData("q", "Ada Park'; ada@example.com")]
    [InlineData("s", "Ada Park; ada@example.com")]
    public async Task Computed_value_keeps_the_semicolon_of_its_literal(string field, string expected)
        => (await ReadAsync(field)).Should().Be(expected);
}
