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

    /// <summary>Runs <paramref name="statements"/> as one press of Run does.</summary>
    private static async Task RunAsync(Db db, params string[] statements)
    {
        var state = new ConnectionState();
        state.SetInitial(db.ConnectionString, db.Provider);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        HttpBridgeEndpoint.Map(app, state);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            // SqlConsole.tsx: one exec-sql per statement, stopping at the first the database refuses.
            foreach (var sql in statements)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/_bridge/exec-sql") { Content = JsonContent.Create(new { sql }) };
                request.Headers.Add(HttpBridgeEndpoint.BridgeHeaderName, HttpBridgeEndpoint.BridgeHeaderValue);
                using var response = await client.SendAsync(request);
                TestContext.Current.TestOutputHelper?.WriteLine($"{sql} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
                if (!response.IsSuccessStatusCode) return;
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_rolled_back_transaction_changes_nothing(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1", "ROLLBACK");

        (await db.TotalAsync(1)).Should().Be(100);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_transaction_with_no_end_is_rolled_back_and_holds_no_lock(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1");

        // Another session's write goes through, on the value from before the run.
        await db.ScalarAsync("UPDATE orders SET total = total + 1 WHERE id = 1");
        (await db.TotalAsync(1)).Should().Be(101);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_error_in_the_middle_of_a_transaction_undoes_what_came_before_it(BifrostDbProvider provider)
    {
        await using var db = await OrdersAsync(provider);

        await RunAsync(db, db.Begin, "UPDATE orders SET total = 0 WHERE id = 1",
            "INSERT INTO orders VALUES (2, 0)", "UPDATE orders SET total = 0 WHERE id = 2", "COMMIT");

        (await db.TotalAsync(1)).Should().Be(100);
        (await db.TotalAsync(2)).Should().Be(200);
    }
}
