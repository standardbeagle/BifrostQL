using System.Data.Common;
using System.Net.Http;
using System.Net.Http.Json;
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
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// The SQL editor sent each statement of a script on its own connection, so
/// <c>BEGIN; UPDATE …; ROLLBACK;</c> kept the update: a person trying a change safely changed
/// their data. The statements of one Run are now one session. Real engines throughout.
/// </summary>
public sealed class SqlScriptTransactionTests : IDisposable
{
    static SqlScriptTransactionTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("sql-script-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<BifrostDbProvider> Engines =>
        new() { BifrostDbProvider.Sqlite, BifrostDbProvider.PostgreSql, BifrostDbProvider.MySql, BifrostDbProvider.SqlServer };

    private sealed class Db(BifrostDbProvider provider, string connectionString, TestDatabase? owned) : IAsyncDisposable
    {
        public BifrostDbProvider Provider => provider;
        public string ConnectionString => connectionString;
        public string Begin => provider == BifrostDbProvider.SqlServer ? "BEGIN TRANSACTION" : "BEGIN";

        /// <summary>Runs on a connection of the test's own, never one the editor used.</summary>
        public async Task<object?> ScalarAsync(string sql)
        {
            await using var conn = DbConnFactoryResolver.Create(connectionString + ";Pooling=False", provider).GetConnection();
            await conn.OpenAsync();
            await using DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            // A row lock a left-open transaction holds fails the read or write here; it never hangs the suite.
            cmd.CommandTimeout = 5;
            return await cmd.ExecuteScalarAsync();
        }

        public async Task<int> TotalAsync(int id) => Convert.ToInt32(await ScalarAsync($"SELECT total FROM orders WHERE id = {id}"));

        public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    /// <summary>A database with <c>orders</c>: (1, 100), (2, 200).</summary>
    private async Task<Db> OrdersAsync(BifrostDbProvider provider)
    {
        Db db;
        if (provider == BifrostDbProvider.Sqlite)
        {
            db = new Db(provider, $"Data Source={Path.Combine(_dir, Guid.NewGuid().ToString("N"))}.db", null);
        }
        else
        {
            var engine = provider switch
            {
                BifrostDbProvider.PostgreSql => TestEngine.Postgres,
                BifrostDbProvider.MySql => TestEngine.MySql,
                _ => TestEngine.SqlServer,
            };
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            var owned = await TestDatabases.CreateAsync(engine, "sql script");
            db = new Db(provider, owned.ConnectionString, owned);
        }
        await db.ScalarAsync("CREATE TABLE orders (id INT PRIMARY KEY, total INT NOT NULL)");
        await db.ScalarAsync("INSERT INTO orders VALUES (1, 100), (2, 200)");
        return db;
    }

    private static ConnectionState Bound(Db db)
    {
        var state = new ConnectionState();
        state.SetInitial(db.ConnectionString, db.Provider);
        return state;
    }

    private static async Task<JsonElement> PostAsync(Db db, string kind, object payload)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        HttpBridgeEndpoint.Map(app, Bound(db));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/_bridge/{kind}") { Content = JsonContent.Create(payload) };
            request.Headers.Add(HttpBridgeEndpoint.BridgeHeaderName, HttpBridgeEndpoint.BridgeHeaderValue);
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            TestContext.Current.TestOutputHelper?.WriteLine(text.Length > 2000 ? text[..2000] : text);
            response.IsSuccessStatusCode.Should().BeTrue("the bridge answered {0}", text);
            return JsonDocument.Parse(text).RootElement.GetProperty("result").Clone();
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private const int MaxRows = 5;

    /// <summary>Runs <paramref name="statements"/> as one press of Run does.</summary>
    private static async Task<(JsonElement[] Outcomes, string Transaction)> RunAsync(Db db, params string[] statements)
    {
        var result = await PostAsync(db, "exec-sql-script", new { statements, maxRows = MaxRows });
        return (result.GetProperty("outcomes").EnumerateArray().ToArray(), result.GetProperty("transaction").GetString()!);
    }

    private static bool Failed(JsonElement outcome) => outcome.TryGetProperty("error", out _);

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_rolled_back_transaction_changes_nothing(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, transaction) = await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1",
            "SELECT total FROM orders WHERE id = 1", "ROLLBACK", "SELECT total FROM orders WHERE id = 1");

        outcomes.Should().HaveCount(5).And.NotContain(o => Failed(o));
        outcomes[1].GetProperty("result").GetProperty("rowsAffected").GetInt32().Should().Be(1);
        outcomes[2].GetProperty("result").GetProperty("rows")[0][0].GetInt32().Should().Be(0, "the transaction sees its own update");
        outcomes[4].GetProperty("result").GetProperty("rows")[0][0].GetInt32().Should().Be(100);
        transaction.Should().Be("none");
        (await db.TotalAsync(1)).Should().Be(100);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_transaction_with_no_end_is_rolled_back_and_holds_no_lock(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, transaction) = await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1");

        outcomes.Should().HaveCount(2).And.NotContain(o => Failed(o));
        transaction.Should().Be("rolledBack");
        // Another session's write goes through, on the value from before the run.
        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_error_in_the_middle_of_a_transaction_undoes_what_came_before_it(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, transaction) = await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1",
            "INSERT INTO orders VALUES (2, 0)", "UPDATE orders SET total = 0 WHERE id = 2", "COMMIT");

