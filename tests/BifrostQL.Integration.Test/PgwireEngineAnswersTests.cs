using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What a real Npgsql client reads from the pgwire front door over each backing engine, where the
/// answer depends on the engine: the SQL a join becomes, the schema the tables live in, and the
/// database's own error for a value it cannot read.
/// </summary>
public sealed class PgwireEngineAnswersTests
{
    private const string Endpoint = "/graphql";
    private const string User = "west";
    private const string Password = "probe-pass";

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public async Task An_inner_join_drops_the_rows_whose_joined_row_is_hidden(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var host = await Host.StartAsync(engine, "pgwire inner join");
        await using var conn = await host.ConnectAsync();

        const string join = "SELECT i.id, o.region, o.total FROM order_items i INNER JOIN orders o ON i.order_id = o.id ORDER BY i.id";

        // Items 2 and 4 belong to the other region's order, item 5 to none.
        (await QueryAsync(conn, join)).Should().Equal("1|west|10.50", "3|west|30.00", "6|west|30.00");
        (await QueryAsync(conn, join + " LIMIT 2")).Should().Equal("1|west|10.50", "3|west|30.00");
        (await QueryAsync(conn, join + " LIMIT 2 OFFSET 2")).Should().Equal("6|west|30.00");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public async Task The_current_schema_is_the_one_the_tables_are_in(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var host = await Host.StartAsync(engine, "pgwire current schema");
        await using var conn = await host.ConnectAsync();

        var schema = (await QueryAsync(conn, "SELECT current_schema()")).Should().ContainSingle().Subject;

        (await QueryAsync(conn, "SELECT table_schema FROM information_schema.tables WHERE table_name = 'orders'")).Should().Equal(schema);
        (await QueryAsync(conn, $"SELECT id FROM {schema}.orders WHERE id = 1")).Should().Equal("1");
    }

    public static TheoryData<TestEngine, string, string> BadValues()
    {
        var data = new TheoryData<TestEngine, string, string>();
        foreach (var engine in new[] { TestEngine.SqlServer, TestEngine.Postgres })
        {
            data.Add(engine, "id", "notavalue");
            data.Add(engine, "id", "99999999999999");
            data.Add(engine, "total", "notavalue");
            data.Add(engine, "tag", "notavalue");
            data.Add(engine, "placed_at", "notavalue");
            data.Add(engine, "placed_at", "2026-13-45");
        }
        // MySQL compares a number with text by reading what it can, so only a date is refused.
        data.Add(TestEngine.MySql, "placed_at", "notavalue");
        data.Add(TestEngine.MySql, "placed_at", "2026-13-45");
        return data;
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public async Task A_value_its_column_cannot_hold_is_a_data_exception(TestEngine engine, string column, string value)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var host = await Host.StartAsync(engine, "pgwire bad value");
        await using var conn = await host.ConnectAsync();

        foreach (var (sql, parameter) in new[]
                 {
                     ($"SELECT id FROM orders WHERE {column} = '{value}'", null),
                     ($"SELECT id FROM orders WHERE {column} > $1", value),
                 })
        {
            var refused = (await FluentActions.Awaiting(() => QueryAsync(conn, sql, parameter))
                .Should().ThrowAsync<PostgresException>(sql)).Which;

            refused.SqlState.Should().Be("22000", sql);
            refused.MessageText.Should().Be("a value could not be read as its column's type.");
            refused.ToString().Should().NotContain(value).And.NotContain("onversion failed");
        }

        (await QueryAsync(conn, "SELECT id FROM orders WHERE id = 1")).Should().Equal("1");
    }

    // ------------------------------------------------------------------ client

    private static async Task<List<string>> QueryAsync(NpgsqlConnection conn, string sql, string? parameter = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn) { AllResultTypesAreUnknown = true };
        if (parameter is not null)
            cmd.Parameters.Add(new NpgsqlParameter { Value = parameter, NpgsqlDbType = NpgsqlDbType.Unknown });
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetString(i))));
        return rows;
    }

    // ------------------------------------------------------------------ host

    /// <summary>A Kestrel host with the pgwire front door over a fresh database of one engine, signed in as region west.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private static readonly Lazy<X509Certificate2> Certificate = new(() =>
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        });

        private readonly WebApplication _app;
        private readonly int _pgPort;
        private readonly TestDatabase _database;

        private Host(TestDatabase database, WebApplication app, int pgPort)
        {
            _database = database;
            _app = app;
            _pgPort = pgPort;
        }

        private static string[] Ddl(TestEngine engine)
        {
            var (time, uuid) = engine switch
            {
                TestEngine.SqlServer => ("DATETIME2", "UNIQUEIDENTIFIER"),
                TestEngine.Postgres => ("TIMESTAMP", "UUID"),
                _ => ("DATETIME", "CHAR(36)"),
            };
            return new[]
            {
                $"CREATE TABLE orders (id INT PRIMARY KEY, region VARCHAR(20) NOT NULL, placed_at {time} NOT NULL, total DECIMAL(10,2) NOT NULL, tag {uuid} NOT NULL)",
                "CREATE TABLE order_items (id INT PRIMARY KEY, order_id INT NULL, CONSTRAINT fk_items_order FOREIGN KEY (order_id) REFERENCES orders (id))",
                """
                INSERT INTO orders (id, region, placed_at, total, tag) VALUES
                    (1, 'west', '2026-12-01 09:15:00', 10.50, '00000000-0000-0000-0000-000000000001'),
                    (2, 'east', '2026-12-02 09:15:00', 20.00, '00000000-0000-0000-0000-000000000002'),
                    (3, 'west', '2026-12-03 09:15:00', 30.00, '00000000-0000-0000-0000-000000000003')
                """,
                "INSERT INTO order_items (id, order_id) VALUES (1, 1), (2, 2), (3, 3), (4, 2), (5, NULL), (6, 3)",
            };
        }

        public static async Task<Host> StartAsync(TestEngine engine, string purpose)
        {
            var database = await TestDatabases.CreateAsync(engine, purpose);
            try
            {
                foreach (var sql in Ddl(engine))
                    await database.ExecuteAsync(sql);
                DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
                return await LoopbackPort.StartWithRetryAsync(() => StartOnceAsync(engine, database));
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        private static async Task<Host> StartOnceAsync(TestEngine engine, TestDatabase database)
        {
            var pgPort = LoopbackPort.Probe();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.ConnectionString = database.ConnectionString;
                e.Provider = engine switch
                {
                    TestEngine.SqlServer => "sqlserver",
                    TestEngine.Postgres => "postgres",
                    _ => "mysql",
                };
                e.Path = Endpoint;
                e.Metadata = new[] { "*.orders { tenant-filter: region }" };
                e.DisableAuth = true;
            }));
            builder.Services.AddSingleton<IPgCredentialStore>(new Credentials());
            builder.Services.AddBifrostPgwire(o =>
            {
                o.Port = pgPort;
                o.Endpoint = Endpoint;
                o.ServerCertificate = Certificate.Value;
            });

            var app = builder.Build();
            app.UseBifrostEndpoints();
            try
            {
                await app.StartAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
            return new Host(database, app, pgPort);
        }

        public async Task<NpgsqlConnection> ConnectAsync()
        {
            var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = _pgPort,
                Username = User,
                Password = Password,
                Database = "bifrost",
                SslMode = SslMode.Require,
                Pooling = false,
                Timeout = 15,
                CommandTimeout = 30,
            }.ConnectionString);
            builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
            var conn = builder.Build().CreateConnection();
            await conn.OpenAsync();
            return conn;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            await _database.DisposeAsync();
        }

        private sealed class Credentials : IPgCredentialStore
        {
            private readonly PgLogin _login = new(PgScramVerifier.Derive(Password),
                new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, User),
                    new Claim(LocalAuthClaims.Tenant, "west"),
                }, "probe")));

            public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
                => Task.FromResult(username == User ? _login : null);
        }
    }
}
