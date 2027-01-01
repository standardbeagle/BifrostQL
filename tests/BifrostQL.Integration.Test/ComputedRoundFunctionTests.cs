using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>ROUND</c> with one argument and with two, on each live engine, over a binary float column and a
/// decimal one: PostgreSQL has no <c>round(double precision, integer)</c>, and SQL Server has no
/// one-argument <c>ROUND</c>.
/// </summary>
public sealed class ComputedRoundFunctionTests
{
    private const string Computed = "whole:Float:ROUND(price);tenths:Float:ROUND(amount, 1);" +
        "fine:Float:ROUND(price, 1);nested:Float:ROUND(COALESCE(ABS(price), 0), 1)";

    [Fact]
    public async Task SqlServer()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "round function");
        await AssertRounded(new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString), "FLOAT");
    }

    [Fact]
    public async Task Postgres()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "round function");
        await AssertRounded(new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString), "DOUBLE PRECISION");
    }

    [Fact]
    public async Task MySql()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "round function");
        await AssertRounded(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString), "DOUBLE");
    }

    [Fact]
    public async Task Sqlite()
    {
        var connectionString = $"Data Source=bifrost_round_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        await AssertRounded(new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString), "REAL");
    }

    private static async Task AssertRounded(IDbConnFactory factory, string floatType)
    {
        await Exec(factory, $"CREATE TABLE products (id INT PRIMARY KEY, price {floatType}, amount DECIMAL(10,3))");
        await Exec(factory, "INSERT INTO products (id, price, amount) VALUES (1, 2.64, 7.26)");
        var model = await new DbModelLoader(factory,
            new MetadataLoader(new[] { $"*.products {{ computed-expr: `{Computed}` }}" })).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var transformers = new QueryTransformerService(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() });

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ products { data { whole tenths fine nested } } }";
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, transformers),
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var row = doc.RootElement.GetProperty("data").GetProperty("products").GetProperty("data")[0];
        row.GetProperty("whole").GetDouble().ToString(CultureInfo.InvariantCulture).Should().Be("3");
        row.GetProperty("tenths").GetDouble().ToString(CultureInfo.InvariantCulture).Should().Be("7.3");
        row.GetProperty("fine").GetDouble().ToString(CultureInfo.InvariantCulture).Should().Be("2.6");
        row.GetProperty("nested").GetDouble().ToString(CultureInfo.InvariantCulture).Should().Be("2.6");
    }

    private static async Task Exec(IDbConnFactory factory, string sql)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
