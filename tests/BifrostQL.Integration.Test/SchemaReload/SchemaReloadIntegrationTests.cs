using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.SchemaReload;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReload;

/// <summary>
/// A real migration against PostgreSQL and SQL Server, reloaded without a restart: an added
/// column reaches GraphQL after the reload and not before, and a dropped one leaves
/// <c>_dbSchema</c>. On PostgreSQL, <c>NOTIFY</c> on the <c>schema-reload-channel</c> reloads
/// every listening host, and after its listening connection is killed the host reconnects and
/// reloads once, catching a migration it was never notified of.
/// </summary>
public sealed class SchemaReloadIntegrationTests
{
    private const string Channel = "bifrost_schema";

    [SkippableTheory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.SqlServer)]
    public async Task A_migration_reaches_graphql_after_a_reload(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var host = await ReloadHost.StartAsync(engine, "schema reload migration",
            new[] { ":root { policy-admin-role: admin }" });

        using (var before = await host.QueryAsync("{ items { data { id extra } } }"))
            before.RootElement.TryGetProperty("errors", out _).Should().BeTrue("control: no such column yet");

        await host.Database.ExecuteAsync("ALTER TABLE items ADD extra VARCHAR(20) NULL");
        await host.Database.ExecuteAsync("UPDATE items SET extra = 'added'");
        using (var stale = await host.QueryAsync("{ items { data { id extra } } }"))
            stale.RootElement.TryGetProperty("errors", out _).Should().BeTrue("no reload yet");

        var (status, body) = await host.ReloadAsync();
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("changed").GetBoolean().Should().BeTrue();
        using (var after = await host.QueryAsync("{ items { data { id extra } } }"))
        {
            ReloadHost.AssertNoErrors(after);
            after.RootElement.GetProperty("data").GetProperty("items").GetProperty("data")[0]
                .GetProperty("extra").GetString().Should().Be("added");
        }
        (await host.DbSchemaColumnsAsync()).Should().Contain("extra");

        await host.Database.ExecuteAsync("ALTER TABLE items DROP COLUMN extra");
        (status, body) = await host.ReloadAsync();
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        (await host.DbSchemaColumnsAsync()).Should().NotContain("extra").And.Contain("name");
        using var gone = await host.QueryAsync("{ items { data { id extra } } }");
        gone.RootElement.TryGetProperty("errors", out _).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Notify_reloads_and_a_killed_listener_reconnects_and_catches_up()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var host = await ReloadHost.StartAsync(TestEngine.Postgres, "schema reload notify",
            new[] { $":root {{ schema-reload-channel: {Channel} }}" },
            services => services.AddSingleton(new BifrostSchemaReloadOptions
            {
                MinInterval = TimeSpan.Zero,
                ReconnectInitialDelay = TimeSpan.FromMilliseconds(200),
                ReconnectMaxDelay = TimeSpan.FromSeconds(1),
                // No keep-alive ping in the test's lifetime, so the listener's last statement in
                // pg_stat_activity stays its LISTEN (WaitForListenerAsync reads it). A killed
                // backend still fails the listen at once: the server sends the termination.
                ListenerKeepAlive = TimeSpan.FromMinutes(10),
            }));
        using (var first = await host.QueryAsync("{ items { data { id } } }"))
            ReloadHost.AssertNoErrors(first);
        var firstPid = await WaitForListenerAsync(host, previousPid: null);

        await host.Database.ExecuteAsync("ALTER TABLE items ADD notified VARCHAR(20) NULL");
        await host.Database.ExecuteAsync($"NOTIFY {Channel}");
        await WaitForColumnAsync(host, "notified");

        // Kill the listening connection, then migrate with no NOTIFY: only the reconnect's own
        // catch-up reload can surface the column.
        await host.Database.ExecuteAsync($"SELECT pg_terminate_backend({firstPid})");
        await host.Database.ExecuteAsync("ALTER TABLE items ADD missed VARCHAR(20) NULL");
        var secondPid = await WaitForListenerAsync(host, previousPid: firstPid);
        secondPid.Should().NotBe(firstPid);
        await WaitForColumnAsync(host, "missed");
    }

    /// <summary>
    /// The pid of the listener's connection once its LISTEN has run. The application name is
    /// set at connect, before LISTEN, so the connection alone does not mean a NOTIFY would be
    /// heard: wait until its last statement is the LISTEN and it has finished (idle).
    /// </summary>
    private static async Task<int> WaitForListenerAsync(ReloadHost host, int? previousPid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            await using (var conn = new NpgsqlConnection(host.Database.ConnectionString))
            {
                await conn.OpenAsync(timeout.Token);
                await using var cmd = new NpgsqlCommand(
                    "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND application_name = @app"
                    + " AND state = 'idle' AND query LIKE 'LISTEN %'", conn);
                cmd.Parameters.AddWithValue("app", PostgresNotificationListener.ApplicationName);
                var pid = await cmd.ExecuteScalarAsync(timeout.Token);
                if (pid is int found && found != previousPid)
                    return found;
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task WaitForColumnAsync(ReloadHost host, string column)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!(await host.DbSchemaColumnsAsync()).Contains(column))
            await Task.Delay(50, timeout.Token);
    }

    /// <summary>A scratch database with one table behind <c>AddBifrostQL</c> and the reload trigger.</summary>
    private sealed class ReloadHost : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly HttpClient _client;

        private ReloadHost(TestDatabase database, IHost host)
        {
            Database = database;
            _host = host;
            _client = host.GetTestClient();
        }

        public TestDatabase Database { get; }

        public static async Task<ReloadHost> StartAsync(
            TestEngine engine, string purpose, IReadOnlyList<string> metadata, Action<IServiceCollection>? services = null)
        {
            var database = await TestDatabases.CreateAsync(engine, purpose);
            await database.ExecuteAsync("CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(20) NOT NULL)");
            await database.ExecuteAsync("INSERT INTO items (id, name) VALUES (1, 'first')");

            var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
            for (var i = 0; i < metadata.Count; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(collection =>
                {
                    collection.AddRouting();
                    services?.Invoke(collection);
                    collection.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(database.ConnectionString)
                        .BindProvider(engine == TestEngine.Postgres ? "postgres" : "sqlserver"));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                            {
                                new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                                new Claim(ClaimTypes.Role, "admin"),
                            }, "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                    app.UseBifrostSchemaReload();
                });
            }).StartAsync();
            return new ReloadHost(database, host);
        }

        public async Task<JsonDocument> QueryAsync(string query)
        {
            using var response = await _client.PostAsync("/graphql",
                new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"));
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        /// <summary>Calls the trigger as an admin.</summary>
        public async Task<(HttpStatusCode Status, JsonDocument Body)> ReloadAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/_schema-reload")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Test-User", "ops");
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()));
        }

        public async Task<IReadOnlyList<string>> DbSchemaColumnsAsync()
        {
            using var reply = await QueryAsync("{ _dbSchema(graphQlName: \"items\") { columns { dbName } } }");
            AssertNoErrors(reply);
            return reply.RootElement.GetProperty("data").GetProperty("_dbSchema")[0].GetProperty("columns")
                .EnumerateArray().Select(c => c.GetProperty("dbName").GetString()!).ToList();
        }

        public static void AssertNoErrors(JsonDocument reply)
        {
            if (reply.RootElement.TryGetProperty("errors", out _))
                throw new Xunit.Sdk.XunitException("Expected no errors: " + reply.RootElement.GetRawText());
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await Database.DisposeAsync();
        }
    }
}
