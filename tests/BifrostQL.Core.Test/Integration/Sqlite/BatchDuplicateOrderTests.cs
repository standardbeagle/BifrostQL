using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A batch ends as if its actions ran one by one, also when two of them name one row in different
/// spellings: "a" and "A" are one key under a collation that ignores case, but two texts. An update may
/// not be merged into a later one past an action that writes the same row under the other spelling.
/// The set-based path's half is in the SQL Server, MySQL and PostgreSQL bulk batch tests.
/// </summary>
public sealed class BatchDuplicateOrderTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_batch_duplicate_order_test;Mode=Memory;Cache=Shared";
    private static readonly string[] Rules = Array.Empty<string>();
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            """
            DROP TABLE IF EXISTS coded;
            CREATE TABLE coded (id TEXT COLLATE NOCASE NOT NULL PRIMARY KEY, x INTEGER NOT NULL, y INTEGER NOT NULL);
            INSERT INTO coded (id, x, y) VALUES ('a', 0, 0), ('b', 0, 0);
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData("""{ update: { id: "a", x: 1 } }, { update: { id: "A", x: 2 } }, { update: { id: "a", y: 3 } }""", "a|2|3;b|0|0")]
    [InlineData("""{ update: { id: "A", x: 1 } }, { update: { id: "a", x: 2 } }, { update: { id: "A", y: 3 } }""", "a|2|3;b|0|0")]
    [InlineData("""{ update: { id: "a", x: 1 } }, { update: { id: "b", x: 2 } }, { update: { id: "a", y: 3 } }""", "a|1|3;b|2|0")]
    [InlineData("""{ update: { id: "a", x: 1 } }, { delete: { id: "A", x: 1 } }, { update: { id: "a", x: 2 } }""", "b|0|0")]
    public async Task A_batch_ends_as_if_its_actions_ran_one_by_one(string actions, string expected)
    {
        var result = await ExecuteAsync($"mutation {{ coded_batch(actions: [{actions}]) }}");

        result.Errors.Should().BeNullOrEmpty();
        await using var cmd = new SqliteCommand("SELECT group_concat(id || '|' || x || '|' || y, ';') FROM (SELECT * FROM coded ORDER BY id)", _keepAlive);
        (await cmd.ExecuteScalarAsync()).Should().Be(expected);
    }

    private static async Task<ExecutionResult> ExecuteAsync(string mutation)
    {
        var model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        await using var provider = BuildProductionServices();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private static ServiceProvider BuildProductionServices()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .BindConnectionString(ConnString)
            .BindProvider("sqlite"));
        return services.BuildServiceProvider();
    }
}
