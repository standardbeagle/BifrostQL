using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// UI-027: a SQL error the console's user typed came back from <c>/_bridge/exec-sql</c> (and
/// <c>/_bridge/build-and-exec</c>) as HTTP 500, logged at <c>fail</c>, and with nothing saying
/// where in the statement it went wrong, so the console labelled every error "at offset 0"
/// (the statement's start). A statement the database refused is now 400 with
/// <c>position</c> (PostgreSQL's 1-based character index) or <c>line</c> (SQL Server's line)
/// when the engine reports one; a fault on the server side stays 500. Real engines throughout.
/// </summary>
public sealed class HttpBridgeSqlErrorTests
{
    // R2-08: a refusal the grid already words (here PostgreSQL's 42501 permission denied) takes
    // the grid's sentence; an engine code of no known kind gets none.
    [Fact]
    public void Summary_takes_the_grids_sentence_for_a_refusal_it_already_words()
    {
        var denied = new Npgsql.PostgresException("permission denied for table customers", "ERROR", "ERROR", "42501");
        var summary = BridgeFailure.Summarize(denied);
        summary.Should().NotBeNullOrWhiteSpace();
        summary.Should().Be(BifrostQL.Core.Resolvers.BifrostExecutionError.FromDatabaseException(denied).Message);
        summary.Should().NotContain("42501");

        BridgeFailure.Summarize(new Npgsql.PostgresException("odd", "ERROR", "ERROR", "XX999")).Should().BeNull();
    }

