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
/// H-43's server half: a pivot that sums or averages a text column is refused with a message
/// that names the column and says why. SQL Server and PostgreSQL refused it with driver text
/// the client saw only as a generic failure; SQLite summed the text to 0 and showed a matrix
/// of zeros. Count, min and max of text stay allowed (the controls).
/// </summary>
public sealed class PivotNonNumericValueTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_pivot_non_numeric_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE orders (id INTEGER PRIMARY KEY, region TEXT NOT NULL, status TEXT NOT NULL, note TEXT NOT NULL, amount REAL NOT NULL)");
        await Exec("INSERT INTO orders(id, region, status, note, amount) VALUES (1, 'east', 'open', 'a', 10), (2, 'east', 'closed', 'b', 5), (3, 'west', 'open', 'c', 7)");
        _model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<ExecutionResult> RunAsync(string aggregate, string valueColumn)
    {
        var schema = DbSchema.FromModel(_model);
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ ordersPivot(rowKeys: [region], pivotColumn: status, valueColumn: {valueColumn}, aggregate: {aggregate}) }}";
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }

    [Theory]
    [InlineData("sum", "summed")]
    [InlineData("avg", "averaged")]
    public async Task Sum_or_average_of_text_is_refused_by_name(string aggregate, string verb)
    {
        var result = await RunAsync(aggregate, "note");

        result.Errors.Should().ContainSingle().Which.Message
            .Should().Be($"Pivot value 'note' is not a number, so it cannot be {verb}. Choose a numeric value column, or count, min or max it.");
    }

    [Theory]
    [InlineData("count", "note")]
    [InlineData("min", "note")]
    [InlineData("max", "note")]
    [InlineData("sum", "amount")]
    [InlineData("avg", "amount")]
    public async Task Other_pivots_still_run(string aggregate, string valueColumn)
    {
        var result = await RunAsync(aggregate, valueColumn);

        result.Errors.Should().BeNullOrEmpty();
    }
}
