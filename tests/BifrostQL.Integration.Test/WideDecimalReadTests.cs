using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An exact number wider than .NET <see cref="decimal"/> (28–29 significant digits) made every
/// read of its row fail: the providers convert the cell to a decimal inside <c>GetValue</c> and
/// throw (PostgreSQL <c>numeric</c>, SQL Server <c>decimal(38,0)</c> holding 10^37, MySQL
/// <c>decimal(65,0)</c>). Both <c>_rawQuery</c> and a table field read through that call, so the
/// whole result was lost. The shared cell reader now reads such a value exactly, as its text, and
/// the <c>Decimal</c> scalar writes that text. Each fact pairs the wide row with a narrow control
/// row, which still reads as a decimal.
/// </summary>
public sealed class WideDecimalReadTests
{
    public static TheoryData<TestEngine> Engines => new() { TestEngine.Postgres, TestEngine.SqlServer, TestEngine.MySql };

    private sealed record Fixture(string Ddl, string Insert, string Amount, string Whole);

    private static Fixture For(TestEngine engine) => engine switch
    {
        TestEngine.Postgres => new(
            "CREATE TABLE ledger (id INT PRIMARY KEY, amount NUMERIC(40,2) NULL, whole NUMERIC NULL)",
            "INSERT INTO ledger VALUES (1, 12345678901234567890123456789012.34, 1234567890123456789012345678901234.5), (2, 12.50, 7)",
            "12345678901234567890123456789012.34",
            "1234567890123456789012345678901234.5"),
        TestEngine.SqlServer => new(
            "CREATE TABLE ledger (id INT PRIMARY KEY, amount DECIMAL(38,2) NULL, whole DECIMAL(38,0) NULL)",
            "INSERT INTO ledger VALUES (1, 123456789012345678901234567890123456.78, 10000000000000000000000000000000000000), (2, 12.50, 7)",
            "123456789012345678901234567890123456.78",
            "10000000000000000000000000000000000000"),
        _ => new(
            "CREATE TABLE ledger (id INT PRIMARY KEY, amount DECIMAL(65,2) NULL, whole DECIMAL(65,0) NULL)",
            "INSERT INTO ledger VALUES (1, 123456789012345678901234567890123456789012345678901234567890123.45, " +
            "12345678901234567890123456789012345678901234567890123456789012345), (2, 12.50, 7)",
            "123456789012345678901234567890123456789012345678901234567890123.45",
            "12345678901234567890123456789012345678901234567890123456789012345"),
    };

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task RawQuery_returns_a_wide_decimal_exactly(TestEngine engine)
    {
        await using var db = await CreateAsync(engine);
        var fixture = For(engine);

        var model = new DbModel { Tables = Array.Empty<IDbTable>() };
        var resolver = new RawSqlQueryResolver(model);
        var context = new RawSqlFieldContext(ConnFactory(engine, db.ConnectionString), model, "SELECT id, amount, whole FROM ledger ORDER BY id");
        context.UserContext["user"] = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, RawSqlQueryResolver.DefaultRequiredRole) }, "test"));

        var rows = (List<Dictionary<string, object?>>)(await resolver.ResolveAsync(context))!;

        rows.Should().HaveCount(2);
        rows[0]["amount"].Should().Be(fixture.Amount);
        rows[0]["whole"].Should().Be(fixture.Whole);
        // Control: a value a decimal holds still reads as one.
        rows[1]["amount"].Should().Be(12.50m);
        Convert.ToDecimal(rows[1]["whole"]).Should().Be(7m);
    }

    [SkippableFact]
    public async Task RawQuery_reads_postgres_numeric_nan_infinity_and_tiny_fractions()
    {
        // No decimal holds these either: Npgsql threw "Numeric NaN not supported by System.Decimal".
        await using var db = await CreateAsync(TestEngine.Postgres);
        var model = new DbModel { Tables = Array.Empty<IDbTable>() };
        var context = new RawSqlFieldContext(ConnFactory(TestEngine.Postgres, db.ConnectionString), model,
            "SELECT 'NaN'::numeric AS nan, 'Infinity'::numeric AS high, '-Infinity'::numeric AS low, " +
            "-0.000000000000000000000000000000001234::numeric AS tiny, " +
            "100000000000000000000000000000000.00010000::numeric AS sparse, 0::numeric(40,3) AS zero, " +
            "-12.5::numeric AS narrow");
        context.UserContext["user"] = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, RawSqlQueryResolver.DefaultRequiredRole) }, "test"));

        var row = ((List<Dictionary<string, object?>>)(await new RawSqlQueryResolver(model).ResolveAsync(context))!).Single();

        row["nan"].Should().Be("NaN");
        row["high"].Should().Be("Infinity");
        row["low"].Should().Be("-Infinity");
        row["tiny"].Should().Be("-0.000000000000000000000000000000001234");
        row["sparse"].Should().Be("100000000000000000000000000000000.00010000");
        row["zero"].Should().Be(0.000m);
        row["narrow"].Should().Be(-12.5m);
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Table_field_returns_a_wide_decimal_exactly(TestEngine engine)
    {
        await using var db = await CreateAsync(engine);
        var fixture = For(engine);
        using var host = await StartHostAsync(engine, db.ConnectionString);
        using var client = host.GetTestClient();

        using var content = new StringContent(
            JsonSerializer.Serialize(new { query = "{ ledger(sort: [id_asc]) { data { id amount whole } } }" }),
            Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/graphql", content);
        var text = await response.Content.ReadAsStringAsync();
        using var reply = JsonDocument.Parse(text);

        reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(text);
        var data = reply.RootElement.GetProperty("data").GetProperty("ledger").GetProperty("data");
        data[0].GetProperty("amount").GetRawText().Should().Be($"\"{fixture.Amount}\"");
        data[0].GetProperty("whole").GetRawText().Should().Be($"\"{fixture.Whole}\"");
        data[1].GetProperty("amount").GetRawText().Should().Be("\"12.50\"");
        data[1].GetProperty("whole").GetRawText().Should().Be("\"7\"");
        await host.StopAsync();
    }

    private static async Task<TestDatabase> CreateAsync(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        var db = await TestDatabases.CreateAsync(engine, "wide decimal");
        var fixture = For(engine);
        await db.ExecuteAsync(fixture.Ddl);
        await db.ExecuteAsync(fixture.Insert);
        return db;
    }

    private static IDbConnFactory ConnFactory(TestEngine engine, string connectionString) => engine switch
    {
        TestEngine.Postgres => new PostgresDbConnFactory(connectionString),
        TestEngine.SqlServer => new SqlServerDbConnFactory(connectionString),
        _ => new MySqlDbConnFactory(connectionString),
    };

    private static async Task<IHost> StartHostAsync(TestEngine engine, string connectionString)
    {
        var provider = engine switch
        {
            TestEngine.SqlServer => "sqlserver",
            TestEngine.Postgres => "postgres",
            _ => "mysql",
        };
        switch (engine)
        {
            case TestEngine.SqlServer:
                DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
                break;
            case TestEngine.Postgres:
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                break;
            default:
                DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
                break;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        }).Build();
        return await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(connectionString)
                    .BindProvider(provider));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
    }

    private sealed class RawSqlFieldContext : IBifrostFieldContext
    {
        private readonly string _sql;

        public RawSqlFieldContext(IDbConnFactory connFactory, IDbModel model, string sql)
        {
            _sql = sql;
            InputExtensions = new Dictionary<string, object?>
            {
                ["connFactory"] = connFactory,
                ["model"] = model,
                ["tableReaderFactory"] = DispatchProxy.Create<ISqlExecutionManager, RawSqlUnusedExecutor>(),
            };
        }

        public IDictionary<string, object?> UserContext { get; } = new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public IDictionary<string, object?> InputExtensions { get; }
        public CancellationToken CancellationToken => CancellationToken.None;
        public string FieldName => "_rawQuery";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public bool HasSubFields => false;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public bool HasArgument(string name) => name == "sql";
        public T? GetArgument<T>(string name) => name == "sql" && _sql is T typed ? typed : default;
    }
}
