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
/// <c>&lt;table&gt;Aggregate(groupByGrain:, orderBy:)</c> and <c>_countDistinct</c> on every
/// engine, through the real GraphQL pipeline with the tenant filter applied before grouping.
/// The seed sits on the period edges each dialect's bucket expression must get right: the
/// last minutes of a year, the first minutes of the next, the last day of a quarter, a leap
/// day, ISO week 53 of 2020 and week 1 of 2021, and a Sunday that belongs to the week of the
/// Monday before it. A second tenant's rows sit inside those periods (and on top of the
/// top-N) and must never appear.
/// </summary>
public sealed class AggregateDateGrainTests
{
    private const string Rule = "*.orders { tenant-filter: tenant_id }";

    // (id, tenant, customer, product, amount, placed_at)
    private static readonly (int Id, int Tenant, int Customer, string Product, int Amount, string At)[] Seed =
    {
        (1, 1, 1, "pen", 10, "2020-12-31 10:00:00"), // Thursday of ISO week 53 of 2020 (starts Mon 2020-12-28)
        (2, 1, 1, "pen", 10, "2021-01-03 10:00:00"), // Sunday, still ISO week 53 of 2020
        (3, 1, 2, "ink", 5, "2021-01-04 10:00:00"),  // Monday, ISO week 1 of 2021
        (4, 1, 2, "pad", 40, "2024-02-29 23:59:00"), // leap day, last minute
        (5, 1, 3, "pen", 10, "2024-12-31 23:30:00"), // last half hour of 2024
        (6, 1, 3, "cap", 1, "2025-01-01 00:10:00"),  // first minutes of 2025
        (7, 1, 1, "ink", 5, "2025-01-05 09:00:00"),  // Sunday: week of Mon 2024-12-30
        (8, 1, 2, "pad", 40, "2025-03-31 12:00:00"), // last day of Q1
        (9, 1, 3, "cap", 1, "2025-04-01 00:00:00"),  // first instant of Q2
        (10, 2, 9, "cap", 999, "2025-04-01 08:00:00"), // another tenant, inside Q2 2025
        (11, 2, 8, "cap", 999, "2023-06-01 08:00:00"), // another tenant, the only 2023 row
    };

    private static string Ddl(string dateTimeType, string textType, string moneyType) =>
        $"CREATE TABLE orders (id INT PRIMARY KEY, tenant_id INT NOT NULL, customer_id INT NOT NULL, " +
        $"product {textType} NOT NULL, amount {moneyType} NOT NULL, placed_at {dateTimeType} NOT NULL, placed_on DATE NOT NULL)";

    private static IEnumerable<string> Inserts() => Seed.Select(r =>
        $"INSERT INTO orders (id, tenant_id, customer_id, product, amount, placed_at, placed_on) VALUES " +
        $"({r.Id}, {r.Tenant}, {r.Customer}, '{r.Product}', {r.Amount}, '{r.At}', '{r.At[..10]}')");

