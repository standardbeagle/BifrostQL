using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The filtered set-update renders its <c>where</c> outside the read path, where no
/// relationship sub-query is scoped, so it refuses a relationship filter in either form:
/// the AND join, and the OR-composable <c>fk IN (…)</c> predicate an <c>or</c> renders.
/// Both refusals leave every row untouched.
/// </summary>
public sealed class FilteredUpdateRelationshipRefusalTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_filtered_update_relationship_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("DROP TABLE IF EXISTS orders");
        await Exec("DROP TABLE IF EXISTS customers");
        await Exec("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("""
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL REFERENCES customers(id),
                status TEXT NOT NULL
            )
            """);
        await Exec("INSERT INTO customers(id, name) VALUES (0, 'Acme'), (1, 'Zeta')");
        await Exec("INSERT INTO orders(id, customer_id, status) VALUES (0, 0, 'new'), (1, 1, 'new'), (2, 1, 'old')");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string where)
    {
        await using var cmd = new SqliteCommand($"SELECT COUNT(*) FROM orders WHERE {where}", _keepAlive);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<ExecutionResult> UpdateWhereAsync(string where)
    {
        var model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
        model.GetTableFromDbName("orders").Metadata[MetadataKeys.FilteredUpdate.Enabled] = FilteredUpdateConfig.EnabledValue;
        model.GetTableFromDbName("orders").SingleLinks.Should().NotBeEmpty("fixture: orders links to customers");
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });
        services.AddSingleton<IFilterTransformers>(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() });
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"mutation {{ orders(updateWhere: {{ set: {{ status: \"paid\" }}, where: {where} }}) }}";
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

    private static string Messages(ExecutionResult result)
        => string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>());

    [Fact]
    public async Task UpdateWhere_OrOverARelationship_IsRefused_NoRowChanges()
    {
        var result = await UpdateWhereAsync(
            "{ or: [ { status: { _eq: \"old\" } }, { customers: { name: { _eq: \"Acme\" } } } ] }");

        Messages(result).Should().Contain("Filtered update does not support relationship filters in 'where'.");
        (await CountAsync("status = 'paid'")).Should().Be(0);
    }

    [Fact]
    public async Task UpdateWhere_AndOverARelationship_IsRefused_NoRowChanges()
    {
        var result = await UpdateWhereAsync("{ customers: { name: { _eq: \"Acme\" } } }");

        Messages(result).Should().Contain("Filtered update does not support relationship filters in 'where'.");
        (await CountAsync("status = 'paid'")).Should().Be(0);
    }

    [Fact]
    public async Task UpdateWhere_OwnColumn_Updates()
    {
        // Control: the fixture's filtered update runs at all.
        var result = await UpdateWhereAsync("{ status: { _eq: \"old\" } }");

        result.Errors.Should().BeNullOrEmpty(Messages(result));
        (await CountAsync("status = 'paid'")).Should().Be(1);
    }
}