    // As Program.cs registers them. Unregistered, every non-SQLite run is the resolver's own
    // "no factory" fault (a 500 for the wrong reason), not the database's answer.
    static HttpBridgeSqlErrorTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }
    private static async Task<(HttpStatusCode Status, JsonElement Body)> ExecSql(ConnectionState state, string sql)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        HttpBridgeEndpoint.Map(app, state);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/_bridge/exec-sql")
            {
                Content = JsonContent.Create(new { sql }),
            };
            request.Headers.Add(HttpBridgeEndpoint.BridgeHeaderName, HttpBridgeEndpoint.BridgeHeaderValue);
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (response.StatusCode, body);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static ConnectionState Bound(string connectionString, BifrostDbProvider provider)
    {
        var state = new ConnectionState();
        state.SetInitial(connectionString, provider);
        return state;
    }

    [SkippableFact]
    public async Task Postgres_missing_table_is_400_with_the_position()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "bridge sql error");

        // "nope_table" starts at character 15 (1-based) of the statement.
        var (status, body) = await ExecSql(Bound(db.ConnectionString, BifrostDbProvider.PostgreSql), "SELECT * FROM nope_table");

        status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
        body.GetProperty("message").GetString().Should().Contain("nope_table");
        body.GetProperty("position").GetInt32().Should().Be(15);
        body.TryGetProperty("line", out _).Should().BeFalse();
        body.GetProperty("summary").GetString().Should().Be(BridgeFailure.MissingTableSummary);
    }

    [SkippableFact]
    public async Task SqlServer_syntax_error_on_line_two_is_400_with_the_line()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "bridge sql error");

        var (status, body) = await ExecSql(Bound(db.ConnectionString, BifrostDbProvider.SqlServer), "SELECT 1 AS a,\n  FROM");

        status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
        body.GetProperty("line").GetInt32().Should().Be(2);
        body.TryGetProperty("position", out _).Should().BeFalse();
    }

    [SkippableFact]
    public async Task MySql_syntax_error_is_400()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "bridge sql error");

        var (status, body) = await ExecSql(Bound(db.ConnectionString, BifrostDbProvider.MySql), "SELEC 1");

        status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
        body.GetProperty("message").GetString().Should().Contain("SQL syntax");
        body.GetProperty("summary").GetString().Should().Be(BridgeFailure.SyntaxSummary);
    }

    [Fact]
    public async Task Sqlite_missing_table_is_400()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-bridge-{Guid.NewGuid():N}.db");
        try
        {
            var (status, body) = await ExecSql(Bound($"Data Source={path};Pooling=False", BifrostDbProvider.Sqlite), "SELECT * FROM nope_table");

            status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
            body.GetProperty("message").GetString().Should().Contain("no such table");
            body.GetProperty("summary").GetString().Should().Be(BridgeFailure.MissingTableSummary);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // R2-08: a write on a database opened read-only answered only "SQLite Error 8: 'attempt to
    // write a readonly database'". The driver's text stays, led by a plain sentence.
    [Fact]
    public async Task Sqlite_write_on_a_read_only_database_says_so_in_plain_words()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-bridge-{Guid.NewGuid():N}.db");
        try
        {
            await ExecSql(Bound($"Data Source={path};Pooling=False", BifrostDbProvider.Sqlite), "CREATE TABLE posts (id INTEGER PRIMARY KEY, title TEXT)");
            var (status, body) = await ExecSql(Bound($"Data Source={path};Mode=ReadOnly;Pooling=False", BifrostDbProvider.Sqlite),
                "UPDATE posts SET title = 'x'");

            status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
            body.GetProperty("summary").GetString().Should().Be(BridgeFailure.ReadOnlySummary);
            body.GetProperty("message").GetString().Should().Contain("readonly database");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_refusal_of_no_known_kind_carries_no_summary()
    {
        // Control: only a known kind gets a sentence; anything else is the driver's text alone.
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-bridge-{Guid.NewGuid():N}.db");
        try
        {
            var (status, body) = await ExecSql(Bound($"Data Source={path};Pooling=False", BifrostDbProvider.Sqlite),
                "SELECT json('not json')");

            status.Should().Be(HttpStatusCode.BadRequest, "the bridge answered {0}", body);
            body.TryGetProperty("summary", out _).Should().BeFalse("the bridge answered {0}", body);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task An_unreachable_database_stays_500()
    {
        // Control: a fault on the server's side is not the caller's error.
        var port = ClosedPort();
        var state = Bound($"Host=127.0.0.1;Port={port};Username=u;Password=p;Database=d;Timeout=2", BifrostDbProvider.PostgreSql);

        var (status, body) = await ExecSql(state, "SELECT 1");

        status.Should().Be(HttpStatusCode.InternalServerError, "the bridge answered {0}", body);
        body.TryGetProperty("position", out _).Should().BeFalse();
        body.TryGetProperty("summary", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_statement_logs_at_debug_and_a_fault_at_error()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-bridge-{Guid.NewGuid():N}.db");
        try
        {
            var logger = new FakeLogger<BridgeDispatcher>();
            var dispatcher = new BridgeDispatcher(_ => { }, jsonOptions: null, logger: logger);
            new RawSqlBridgeHandler(Bound($"Data Source={path};Pooling=False", BifrostDbProvider.Sqlite)).Register(new Registry(dispatcher));
            dispatcher.Register("boom", (_, _) => throw new InvalidOperationException("handler bug"));

            using var sql = JsonDocument.Parse("""{"sql":"SELECT * FROM nope_table"}""");
            var (_, _, refused) = await dispatcher.InvokeAsync("exec-sql", sql.RootElement, CancellationToken.None);
            var (_, _, fault) = await dispatcher.InvokeAsync("boom", default, CancellationToken.None);

            refused!.ClientCaused.Should().BeTrue();
            fault!.ClientCaused.Should().BeFalse();
            var entries = logger.Collector.GetSnapshot();
            entries.Should().ContainSingle(e => e.Level == LogLevel.Debug && e.Message.Contains("no such table"));
            entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("handler bug"));
            entries.Should().NotContain(e => e.Level >= LogLevel.Warning && e.Message.Contains("no such table"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Registry(BridgeDispatcher dispatcher) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler)
            => dispatcher.Register(kind, handler);
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