    [SkippableFact]
    public async Task SqlServer_buckets_orders_and_counts_distinct()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "aggregate date grain");
        var factory = new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString);
        await Exec(factory, Ddl("DATETIME2", "NVARCHAR(20)", "DECIMAL(10,2)"));
        await RunScenario(factory);

        // A datetimeoffset is bucketed on its UTC instant: 01:30 at +02:00 on New Year's Day is
        // 23:30 UTC on New Year's Eve, so it lands in 2024, not 2025.
        await Exec(factory, "CREATE TABLE stamps (id INT PRIMARY KEY, at DATETIMEOFFSET NOT NULL)");
        await Exec(factory, "INSERT INTO stamps (id, at) VALUES (1, '2025-01-01T01:30:00+02:00')");
        var years = await Groups(factory, "stampsAggregate(groupByGrain: [{ column: at, grain: year }]) { at _count }", "stampsAggregate", "at", tenant: 1);
        years.Should().Equal(("2024-01-01T00:00", 1));
    }

    [SkippableFact]
    public async Task Postgres_buckets_orders_and_counts_distinct()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "aggregate date grain");
        var factory = new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString);
        await Exec(factory, Ddl("TIMESTAMP", "VARCHAR(20)", "NUMERIC(10,2)"));
        await RunScenario(factory);

        // A timestamptz is bucketed on its UTC instant whatever the session's TimeZone says.
        await Exec(factory, "CREATE TABLE stamps (id INT PRIMARY KEY, at TIMESTAMPTZ NOT NULL)");
        await Exec(factory, "INSERT INTO stamps (id, at) VALUES (1, '2025-01-01T01:30:00+02:00')");
        await Exec(factory, $"ALTER DATABASE \"{DatabaseName(db.ConnectionString)}\" SET TimeZone = 'Asia/Tokyo'");
        // A new pool, so every session starts under the database's Tokyo default (UTC+9), where
        // the instant is 08:30 on New Year's Day: a bucket taken in the session zone says 2025.
        var tokyo = new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString + ";Application Name=bifrost-grain-tz");
        await using (var probe = tokyo.GetConnection())
        {
            await probe.OpenAsync();
            await using var show = probe.CreateCommand();
            show.CommandText = "SHOW TimeZone";
            (await show.ExecuteScalarAsync()).Should().Be("Asia/Tokyo");
        }
        var years = await Groups(tokyo, "stampsAggregate(groupByGrain: [{ column: at, grain: year }]) { at _count }", "stampsAggregate", "at", tenant: 1);
        years.Should().Equal(("2024-01-01T00:00", 1));
    }

    [SkippableFact]
    public async Task MySql_buckets_orders_and_counts_distinct()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "aggregate date grain");
        var factory = new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString);
        await Exec(factory, Ddl("DATETIME", "VARCHAR(20)", "DECIMAL(10,2)"));
        await RunScenario(factory);
    }

    [Fact]
    public async Task Sqlite_buckets_orders_and_counts_distinct()
    {
        var connectionString = $"Data Source=bifrost_grain_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var factory = new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString);
        await Exec(factory, Ddl("DATETIME", "TEXT", "NUMERIC"));
        await RunScenario(factory);
    }

    private static async Task RunScenario(IDbConnFactory factory)
    {
        foreach (var insert in Inserts())
            await Exec(factory, insert);

        async Task<List<(string Key, int Count)>> ByGrain(string column, string grain) =>
            await Groups(factory, $"ordersAggregate(groupByGrain: [{{ column: {column}, grain: {grain} }}]) {{ {column} _count }}", "ordersAggregate", column, tenant: 1);

        (await ByGrain("placed_at", "year")).Should().Equal(
            ("2020-01-01T00:00", 1), ("2021-01-01T00:00", 2), ("2024-01-01T00:00", 2), ("2025-01-01T00:00", 4));
        (await ByGrain("placed_at", "quarter")).Should().Equal(
            ("2020-10-01T00:00", 1), ("2021-01-01T00:00", 2), ("2024-01-01T00:00", 1), ("2024-10-01T00:00", 1),
            ("2025-01-01T00:00", 3), ("2025-04-01T00:00", 1));
        (await ByGrain("placed_at", "month")).Should().Equal(
            ("2020-12-01T00:00", 1), ("2021-01-01T00:00", 2), ("2024-02-01T00:00", 1), ("2024-12-01T00:00", 1),
            ("2025-01-01T00:00", 2), ("2025-03-01T00:00", 1), ("2025-04-01T00:00", 1));
        (await ByGrain("placed_at", "week")).Should().Equal(
            ("2020-12-28T00:00", 2), ("2021-01-04T00:00", 1), ("2024-02-26T00:00", 1), ("2024-12-30T00:00", 3),
            ("2025-03-31T00:00", 2));
        (await ByGrain("placed_at", "day")).Should().Contain(("2024-02-29T00:00", 1)).And.Contain(("2024-12-31T00:00", 1)).And.HaveCount(9);
        (await ByGrain("placed_at", "hour")).Should().Contain(("2024-02-29T23:00", 1)).And.Contain(("2025-01-01T00:00", 1)).And.HaveCount(9);
        // A date column's bucket reads back as a date.
        (await ByGrain("placed_on", "month")).Should().Contain(("2024-02-01", 1));

        // Top-N: the highest totals first; the other tenant's 1998 of caps never leads.
        var top = await Rows(factory, "ordersAggregate(groupBy: [product], orderBy: [{ measure: sum, column: amount, direction: desc }], limit: 3) { product _sum { amount } }", tenant: 1);
        top.Select(r => r.GetProperty("product").GetString()).Should().Equal("pad", "pen", "ink");
        top.Select(r => r.GetProperty("_sum").GetProperty("amount").ToString()).Select(decimal.Parse).Should().Equal(80m, 30m, 10m);
        // The cap+1 sentinel: four products exist, so a client asking for 3 + 1 sees the fourth.
        (await Rows(factory, "ordersAggregate(groupBy: [product], orderBy: [{ measure: sum, column: amount, direction: desc }], limit: 4) { product }", tenant: 1))
            .Select(r => r.GetProperty("product").GetString()).Should().Equal("pad", "pen", "ink", "cap");
        // An orderBy measure need not be selected; ties fall back to the group key.
        (await Rows(factory, "ordersAggregate(groupBy: [product], orderBy: [{ measure: count, direction: desc }]) { product }", tenant: 1))
            .Select(r => r.GetProperty("product").GetString()).Should().Equal("pen", "cap", "ink", "pad");

        // countDistinct: three customers across nine orders, duplicates included.
        var whole = (await Rows(factory, "ordersAggregate { _count _countDistinct { customer_id product } }", tenant: 1)).Single();
        whole.GetProperty("_count").GetInt32().Should().Be(9);
        whole.GetProperty("_countDistinct").GetProperty("customer_id").GetInt32().Should().Be(3);
        whole.GetProperty("_countDistinct").GetProperty("product").GetInt32().Should().Be(4);
        // Grouped by quarter and ordered by distinct customers: Q1 2025 had three.
        var busiest = (await Rows(factory, "ordersAggregate(groupByGrain: [{ column: placed_at, grain: quarter }], orderBy: [{ measure: countDistinct, column: customer_id, direction: desc }], limit: 1) { placed_at _countDistinct { customer_id } }", tenant: 1)).Single();
        Key(busiest.GetProperty("placed_at")).Should().Be("2025-01-01T00:00");
        busiest.GetProperty("_countDistinct").GetProperty("customer_id").GetInt32().Should().Be(3);
    }

    private static async Task<List<(string Key, int Count)>> Groups(IDbConnFactory factory, string field, string root, string column, int tenant)
        => (await Rows(factory, field, tenant, root))
            .Select(r => (Key(r.GetProperty(column)), r.GetProperty("_count").GetInt32()))
            .ToList();

    /// <summary>
    /// A bucket key as <c>yyyy-MM-ddTHH:mm</c>, read from whatever ISO text its field scalar
    /// writes; a date-only key (a <c>date</c> column's string field) stays <c>yyyy-MM-dd</c>.
    /// </summary>
    private static string Key(JsonElement value)
    {
        var text = value.GetString()!;
        if (text.Length == 10)
            return text;
        var parsed = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        return parsed.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
    }

    private static async Task<List<JsonElement>> Rows(IDbConnFactory factory, string field, int tenant, string root = "ordersAggregate")
    {
        var model = await new DbModelLoader(factory, new MetadataLoader(new[] { Rule, "*.stamps { tenant-filter: id }" })).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var transformers = new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[] { new TenantFilterTransformer() },
        });
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ {field} }}";
            options.UserContext = new Dictionary<string, object?> { ["tenant_id"] = tenant };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, transformers),
            });
        });
        result.Errors.Should().BeNullOrEmpty(because: string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>()));
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return doc.RootElement.GetProperty("data").GetProperty(root).EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static string DatabaseName(string connectionString) =>
        new Npgsql.NpgsqlConnectionStringBuilder(connectionString).Database!;

    private static async Task Exec(IDbConnFactory factory, string sql)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
