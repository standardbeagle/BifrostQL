using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The <c>JSON</c> arguments that hold an object, <c>_rawQuery(params:)</c> and
/// <c>_table(filter:)</c>, sent as a client sends them: a request body through the production
/// registrar, so the value passes the schema's <c>JSON</c> scalar before the resolver reads it. The
/// resolver tests hand the resolver a dictionary, which that scalar never produces, and stayed
/// green while every request with an object failed.
/// </summary>
public sealed class JsonObjectArgumentWireTests : IAsyncLifetime
{
    private const string RawQuery = "query($sql: String!, $params: JSON) { _rawQuery(sql: $sql, params: $params) }";
    private const string TableQuery = "query($filter: JSON) { _table(name: \"items\", filter: $filter) { tableName totalCount rows columns { name dataType isNullable isPrimaryKey } } }";

    private const string Ddl =
        "CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(20) NOT NULL, price DECIMAL(10, 2) NOT NULL, note VARCHAR(20) NULL, internal_ref VARCHAR(20) NULL);" +
        "INSERT INTO items (id, name, price, note, internal_ref) VALUES (1, 'a', 1.25, NULL, 'r1'), (2, 'b', 2.50, 'x', 'r2'), (3, 'c', 3.75, NULL, 'r3');";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"json-object-argument-{Guid.NewGuid():N}.db");
    private TestDatabase? _database;
    private IHost? _host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        if (_database is not null)
            await _database.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    private async Task StartAsync(TestEngine? engine = null)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));

        string connectionString;
        if (engine is { } server)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(server), TestDatabases.NotConfiguredReason(server));
            _database = await TestDatabases.CreateAsync(server, "json object argument");
            await _database.ExecuteAsync(Ddl);
            connectionString = _database.ConnectionString;
        }
        else
        {
            connectionString = $"Data Source={_dbPath}";
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = Ddl;
            await cmd.ExecuteNonQueryAsync();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { raw-sql: enabled; generic-table: enabled }",
            ["Bifrost:Metadata:1"] = "*.items.internal_ref { visibility: hidden }",
        }).Build();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(connectionString)
                    .BindProvider(engine switch
                    {
                        TestEngine.Postgres => "postgres",
                        TestEngine.SqlServer => "sqlserver",
                        TestEngine.MySql => "mysql",
                        _ => "sqlite",
                    }));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "u-1"),
                        new Claim(ClaimTypes.Role, "bifrost-raw-sql"),
                        new Claim(ClaimTypes.Role, "bifrost-admin"),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
    }

    /// <summary>Posts <paramref name="variables"/> verbatim, so no client serializer shapes the value.</summary>
    private async Task<JsonElement> PostAsync(string query, string variables = "{}")
    {
        var body = $"{{\"query\":{JsonSerializer.Serialize(query)},\"variables\":{variables}}}";
        using var response = await _host!.GetTestClient().PostAsync(
            "/graphql", new StringContent(body, Encoding.UTF8, "application/json"));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private async Task<List<JsonElement>> RawAsync(string sql, string parameters)
    {
        var body = await PostAsync(RawQuery, $"{{\"sql\":{JsonSerializer.Serialize(sql)},\"params\":{parameters}}}");
        body.TryGetProperty("errors", out _).Should().BeFalse(body.GetRawText());
        return body.GetProperty("data").GetProperty("_rawQuery").EnumerateArray().ToList();
    }

    private static string ErrorMessage(JsonElement body)
    {
        body.TryGetProperty("errors", out var errors).Should().BeTrue(body.GetRawText());
        return errors[0].GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task RawQuery_ReturnsTheRow_ForAnObjectOfParams()
    {
        await StartAsync();

        var rows = await RawAsync("SELECT @invoice AS i", "{\"invoice\":\"8841\"}");

        rows.Should().ContainSingle().Which.GetProperty("i").GetString().Should().Be("8841");
    }

    [Theory]
    [InlineData("\"8841\"", "text", "\"8841\"")]
    [InlineData("7", "integer", "7")]
    [InlineData("-9007199254740993", "integer", "-9007199254740993")]
    [InlineData("1.5", "real", "1.5")]
    [InlineData("1e300", "real", "1E+300")]
    [InlineData("1e-40", "real", "1E-40")]
    [InlineData("true", "integer", "1")]
    [InlineData("false", "integer", "0")]
    [InlineData("null", "null", "null")]
    [InlineData("{\"a\":[1,2]}", "text", "\"{\\\"a\\\":[1,2]}\"")]
    public async Task RawQuery_BindsEachKindOfValue(string value, string storage, string answer)
    {
        await StartAsync();

        var row = (await RawAsync("SELECT typeof(@v) AS t, @v AS v", $"{{\"v\":{value}}}")).Single();

        row.GetProperty("t").GetString().Should().Be(storage);
        JsonElement.DeepEquals(row.GetProperty("v"), JsonDocument.Parse(answer).RootElement).Should().BeTrue(row.GetRawText());
    }

    [Fact]
    public async Task RawQuery_ComparesAFractionAsANumber_WhereNoColumnGivesItAType()
    {
        await StartAsync();

        // SQLite sorts every text above every number, so 7.25 bound as text let no sum through.
        var rows = await RawAsync("SELECT SUM(price) AS total FROM items HAVING SUM(price) > @min", "{\"min\":7.25}");

        rows.Should().ContainSingle().Which.GetProperty("total").GetDouble().Should().Be(7.5);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task RawQuery_RunsWithoutParameters(string parameters)
    {
        await StartAsync();

        (await RawAsync("SELECT COUNT(*) AS n FROM items", parameters)).Single().GetProperty("n").GetInt64().Should().Be(3);
    }

    [Fact]
    public async Task RawQuery_TakesParamsAsJsonTextInTheDocument()
    {
        await StartAsync();

        var body = await PostAsync("""{ _rawQuery(sql: "SELECT @v AS v", params: "{\"v\": 7}") }""");

        body.TryGetProperty("errors", out _).Should().BeFalse(body.GetRawText());
        body.GetProperty("data").GetProperty("_rawQuery")[0].GetProperty("v").GetInt64().Should().Be(7);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("[1,2]")]
    [InlineData("\"\\\"text\\\"\"")]
    public async Task RawQuery_SaysWhatParamsMustBe_WhenItIsNoObject(string parameters)
    {
        await StartAsync();

        var body = await PostAsync(RawQuery, $"{{\"sql\":\"SELECT 1 AS n\",\"params\":{parameters}}}");

        ErrorMessage(body).Should().Contain("params must be a JSON object");
    }

    [Fact]
    public async Task RawQuery_RefusesANumberNoTypeHolds()
    {
        await StartAsync();

        var body = await PostAsync("""{ _rawQuery(sql: "SELECT @v AS v", params: "{\"v\": 1e400}") }""");

        ErrorMessage(body).Should().Contain("params").And.Contain("out of range");
    }

    [Theory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.MySql)]
    public async Task RawQuery_ParamsCompareWithColumns_OnEveryServer(TestEngine engine)
    {
        await StartAsync(engine);

        var rows = await RawAsync(
            "SELECT id FROM items WHERE id >= @id AND price > @min AND name = @name",
            "{\"id\":2,\"min\":1.25,\"name\":\"b\"}");
        var none = await RawAsync("SELECT id FROM items WHERE name = @name", "{\"name\":null}");

        rows.Select(r => r.GetProperty("id").GetInt32()).Should().Equal(2);
        none.Should().BeEmpty("a comparison with NULL is never true");
    }

    [Theory]
    [InlineData("{\"name\":{\"_eq\":\"b\"}}", new[] { 2 })]
    [InlineData("{\"id\":{\"_gte\":2,\"_lt\":3}}", new[] { 2 })]
    [InlineData("{\"price\":{\"_gt\":1.25}}", new[] { 2, 3 })]
    [InlineData("{\"name\":{\"_in\":[\"a\",\"c\"]}}", new[] { 1, 3 })]
    [InlineData("{\"id\":{\"_between\":[1,2]}}", new[] { 1, 2 })]
    [InlineData("{\"note\":{\"_eq\":null}}", new[] { 1, 3 })]
    [InlineData("{\"note\":{\"_null\":false}}", new[] { 2 })]
    [InlineData("{}", new[] { 1, 2, 3 })]
    [InlineData("null", new[] { 1, 2, 3 })]
    public async Task Table_FiltersByAnObject(string filter, int[] ids)
    {
        await StartAsync();

        var body = await PostAsync(TableQuery, $"{{\"filter\":{filter}}}");

        body.TryGetProperty("errors", out _).Should().BeFalse(body.GetRawText());
        var table = body.GetProperty("data").GetProperty("_table");
        table.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).Should().Equal(ids);
        table.GetProperty("totalCount").GetInt32().Should().Be(ids.Length);
        table.GetProperty("rows").EnumerateArray().Any(r => r.TryGetProperty("internal_ref", out _)).Should().BeFalse(
            "the table's own query does not publish it either");
        table.GetProperty("tableName").GetString().Should().Be("items");
        var columns = table.GetProperty("columns").EnumerateArray().ToList();
        columns.Select(c => c.GetProperty("name").GetString()).Should().Equal("id", "name", "price", "note");
        columns.Select(c => c.GetProperty("isPrimaryKey").GetBoolean()).Should().Equal(true, false, false, false);
        columns[3].GetProperty("isNullable").GetBoolean().Should().BeTrue();
        columns[1].GetProperty("dataType").GetString().Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.MySql)]
    public async Task Table_ReadsAndFilters_OnEveryServer(TestEngine engine)
    {
        await StartAsync(engine);

        foreach (var (filter, ids) in new[]
                 {
                     ("null", new[] { 1, 2, 3 }),
                     ("{\"name\":{\"_in\":[\"a\",\"c\"]},\"price\":{\"_gt\":1.25}}", new[] { 3 }),
                 })
        {
            var body = await PostAsync(TableQuery, $"{{\"filter\":{filter}}}");

            body.TryGetProperty("errors", out _).Should().BeFalse(body.GetRawText());
            body.GetProperty("data").GetProperty("_table").GetProperty("rows").EnumerateArray()
                .Select(r => r.GetProperty("id").GetInt32()).Should().Equal(ids);
        }
    }

    [Theory]
    [InlineData("[1]", "filter must be a JSON object")]
    [InlineData("{\"name\":\"b\"}", "must be an object of operators")]
    [InlineData("{\"nope\":{\"_eq\":1}}", "unknown column")]
    [InlineData("{\"internal_ref\":{\"_eq\":\"r1\"}}", "unknown column")]
    [InlineData("{\"name\":{\"and\":[{\"name\":{\"_eq\":\"b\"}}]}}", "Unknown filter operator")]
    [InlineData("{\"name\":{\"_eq\":{\"name\":{\"_eq\":\"b\"}}}}", "takes a single value")]
    [InlineData("{\"name\":{\"_eq\":[\"b\"]}}", "takes a single value")]
    [InlineData("{\"id\":{\"_nin\":2}}", "takes a list")]
    [InlineData("{\"id\":{\"_in\":[{\"a\":1}]}}", "takes a list")]
    [InlineData("{\"note\":{\"_null\":\"false\"}}", "takes true or false")]
    public async Task Table_SaysWhatIsWrongWithAFilter(string filter, string message)
    {
        await StartAsync();

        var body = await PostAsync(TableQuery, $"{{\"filter\":{filter}}}");

        ErrorMessage(body).Should().Contain(message);
    }
}
