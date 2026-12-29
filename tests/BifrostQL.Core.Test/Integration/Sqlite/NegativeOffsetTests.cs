using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A negative <c>offset</c> reads as no offset on every surface and engine, like
/// <c>_table</c>'s offset does. It used to reach SQL as given: the base dialects drop a
/// non-positive OFFSET (offset 0), SQL Server rejected <c>OFFSET -3 ROWS</c> with a
/// database error, and a nested paged collection's window became
/// <c>__rn BETWEEN -2 AND 7</c>, which shrank <c>limit: 10</c> to 7 rows.
/// </summary>
public sealed class NegativeOffsetTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_negative_offset_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE blogs (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE posts (
                id INTEGER PRIMARY KEY,
                blog_id INTEGER NOT NULL,
                FOREIGN KEY (blog_id) REFERENCES blogs(id)
            )
            """);
        await Exec("INSERT INTO blogs(id, name) VALUES (1, 'a')");
        for (var i = 1; i <= 12; i++)
            await Exec($"INSERT INTO posts(id, blog_id) VALUES ({i}, 1)");

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>()));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<List<int>> NestedPostIdsAsync(string args)
    {
        var schema = DbSchema.FromModel(_model);
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $$"""{ blogs { data { id posts({{args}}) { data { id } } } } }""";
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        return doc.RootElement.GetProperty("data").GetProperty("blogs").GetProperty("data")[0]
            .GetProperty("posts").GetProperty("data").EnumerateArray()
            .Select(p => p.GetProperty("id").GetInt32()).ToList();
    }

    [Fact]
    public async Task NestedPagedCollection_NegativeOffset_ReadsTheFirstPage()
    {
        var control = await NestedPostIdsAsync("limit: 10, sort: [id_asc]");
        control.Should().Equal(Enumerable.Range(1, 10));

        var negative = await NestedPostIdsAsync("limit: 10, offset: -3, sort: [id_asc]");
        negative.Should().Equal(control);
    }

    [Fact]
    public void SqlServerRootRead_NegativeOffset_RendersOffsetZero()
    {
        var posts = _model.GetTableFromDbName("posts");
        var query = new GqlObjectQuery
        {
            DbTable = posts, TableName = posts.DbName, SchemaName = posts.TableSchema,
            GraphQlName = posts.GraphQlName, Path = "posts",
            ScalarColumns = { new GqlObjectColumn("id") },
            Limit = 10,
            Offset = -3,
        };
        var sqls = new Dictionary<string, ParameterizedSql>();
        query.AddSqlParameterized(_model, SqlServerDialect.Instance, sqls, new SqlParameterCollection());

        var sql = sqls["posts"].Sql;
        sql.Should().EndWith(" OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY");
        sql.Should().NotContain("OFFSET -3");
    }
}
