using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// Hunt 2 A-01, A-03, A-13: a value the SQL console showed and exported was not the value the
/// database returned. The webview reads the bridge's JSON with <c>JSON.parse</c>, whose numbers
/// are doubles, so <c>9007199254740993</c> arrived as <c>…992</c> and a <c>decimal(18,2)</c>
/// <c>1234567890123456.78</c> as <c>…456.8</c>; a PostgreSQL <c>'NaN'::float8</c> or
/// <c>'infinity'</c> made the serializer refuse the whole result. The bridge now sends such
/// integers and every decimal as their exact text, and a NaN or infinity as
/// <c>"NaN"</c>/<c>"Infinity"</c>/<c>"-Infinity"</c>, on both transports (the webview envelope
/// and <c>/_bridge</c>) and for both result kinds (<c>exec-sql</c>, <c>build-and-exec</c>).
/// The assertions read the JSON token, so a number where the text should be is a failure even
/// when the .NET reader would have parsed it back exactly.
/// </summary>
public sealed class BridgeSqlValueFidelityTests : IAsyncLifetime
{
    static BridgeSqlValueFidelityTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    // The hunt's Q statement (A-01, A-02), with SQLite's two infinities (it stores no NaN).
    private const string Q =
        "select NULL as missing, 'NULL' as literal, '' as blank, 9007199254740993 as exact_id, " +
        "-9007199254740993 as low_id, 9007199254740991 as safe_id, 1 as n, 2 as n, " +
        "9e999 as high, -9e999 as low";

    private readonly string _dir = Directory.CreateTempSubdirectory("a01-values-").FullName;
    private readonly ConnectionState _state = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        _connectionString = $"Data Source={Path.Combine(_dir, "values.db")}";
        await using (var conn = new SqliteConnection(_connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE readings (id INTEGER PRIMARY KEY, serial INTEGER NOT NULL, level REAL NOT NULL);" +
                "INSERT INTO readings (id, serial, level) VALUES (1, 9007199254740993, 9e999), (2, 7, -9e999);";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BifrostQL:DisableAuth"] = "true",
            ["BifrostQL:Path"] = "/graphql",
        });
        builder.Services.AddBifrostQL(options =>
        {
            _state.Options = options;
            options.BindConnectionString(_connectionString)
                .BindConfiguration(builder.Configuration.GetSection("BifrostQL"));
        });
        _app = builder.Build();
        await _state.ActivateAsync(_app.Services, new ActiveConnection(_connectionString, BifrostDbProvider.Sqlite), profileSchema: null, CancellationToken.None);
        HttpBridgeEndpoint.Map(_app, _state);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task<JsonElement> Post(HttpClient client, string kind, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/_bridge/{kind}") { Content = JsonContent.Create(payload) };
        request.Headers.Add(HttpBridgeEndpoint.BridgeHeaderName, HttpBridgeEndpoint.BridgeHeaderValue);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the bridge answered {0}", text);
        return JsonDocument.Parse(text).RootElement.GetProperty("result").Clone();
    }

    /// <summary>The cell's JSON token as written: <c>"9007199254740993"</c> for text, <c>1</c> for a number.</summary>
    private static string Token(JsonElement result, int row, string column)
    {
        var names = result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        return result.GetProperty("rows")[row][names.IndexOf(column)].GetRawText();
    }

    private static void AssertQ(JsonElement result)
    {
        Token(result, 0, "exact_id").Should().Be("\"9007199254740993\"");
        Token(result, 0, "low_id").Should().Be("\"-9007199254740993\"");
        // Control: an integer a double holds exactly stays a JSON number.
        Token(result, 0, "safe_id").Should().Be("9007199254740991");
        var row = result.GetProperty("rows")[0];
        row[6].GetRawText().Should().Be("1");
        row[7].GetRawText().Should().Be("2");
        Token(result, 0, "missing").Should().Be("null");
        Token(result, 0, "literal").Should().Be("\"NULL\"");
        Token(result, 0, "blank").Should().Be("\"\"");
        Token(result, 0, "high").Should().Be("\"Infinity\"");
        Token(result, 0, "low").Should().Be("\"-Infinity\"");
    }

    [Fact]
    public async Task Http_exec_sql_keeps_big_integers_and_infinities_exact()
        => AssertQ(await Post(_client, "exec-sql", new { sql = Q }));

