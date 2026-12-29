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
/// A group key named twice (<c>groupBy: [region, region]</c>, <c>rowKeys: [region, region]</c>)
/// groups once, as a sort token named twice orders once: the repeat is dropped. It used to
/// project the column twice under one result-set name, so reading the result set failed
/// on every engine (and SQL Server also refused the repeated ORDER BY column).
/// </summary>
public sealed class DuplicateGroupKeyTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_duplicate_group_key_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, region TEXT NOT NULL, status TEXT NOT NULL, amount REAL NOT NULL)");
        await Exec("INSERT INTO orders(id, region, status, amount) VALUES (1, 'east', 'open', 10), (2, 'east', 'closed', 5), (3, 'west', 'open', 7)");
        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>()));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<string> RunAsync(string query, string field)
    {
        var schema = DbSchema.FromModel(_model);
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        return doc.RootElement.GetProperty("data").GetProperty(field).GetRawText();
    }

    [Fact]
    public async Task Aggregate_RepeatedGroupKey_GroupsOnce()
    {
        var control = await RunAsync("{ ordersAggregate(groupBy: [region]) { region _count } }", "ordersAggregate");
        control.Should().Contain("east");

        var repeated = await RunAsync("{ ordersAggregate(groupBy: [region, region]) { region _count } }", "ordersAggregate");
        repeated.Should().Be(control);
    }

    [Fact]
    public async Task Pivot_RepeatedRowKey_GroupsOnce()
    {
        var control = await RunAsync(
            "{ ordersPivot(rowKeys: [region], pivotColumn: status, valueColumn: amount, aggregate: sum) }", "ordersPivot");
        control.Should().Contain("east");

        var repeated = await RunAsync(
            "{ ordersPivot(rowKeys: [region, region], pivotColumn: status, valueColumn: amount, aggregate: sum) }", "ordersPivot");
        repeated.Should().Be(control);
    }
}
