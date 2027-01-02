using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The after-commit audit row takes the caller's user id and tenant as the type of its column. A user id of
/// digits used to be written as a number whatever the column was, so a text column lost its leading zeros or
/// refused the row, which left a committed transition with no audit row.
/// </summary>
public sealed class StateAuditActorTypeTests
{
    private const string Uuid = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

    public static TheoryData<string, string, bool> Columns()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var engine in new[] { "sqlite", "postgres", "sqlserver", "mysql" })
            foreach (var kind in new[] { "text", "number", "uuid" })
                foreach (var served in new[] { false, true })
                    data.Add(engine, kind, served);
        return data;
    }

    /// <summary>A hidden audit table is written by an intent, one a rule opens (served) by a GraphQL document.</summary>
    [Theory]
    [MemberData(nameof(Columns))]
    public async Task TheAuditRow_TakesTheTypeOfItsColumn(string engine, string kind, bool served)
    {
        var type = TypeOf(engine, kind);
        await using var host = await Host.StartAsync(engine, Tables(engine, type, type),
            schema => served ? [Machine(schema), $"{schema}.audit_log {{ policy-actions: read }}"] : [Machine(schema)]);

        var id = 0;
        foreach (var user in new[] { "42", "007", Uuid, null })
        {
            id++;
            await host.TransitionAsync(id, user, tenant: user);

            (await host.ScalarAsync($"SELECT status FROM tickets WHERE id = {id}")).Should().Be("closed", "the transition is committed either way");
            var where = $"FROM audit_log WHERE entity_id = '{{\"id\":{id}}}'";
            var rows = await host.ScalarAsync($"SELECT COUNT(*) {where}");
            // MySQL has no uuid type: its CHAR(36) is text.
            var expected = (engine == "mysql" && kind == "uuid" ? "text" : kind, user) switch
            {
                ("text", _) => user ?? "anonymous",
                ("number", "42") => "42",
                ("number", "007") => "7",
                ("uuid", Uuid) => Uuid,
                _ => null,
            };
            if (expected is null)
            {
                rows.Should().Be("0");
                var error = host.AuditErrors().Should().ContainSingle($"'{user}' does not fit").Subject;
                error.Should().Contain("'actor_user_id'").And.Contain($"'{host.Schema}.audit_log'");
                error.Should().NotContain(user ?? "anonymous", "the log names the column, not the caller's value");
            }
            else
            {
                host.AuditErrors().Should().BeEmpty($"'{user}' fits");
                rows.Should().Be("1");
                (await host.ScalarAsync($"SELECT {Text(engine, "actor_user_id")} {where}"))!.ToLowerInvariant().Should().Be(expected);
                (await host.ScalarAsync($"SELECT {Text(engine, "tenant_id")} {where}"))?.ToLowerInvariant().Should().Be(user is null ? null : expected);
            }
            host.ClearLog();
        }
    }

    [Fact]
    public async Task ATenantThatDoesNotFit_IsALoggedError_NamingItsColumn()
    {
        await using var host = await Host.StartAsync("sqlite", Tables("sqlite", "TEXT", "INTEGER"), schema => [Machine(schema)]);

        await host.TransitionAsync(1, "ana", tenant: "acme");

        (await host.ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("closed");
        (await host.ScalarAsync("SELECT COUNT(*) FROM audit_log")).Should().Be("0");
        host.AuditErrors().Should().ContainSingle().Which.Should().Contain("'tenant_id'").And.Contain("'main.audit_log'").And.NotContain("acme");
    }

    /// <summary>SQLite stores 64 bits in an INTEGER and a declared UUID as the text it is given.</summary>
    [Theory]
    [InlineData("INTEGER", "5000000000")]
    [InlineData("UUID", "3F2504E0-4F89-41D3-9A0C-0305E82C3301")]
    [InlineData("UUID", Uuid)]
    public async Task ASqliteColumn_KeepsWhatItCanHold(string type, string user)
    {
        await using var host = await Host.StartAsync("sqlite", Tables("sqlite", type, "TEXT"), schema => [Machine(schema)]);

        await host.TransitionAsync(1, user);

        host.AuditErrors().Should().BeEmpty();
        (await host.ScalarAsync("SELECT actor_user_id FROM audit_log")).Should().Be(user);
    }

    /// <summary>The tables, the rule and the mutation of the state machine guide, as the guide shows them.</summary>
    [Theory]
    [InlineData("ana")]
    [InlineData("007")]
    public async Task TheGuidesExample_WritesItsAuditRow(string user)
    {
        await using var host = await Host.StartAsync("sqlserver",
            [
                "CREATE TABLE customers (id INT IDENTITY PRIMARY KEY, name NVARCHAR(100) NOT NULL); INSERT INTO customers (name) VALUES ('a'), ('b'), ('c');",
                """
                CREATE TABLE dbo.invoices (
                  id INT IDENTITY PRIMARY KEY,
                  customer_id INT NOT NULL REFERENCES customers(id),
                  number NVARCHAR(20) NOT NULL,
                  total DECIMAL(10,2) NOT NULL,
                  status NVARCHAR(20) NOT NULL DEFAULT 'draft'
                );

                INSERT INTO dbo.invoices (customer_id, number, total, status) VALUES
                  (1, 'INV-1001', 313.00, 'paid'),
                  (2, 'INV-1002', 64.50, 'sent'),
                  (3, 'INV-1003', 32.00, 'sent'),
                  (1, 'INV-1004', 249.00, 'draft');
                """,
                """
                CREATE TABLE audit_log (
                    audit_id      INT IDENTITY PRIMARY KEY,
                    tenant_id     INT NULL,
                    actor_user_id NVARCHAR(100) NULL,
                    action        NVARCHAR(200) NOT NULL,
                    entity_type   NVARCHAR(200) NOT NULL,
                    entity_id     NVARCHAR(200) NOT NULL,
                    summary       NVARCHAR(400) NULL,
                    created_at    DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
                );
                """,
            ],
            _ => ["dbo.invoices { state-column: status; initial-state: draft; states: draft,sent,paid,void; transitions: draft->sent[sales,accounts]@invoice.sent|sent->paid[accounts]@invoice.paid|draft->void[accounts]@invoice.voided|sent->void[accounts]@invoice.voided }"]);

        await host.PostAsync("""mutation { invoices(update: { id: 3, status: "paid" }) }""", user, role: "accounts");

        host.AuditErrors().Should().BeEmpty();
        (await host.ScalarAsync("SELECT CONCAT_WS(' ', action, entity_type, entity_id, actor_user_id, summary) FROM audit_log"))
            .Should().Be($$"""dbo.invoices.sent->paid dbo.invoices {"id":3} {{user}} invoice.paid""");
    }

    private static string Machine(string schema)
        => $"{schema}.tickets {{ state-column: status; initial-state: open; states: open,closed; transitions: open->closed }}";

    private static string TypeOf(string engine, string kind) => (engine, kind) switch
    {
        ("sqlite", "text") => "TEXT",
        ("sqlserver", "text") => "NVARCHAR(100)",
        (_, "text") => "VARCHAR(100)",
        ("sqlite", "number") => "INTEGER",
        (_, "number") => "INT",
        ("sqlserver", _) => "UNIQUEIDENTIFIER",
        ("mysql", _) => "CHAR(36)",
        _ => "UUID",
    };

    /// <summary>The column as text in the database, before a driver gives it a type of its own.</summary>
    private static string Text(string engine, string column)
        => $"CAST({column} AS {engine switch { "mysql" => "CHAR(100)", "sqlserver" => "NVARCHAR(100)", _ => "TEXT" }})";

    private static string[] Tables(string engine, string actorType, string tenantType)
    {
        var key = engine switch
        {
            "sqlite" => "INTEGER PRIMARY KEY",
            "postgres" => "SERIAL PRIMARY KEY",
            "mysql" => "INT AUTO_INCREMENT PRIMARY KEY",
            _ => "INT IDENTITY PRIMARY KEY",
        };
        var time = engine switch { "sqlserver" => "DATETIME2", "mysql" => "DATETIME", _ => "TIMESTAMP" };
        return
        [
            "CREATE TABLE tickets (id INT PRIMARY KEY, status VARCHAR(20) NOT NULL)",
            "INSERT INTO tickets (id, status) VALUES (1, 'open'), (2, 'open'), (3, 'open'), (4, 'open')",
            $"""
             CREATE TABLE audit_log (audit_id {key}, tenant_id {tenantType} NULL, actor_user_id {actorType} NULL,
                 action VARCHAR(200) NOT NULL, entity_type VARCHAR(200) NOT NULL, entity_id VARCHAR(200) NOT NULL,
                 summary VARCHAR(200) NULL, created_at {time} NOT NULL)
             """,
        ];
    }

    /// <summary>One engine's scratch database behind the production registrar, with the caller in request headers.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly CapturingLoggerProvider _log = new();
        private TestDatabase? _database;
        private string? _file;
        private IHost _host = null!;

        /// <summary>The schema name BifrostQL gives the engine's default schema.</summary>
        public string Schema { get; private set; } = "";

        public static async Task<Host> StartAsync(string engine, IReadOnlyList<string> statements, Func<string, string[]> metadata)
        {
            TestEngine? server = engine switch
            {
                "postgres" => TestEngine.Postgres,
                "sqlserver" => TestEngine.SqlServer,
                "mysql" => TestEngine.MySql,
                _ => null,
            };
            if (server is { } configured)
                Assert.SkipUnless(TestDatabases.IsConfigured(configured), TestDatabases.NotConfiguredReason(configured));

            var host = new Host();
            if (server is { } created)
                host._database = await TestDatabases.CreateAsync(created, "state_audit_actor");
            else
                host._file = Path.Combine(Path.GetTempPath(), $"state-audit-actor-{Guid.NewGuid():N}.db");
            host.Schema = engine switch { "postgres" => "public", "sqlserver" => "dbo", "mysql" => host._database!.Name, _ => "main" };

            foreach (var statement in statements)
                await host.ScalarAsync(statement);

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
            var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
            foreach (var (rule, index) in metadata(host.Schema).Select((rule, index) => (rule, index)))
                settings[$"Bifrost:Metadata:{index}"] = rule;
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            host._host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<ILoggerProvider>(host._log);
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(host.ConnectionString)
                        .BindProvider(engine));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        var claims = new List<Claim>();
                        foreach (var type in new[] { ClaimTypes.NameIdentifier, ClaimTypes.Role, LocalAuthClaims.Tenant })
                            if (context.Request.Headers.TryGetValue(HeaderOf(type), out var value))
                                claims.Add(new Claim(type, value.ToString()));
                        if (claims.Count > 0)
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
            return host;
        }

        private string ConnectionString => _database?.ConnectionString ?? $"Data Source={_file};Pooling=False";

        private static string HeaderOf(string claimType) => "X-Test-" + claimType[(claimType.LastIndexOfAny(['/', ':']) + 1)..];

        public Task TransitionAsync(int id, string? user, string? tenant = null)
            => PostAsync($$"""mutation { tickets(update: { id: {{id}}, status: "closed" }) }""", user, tenant: tenant);

        /// <summary>Posts a mutation that must succeed.</summary>
        public async Task PostAsync(string query, string? user, string? role = null, string? tenant = null)
        {
            using var client = _host.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
            };
            foreach (var (type, value) in new[] { (ClaimTypes.NameIdentifier, user), (ClaimTypes.Role, role), (LocalAuthClaims.Tenant, tenant) })
                if (value is not null)
                    request.Headers.Add(HeaderOf(type), value);
            using var response = await client.SendAsync(request);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("\"errors\"");
        }

        public IReadOnlyList<string> AuditErrors()
            => _log.Lines.Where(l => l.Level == LogLevel.Error && l.Message.Contains(nameof(StateTransitionAuditObserver))).Select(l => l.Message).ToList();

        public void ClearLog() => _log.Lines.Clear();

        /// <summary>The one value <paramref name="sql"/> returns, as text, read past the server.</summary>
        public async Task<string?> ScalarAsync(string sql)
        {
            await using DbConnection connection = _database?.CreateConnection() ?? new SqliteConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync() is { } value and not DBNull ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            if (_database is not null)
                await _database.DisposeAsync();
            if (_file is not null)
                File.Delete(_file);
        }
    }
}