        outcomes.Select(Failed).Should().Equal(false, false, true);
        outcomes[2].GetProperty("error").GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
        transaction.Should().Be("rolledBack");
        (await db.TotalAsync(1)).Should().Be(100);
        (await db.TotalAsync(2)).Should().Be(200);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_committed_transaction_is_kept(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        var (_, transaction) = await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1", "COMMIT");

        transaction.Should().Be("none");
        (await db.TotalAsync(1)).Should().Be(0);
    }

    // Control: with no transaction each statement still commits by itself, and a failure keeps the
    // ones before it and claims nothing was rolled back.
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Without_a_transaction_the_statements_before_an_error_are_kept(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, transaction) = await RunAsync(db, "UPDATE orders SET total = 0 WHERE id = 1",
            "INSERT INTO orders VALUES (2, 0)", "UPDATE orders SET total = 0 WHERE id = 2");

        outcomes.Select(Failed).Should().Equal(false, true);
        transaction.Should().Be("none");
        (await db.TotalAsync(1)).Should().Be(0);
        (await db.TotalAsync(2)).Should().Be(200);
    }

    // The cap cancels a statement that has more rows. In PostgreSQL that aborts the transaction, and
    // its COMMIT is then a rollback that reports no error.
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_capped_result_inside_a_transaction_does_not_lose_it(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);
        var many = provider switch
        {
            BifrostDbProvider.SqlServer => "SELECT TOP 300000 a.name FROM sys.all_columns a CROSS JOIN sys.all_columns b",
            BifrostDbProvider.PostgreSql => "SELECT g FROM generate_series(1, 300000) g",
            _ => "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) SELECT a.i FROM n a CROSS JOIN n b",
        };
        // Under XACT_ABORT a cancel rolls the transaction back on SQL Server too.
        string[] options = provider == BifrostDbProvider.SqlServer ? ["SET XACT_ABORT ON"] : [];

        var (outcomes, transaction) = await RunAsync(db,
            [.. options, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1", many, "COMMIT"]);

        outcomes.Should().NotContain(o => Failed(o));
        var capped = outcomes[^2].GetProperty("result");
        capped.GetProperty("rows").GetArrayLength().Should().Be(MaxRows);
        capped.GetProperty("truncated").GetBoolean().Should().BeTrue();
        transaction.Should().Be("none");
        (await db.TotalAsync(1)).Should().Be(0);
    }

    // Sibling of the transaction: what one statement sets up in the session is there for the next,
    // and is gone with the run.
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_temp_table_lasts_for_its_run(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);
        var name = provider == BifrostDbProvider.SqlServer ? "#picked" : "picked";
        var create = provider == BifrostDbProvider.SqlServer ? "CREATE TABLE #picked (id INT)" : "CREATE TEMPORARY TABLE picked (id INT)";

        var (outcomes, _) = await RunAsync(db, create, $"INSERT INTO {name} VALUES (7)", $"SELECT id FROM {name}");
        var (next, _) = await RunAsync(db, $"SELECT id FROM {name}");

        outcomes.Should().NotContain(o => Failed(o));
        outcomes[2].GetProperty("result").GetProperty("rows")[0][0].GetInt32().Should().Be(7);
        Failed(next[0]).Should().BeTrue();
    }

    [Theory]
    [InlineData(BifrostDbProvider.MySql, "SET @picked = 7", "SELECT @picked")]
    [InlineData(BifrostDbProvider.PostgreSql, "SET my.picked = '7'", "SELECT current_setting('my.picked')")]
    [InlineData(BifrostDbProvider.SqlServer, "SET DATEFIRST 5", "SELECT CAST(@@DATEFIRST AS INT) + 2")]
    public async Task A_session_setting_lasts_for_its_run(BifrostDbProvider provider, string set, string read)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, _) = await RunAsync(db, set, read);

        outcomes.Should().NotContain(o => Failed(o));
        outcomes[1].GetProperty("result").GetProperty("rows")[0][0].ToString().Should().Be("7");
    }

    // The text never says BEGIN, or says it in a batch with the rest: only the database knows.
    [Theory]
    [InlineData(BifrostDbProvider.SqlServer, "BEGIN TRAN\nUPDATE orders SET total = 0 WHERE id = 1")]
    [InlineData(BifrostDbProvider.SqlServer, "SET IMPLICIT_TRANSACTIONS ON", "UPDATE orders SET total = 0 WHERE id = 1")]
    [InlineData(BifrostDbProvider.MySql, "SET autocommit = 0", "UPDATE orders SET total = 0 WHERE id = 1")]
    [InlineData(BifrostDbProvider.MySql, "START TRANSACTION", "UPDATE orders SET total = 0 WHERE id = 1")]
    [InlineData(BifrostDbProvider.PostgreSql, "START TRANSACTION", "UPDATE orders SET total = 0 WHERE id = 1")]
    [InlineData(BifrostDbProvider.Sqlite, "SAVEPOINT s", "UPDATE orders SET total = 0 WHERE id = 1")]
    public async Task A_transaction_opened_another_way_is_rolled_back_too(BifrostDbProvider provider, params string[] statements)
    {
        await using var db = await OrdersAsync(provider);

        var (outcomes, transaction) = await RunAsync(db, statements);

        outcomes.Should().NotContain(o => Failed(o));
        transaction.Should().Be("rolledBack");
        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    // SQL Server ends this transaction itself, so at the end of the run none is open to ask about.
    [Fact]
    public async Task A_transaction_the_database_rolled_back_on_the_error_is_reported()
    {
        await using var db = await OrdersAsync(BifrostDbProvider.SqlServer);

        var (outcomes, transaction) = await RunAsync(db, "SET XACT_ABORT ON", "BEGIN TRANSACTION",
            "UPDATE orders SET total = 0 WHERE id = 1", "INSERT INTO orders VALUES (2, 0)", "COMMIT");

        outcomes.Should().HaveCount(4);
        transaction.Should().Be("rolledBack");
        (await db.TotalAsync(1)).Should().Be(100);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task One_statement_through_exec_sql_leaves_no_transaction_open(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        await PostAsync(db, "exec-sql", new { sql = $"{db.Begin}; UPDATE orders SET total = 0 WHERE id = 1" });

        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    // The time limit: the statement after it is not run, and the transaction is undone.
    [Theory]
    [InlineData(BifrostDbProvider.PostgreSql, "SELECT pg_sleep(20)")]
    [InlineData(BifrostDbProvider.MySql, "SELECT SLEEP(20) FROM orders")]
    [InlineData(BifrostDbProvider.SqlServer, "WAITFOR DELAY '00:00:20'")]
    public async Task A_statement_past_the_time_limit_rolls_the_transaction_back(BifrostDbProvider provider, string slow)
    {
        await using var db = await OrdersAsync(provider);

        var result = await PostAsync(db, "exec-sql-script", new
        {
            statements = new[] { db.Begin, "UPDATE orders SET total = 0 WHERE id = 1", slow, "COMMIT" },
            timeout = 1,
        });

        result.GetProperty("outcomes").EnumerateArray().Select(Failed).Should().Equal(false, false, true);
        result.GetProperty("transaction").GetString().Should().BeOneOf("rolledBack", "unknown");
        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    // The webview gives up after its own timeout and cancels the request.
    [Theory]
    [InlineData(BifrostDbProvider.PostgreSql, "SELECT pg_sleep(20)")]
    [InlineData(BifrostDbProvider.MySql, "SELECT SLEEP(20) FROM orders")]
    [InlineData(BifrostDbProvider.SqlServer, "WAITFOR DELAY '00:00:20'")]
    public async Task A_cancelled_run_rolls_the_transaction_back(BifrostDbProvider provider, string slow)
    {
        await using var db = await OrdersAsync(provider);
        var dispatcher = new BridgeDispatcher(_ => { });
        new RawSqlBridgeHandler(Bound(db)).Register(new Registry(dispatcher));
        var payload = JsonSerializer.SerializeToElement(new
        {
            statements = new[] { db.Begin, "UPDATE orders SET total = 0 WHERE id = 1", slow, "COMMIT" },
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var (_, result, _) = await dispatcher.InvokeAsync("exec-sql-script", payload, cts.Token);

        result.Should().BeNull("a cancelled request has no answer");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(18));
        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"statements":[]}""")]
    [InlineData("""{"statements":["SELECT 1"," "]}""")]
    [InlineData("""{"statements":"SELECT 1"}""")]
    public async Task A_script_with_no_statements_or_an_empty_one_is_refused(string json)
    {
        await using var db = await OrdersAsync(BifrostDbProvider.Sqlite);
        var dispatcher = new BridgeDispatcher(_ => { });
        new RawSqlBridgeHandler(Bound(db)).Register(new Registry(dispatcher));

        var (_, _, error) = await dispatcher.InvokeAsync("exec-sql-script", JsonDocument.Parse(json).RootElement, CancellationToken.None);

        error!.Message.Should().Contain("statements must be a list of SQL statements");
        error.ClientCaused.Should().BeTrue();
    }

    private sealed class Registry(BridgeDispatcher dispatcher) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => dispatcher.Register(kind, handler);
    }
}
