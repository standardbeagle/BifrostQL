using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The text of a refused pivot is the caller's to read: it names columns as the schema does,
/// says nothing about the server's own parameters, and says why two values clash.
/// </summary>
public sealed class PivotRefusalMessageTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_pivot_refusal_message_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, region TEXT NOT NULL, \"ship mode\" TEXT NOT NULL)");
        await Exec("INSERT INTO orders(id, region, \"ship mode\") VALUES (1, 'east', 'a'), (2, 'east', 'A')");
        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<ExecutionResult> RunAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        return await new DocumentExecuter().ExecuteAsync(options =>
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
    }

    [Fact]
    public async Task A_pivot_column_among_the_row_keys_is_named_as_the_caller_named_it()
    {
        var result = await RunAsync("{ ordersPivot(rowKeys: [region, ship_mode], pivotColumn: ship_mode, valueColumn: id) }");

        result.Errors.Should().ContainSingle().Which.Message
            .Should().Be("Pivot column 'ship_mode' must not appear in group-by columns.");
    }

    [Fact]
    public async Task Values_that_differ_only_in_case_are_refused_for_that_reason()
    {
        var result = await RunAsync("{ ordersPivot(rowKeys: [region], pivotColumn: ship_mode, valueColumn: id) }");

        result.Errors.Should().ContainSingle().Which.Message
            .Should().Contain("two output columns named").And.Contain("ignoring case").And.Contain("NULL");
    }
}
