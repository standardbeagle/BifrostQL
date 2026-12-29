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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>_between</c> / <c>_nbetween</c> take exactly two bounds. A list of three or more used to
/// run as BETWEEN the first two, silently ignoring the rest, while the error text for a short
/// list already said "exactly two". Driven through the GraphQL front door against SQLite.
///
/// Revert-proof: restoring <c>values.Length &lt; 2</c> in <c>TableFilter.BuildBetween</c> returns
/// rows for the three-value filters instead of the arity error.
/// </summary>
public sealed class BetweenFilterArityTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_between_arity_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS items");
        await Exec("CREATE TABLE items (id INTEGER PRIMARY KEY, price INTEGER NOT NULL)");
        await Exec("INSERT INTO items(id, price) VALUES (1, 5), (2, 15), (3, 25)");

        var factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData("_between")]
    [InlineData("_nbetween")]
    public async Task ThreeBounds_AreRefused_NotTruncatedToTheFirstTwo(string op)
    {
        var json = await QueryAsync($"{{ items(filter: {{ price: {{ {op}: [10, 20, 30] }} }}) {{ data {{ id }} }} }}");

        json.Should().Contain("requires exactly two values",
            "a third bound must be refused, not dropped");
        json.Should().Contain("got 3");
    }

    [Fact]
    public async Task TwoBounds_StillFilter()
    {
        // Control: the arity check must not refuse the valid shape.
        var json = await QueryAsync("{ items(filter: { price: { _between: [10, 20] } }) { data { id } } }");

        json.Should().NotContain("errors");
        json.Should().Contain("\"id\":2");
        json.Should().NotContain("\"id\":1").And.NotContain("\"id\":3");
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> QueryAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        var factory = new SqliteDbConnFactory(ConnString);

        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = Array.Empty<IMutationTransformer>(),
        });
        await using var provider = services.BuildServiceProvider();

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
        return new GraphQLSerializer().Serialize(result);
    }
}
