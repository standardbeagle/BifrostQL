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
/// The average of an integer column keeps its fraction on every engine, on every surface that
/// averages: <c>&lt;table&gt;Aggregate</c> grouped (Charts, the Assistant's aggregate tool) and
/// ungrouped (KPI tiles), <c>&lt;table&gt;Pivot</c> (Pivot, the Assistant's pivot tool) and the
/// per-row <c>_agg</c>. SQL Server's <c>AVG(int)</c> is an <c>int</c>, so it read 4 for
/// 34 / 7 and 6 for 13 / 2 until the dialect widened the operand (H-42). Every expected value is
/// hand-computed from the seed below; MySQL returns four places, so the tolerance is 1e-4.
/// </summary>
public sealed class AggregateIntegerAverageTests
{
    // Order 1, terracotta: 4 + 5 + 6 + 4 + 5 + 5 + 5 = 34 over 7 lines = 4.857142857...
    // Order 2, peat: 6 + 7 = 13 over 2 lines = 6.5. All nine: 47 / 9 = 5.222...
    private static readonly (int Id, int Order, string Product, int Qty)[] Seed =
    {
        (1, 1, "terracotta", 4), (2, 1, "terracotta", 5), (3, 1, "terracotta", 6), (4, 1, "terracotta", 4),
        (5, 1, "terracotta", 5), (6, 1, "terracotta", 5), (7, 1, "terracotta", 5),
        (8, 2, "peat", 6), (9, 2, "peat", 7),
    };

    private const double Terracotta = 34.0 / 7;
    private const double Peat = 13.0 / 2;
    private const double All = 47.0 / 9;
    private const double Tolerance = 1e-4;

    [SkippableFact]
    public async Task SqlServer_averages_an_integer_column_with_its_fraction()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "integer average");
        await RunScenario(new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString), "NVARCHAR(20)");
    }

    [SkippableFact]
    public async Task Postgres_averages_an_integer_column_with_its_fraction()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "integer average");
        await RunScenario(new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString), "VARCHAR(20)");
    }

    [SkippableFact]
    public async Task MySql_averages_an_integer_column_with_its_fraction()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "integer average");
        await RunScenario(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString), "VARCHAR(20)");
    }

    [Fact]
    public async Task Sqlite_averages_an_integer_column_with_its_fraction()
    {
        var connectionString = $"Data Source=bifrost_avg_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        await RunScenario(new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString), "TEXT");
    }

    private static async Task RunScenario(IDbConnFactory factory, string textType)
    {
        await Exec(factory, "CREATE TABLE orders (id INT PRIMARY KEY)");
        await Exec(factory, $"CREATE TABLE order_lines (id INT PRIMARY KEY, order_id INT NOT NULL, product {textType} NOT NULL, status {textType} NOT NULL, qty INT NOT NULL, FOREIGN KEY (order_id) REFERENCES orders (id))");
        await Exec(factory, "INSERT INTO orders (id) VALUES (1)");
        await Exec(factory, "INSERT INTO orders (id) VALUES (2)");
        foreach (var (id, order, product, qty) in Seed)
            await Exec(factory, $"INSERT INTO order_lines (id, order_id, product, status, qty) VALUES ({id}, {order}, '{product}', 'open', {qty})");
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();

        // Grouped: a chart's Average of Qty by Product, and the Assistant's aggregate tool.
        var grouped = (await Data(factory, model, "order_linesAggregate(groupBy: [product]) { product _avg { qty } }"))
            .GetProperty("order_linesAggregate").EnumerateArray()
            .ToDictionary(row => row.GetProperty("product").GetString()!, row => Number(row.GetProperty("_avg").GetProperty("qty")));
        grouped["terracotta"].Should().BeApproximately(Terracotta, Tolerance);
        grouped["peat"].Should().BeApproximately(Peat, Tolerance);

        // Ungrouped: a KPI tile's average over every row.
        var whole = (await Data(factory, model, "order_linesAggregate { _avg { qty } }")).GetProperty("order_linesAggregate").EnumerateArray().Single();
        Number(whole.GetProperty("_avg").GetProperty("qty")).Should().BeApproximately(All, Tolerance);

        // An order by the average ranks by the same exact value it returns.
        var ranked = (await Data(factory, model, "order_linesAggregate(groupBy: [product], orderBy: [{ measure: avg, column: qty, direction: asc }]) { product }"))
            .GetProperty("order_linesAggregate").EnumerateArray().Select(row => row.GetProperty("product").GetString()).ToList();
        ranked.Should().Equal("terracotta", "peat");

        // The pivot cross-tab: one cell per product.
        var pivot = (await Data(factory, model, "order_linesPivot(rowKeys: [status], pivotColumn: product, valueColumn: qty, aggregate: avg)"))
            .GetProperty("order_linesPivot");
        var cells = pivot.GetProperty("rows").EnumerateArray().Single().GetProperty("cells");
        Number(cells.GetProperty("terracotta")).Should().BeApproximately(Terracotta, Tolerance);
        Number(cells.GetProperty("peat")).Should().BeApproximately(Peat, Tolerance);

        // The per-row _agg over a to-many link.
        var perOrder = (await Data(factory, model, "orders(sort: [id_asc]) { data { id _agg(value: { order_lines: { column: qty } } operation: Avg) } }"))
            .GetProperty("orders").GetProperty("data").EnumerateArray().Select(row => Number(row.GetProperty("_agg"))).ToList();
        perOrder.Should().HaveCount(2);
        perOrder[0].Should().BeApproximately(Terracotta, Tolerance);
        perOrder[1].Should().BeApproximately(Peat, Tolerance);
    }

    /// <summary>A numeric result, whether the scalar wrote it as a JSON number or as decimal text.</summary>
    private static double Number(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? double.Parse(value.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture)
        : value.GetDouble();

    private static async Task<JsonElement> Data(IDbConnFactory factory, IDbModel model, string field)
    {
        var schema = DbSchema.FromModel(model);
        var transformers = new QueryTransformerService(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() });
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ {field} }}";
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, transformers),
            });
        });
        result.Errors.Should().BeNullOrEmpty(because: string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>()));
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return doc.RootElement.GetProperty("data").Clone();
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
