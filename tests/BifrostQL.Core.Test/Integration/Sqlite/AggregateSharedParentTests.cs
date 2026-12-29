using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A per-row <c>_agg</c> whose first hop is a to-one link is keyed by the row's foreign
/// key, and several rows on the page can share it. Each such row must see the aggregate
/// over ITS parent once: employees 1 and 2 both work for company 10 (revenue 100), so each
/// one's <c>Sum(revenue)</c> is 100 and its <c>Count</c> 1. The first hop read one row per
/// page row, so a key shared by N rows entered the join N times and every one of those rows
/// read N times the value.
/// </summary>
public sealed class AggregateSharedParentTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_agg_shared_parent_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE companies (id INTEGER PRIMARY KEY, revenue INTEGER NOT NULL)");
        await Exec(
            """
            CREATE TABLE employees (
                id INTEGER PRIMARY KEY,
                company_id INTEGER NOT NULL,
                FOREIGN KEY (company_id) REFERENCES companies(id)
            )
            """);
        await Exec("INSERT INTO companies(id, revenue) VALUES (10, 100), (20, 7)");
        await Exec("INSERT INTO employees(id, company_id) VALUES (1, 10), (2, 10), (3, 20)");
        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>()));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task ToOneFirstHop_RowsSharingTheParent_EachReadItOnce()
    {
        var schema = DbSchema.FromModel(_model);
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query =
                """
                { employees(sort: [id_asc]) { data { id
                    s: _agg(value: { companies: { column: revenue } } operation: Sum)
                    c: _agg(value: { companies: { column: id } } operation: Count) } } }
                """;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });

        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        var rows = doc.RootElement.GetProperty("data").GetProperty("employees").GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => double.Parse(r.GetProperty("s").ToString())).Should().Equal(100, 100, 7);
        rows.Select(r => double.Parse(r.GetProperty("c").ToString())).Should().Equal(1, 1, 1);
    }
}