    [Fact]
    public async Task Webview_exec_sql_keeps_big_integers_and_infinities_exact()
    {
        // The Photino transport: the same handler behind the envelope dispatcher.
        var sent = new List<string>();
        var dispatcher = new BridgeDispatcher(sent.Add);
        new RawSqlBridgeHandler(_state).Register(new Forwarding(dispatcher));

        var message = JsonSerializer.Serialize(new { id = "r1", kind = "exec-sql", payload = new { sql = Q } });
        await dispatcher.DispatchAsync(message);

        sent.Should().ContainSingle();
        var envelope = JsonDocument.Parse(sent[0]).RootElement;
        envelope.GetProperty("kind").GetString().Should().Be("result", "the bridge answered {0}", sent[0]);
        AssertQ(envelope.GetProperty("payload"));
    }

    [Fact]
    public async Task Http_build_and_exec_keeps_big_integers_and_infinities_exact()
    {
        var spec = new
        {
            tables = new[] { new { table = "readings" } },
            columns = new[]
            {
                new { table = "readings", column = "id", show = true, sort = "asc", sortOrder = 1 },
                new { table = "readings", column = "serial", show = true, sort = "none", sortOrder = 0 },
                new { table = "readings", column = "level", show = true, sort = "none", sortOrder = 0 },
            },
            joins = Array.Empty<object>(),
        };

        var result = await Post(_client, "build-and-exec", spec);

        Token(result, 0, "serial").Should().Be("\"9007199254740993\"");
        Token(result, 0, "level").Should().Be("\"Infinity\"");
        Token(result, 1, "serial").Should().Be("7");
        Token(result, 1, "level").Should().Be("\"-Infinity\"");
    }

    private sealed class Forwarding(BridgeDispatcher dispatcher) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => dispatcher.Register(kind, handler);
    }

    // ---- The server engines: each run against its own database (TestDatabases). ----

    private static async Task<JsonElement> ExecOn(string connectionString, BifrostDbProvider provider, string sql)
    {
        var state = new ConnectionState();
        state.SetInitial(connectionString, provider);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        HttpBridgeEndpoint.Map(app, state);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            return await Post(client, "exec-sql", new { sql });
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [SkippableFact]
    public async Task Postgres_nonfinite_floats_return_one_row()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "a13 nonfinite");

        var result = await ExecOn(db.ConnectionString, BifrostDbProvider.PostgreSql,
            "select 'infinity'::float8 as high, 'NaN'::float8 as missing, '-infinity'::float8 as low, " +
            "'infinity'::float4 as high4, 9223372036854775807::bigint as big, " +
            "1234567890123456.78::numeric(18,2) as price");

        Token(result, 0, "high").Should().Be("\"Infinity\"");
        Token(result, 0, "missing").Should().Be("\"NaN\"");
        Token(result, 0, "low").Should().Be("\"-Infinity\"");
        Token(result, 0, "high4").Should().Be("\"Infinity\"");
        Token(result, 0, "big").Should().Be("\"9223372036854775807\"");
        Token(result, 0, "price").Should().Be("\"1234567890123456.78\"");
    }

    [SkippableFact]
    public async Task MySql_decimal_keeps_its_cents()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "a03 decimal");

        // The hunt's A-03 statement, plus an unsigned bigint past 2^63.
        var result = await ExecOn(db.ConnectionString, BifrostDbProvider.MySql,
            "select cast(1234567890123456.78 as decimal(18,2)) as price, '1234567890123456.78' as reference_value, " +
            "cast(18446744073709551615 as unsigned) as top");

        Token(result, 0, "price").Should().Be("\"1234567890123456.78\"");
        Token(result, 0, "reference_value").Should().Be("\"1234567890123456.78\"");
        Token(result, 0, "top").Should().Be("\"18446744073709551615\"");
    }

    [SkippableFact]
    public async Task SqlServer_decimal_and_bigint_stay_exact()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "a03 decimal");

        var result = await ExecOn(db.ConnectionString, BifrostDbProvider.SqlServer,
            "select cast(1234567890123456.78 as decimal(18,2)) as price, cast(9007199254740993 as bigint) as exact_id, " +
            "cast(12.50 as money) as cost");

        Token(result, 0, "price").Should().Be("\"1234567890123456.78\"");
        Token(result, 0, "exact_id").Should().Be("\"9007199254740993\"");
        Token(result, 0, "cost").Should().Be("\"12.5000\"");
    }
}
