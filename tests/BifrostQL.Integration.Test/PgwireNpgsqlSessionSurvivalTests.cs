using System.Data;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BifrostQL.Core.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Pgwire;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Every statement error pgwire answers while it keeps the session must leave a real Npgsql
/// client's connection open. Npgsql breaks its side of the connection on SQLSTATE classes 53,
/// 58, F0 and XX, on 57P01-57P03, and on exactly 08P01 after startup
/// (<c>PostgresErrorCodes.IsCriticalFailure(e, clusterError: false)</c> in
/// <c>NpgsqlConnector.ReadMessageLong</c>, Npgsql 10.0.4), and every later command then fails
/// with "Connection is not open". So a code from those classes on an error the server survives
/// costs the client its session anyway. Each fact drives one condition through a real Npgsql
/// client against a pgwire front door over a real PostgreSQL database, then runs another
/// statement on the same connection.
/// </summary>
public sealed class PgwireNpgsqlSessionSurvivalTests
{
    private const string Endpoint = "/graphql";
    private const string User = "probe";
    private const string Password = "probe-pass";

    private const string Ddl =
        """
        CREATE TABLE items (id INTEGER PRIMARY KEY, tag UUID NOT NULL, name TEXT NOT NULL);
        INSERT INTO items (id, tag, name) VALUES
            (1, '00000000-0000-0000-0000-000000000001', 'ash'),
            (2, '00000000-0000-0000-0000-000000000002', 'brim');
        """;

    /// <summary>A follow-up read that must succeed on the connection that saw the error.</summary>
    private static async Task AssertSessionStillServes(NpgsqlConnection conn, PostgresException thrown, Func<string> clientLog)
    {
        conn.FullState.Should().Be(ConnectionState.Open,
            $"a statement error must not break the session. Thrown: {thrown.Severity} {thrown.SqlState} {thrown.MessageText}. Npgsql log:{Environment.NewLine}{clientLog()}");
        var rows = await QueryAsync(conn, "SELECT id, name FROM items ORDER BY id");
        rows.Select(r => r["name"]).Should().Equal("ash", "brim");
    }

    [SkippableFact]
    public async Task A_prepared_statement_over_the_count_cap_leaves_the_session_usable()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var host = await Host.StartAsync("pgwire npgsql statement cap", o => o.MaxPreparedStatements = 2);
        await using var client = await host.ConnectAsync();

        // Control: two named statements fit the cap and run.
        await using var first = Command("SELECT id FROM items", client.Connection);
        await first.PrepareAsync();
        await using var second = Command("SELECT name FROM items", client.Connection);
        await second.PrepareAsync();
        (await ReadAsync(second)).Should().HaveCount(2);

        await using var third = Command("SELECT id, name FROM items", client.Connection);
        var thrown = (await FluentActions.Awaiting(() => third.PrepareAsync()).Should().ThrowAsync<PostgresException>()).Which;

        // The bug's own signature first: Npgsql broke the connection on the code.
        await AssertSessionStillServes(client.Connection, thrown, client.Log);
        thrown.MessageText.Should().Be("too many prepared statements for this session (maximum 2); close some with Close('S').");
        thrown.SqlState.Should().Be("54000");
    }

    [SkippableFact]
    public async Task A_prepared_statement_over_the_byte_cap_leaves_the_session_usable()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var host = await Host.StartAsync("pgwire npgsql statement bytes", o => o.MaxSessionStatementBytes = 64 * 1024);
        await using var client = await host.ConnectAsync();

        // Control: a small named statement fits the byte budget.
        await using var small = Command("SELECT id FROM items", client.Connection);
        await small.PrepareAsync();

        // 40000 padding characters hold 80000 bytes of UTF-16 text: over the 64 KiB budget alone.
        await using var big = Command("SELECT id FROM items" + new string(' ', 40_000), client.Connection);
        var thrown = (await FluentActions.Awaiting(() => big.PrepareAsync()).Should().ThrowAsync<PostgresException>()).Which;

        // The bug's own signature first: Npgsql broke the connection on the code.
        await AssertSessionStillServes(client.Connection, thrown, client.Log);
        thrown.MessageText.Should().Be("prepared statements for this session would retain more than 65536 bytes; close some with Close('S').");
        thrown.SqlState.Should().Be("54000");
    }

    [SkippableFact]
    public async Task A_statement_over_the_portal_byte_cap_leaves_the_session_usable()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var host = await Host.StartAsync("pgwire npgsql portal bytes", o => o.MaxSessionPortalBytes = 64 * 1024);
        await using var client = await host.ConnectAsync();

        // The unnamed statement is exempt from the statement budget, but the portal Npgsql binds
        // from it pins the statement and is charged for it: over the 64 KiB portal budget.
        var thrown = (await FluentActions.Awaiting(() => QueryAsync(client.Connection, "SELECT id FROM items" + new string(' ', 40_000)))
            .Should().ThrowAsync<PostgresException>()).Which;

        // The bug's own signature first: Npgsql broke the connection on the code.
        await AssertSessionStillServes(client.Connection, thrown, client.Log);
        thrown.MessageText.Should().Be(
            "bound portals for this session would retain more than 65536 bytes of parameters and SQL; close portals with Close('P') or end the batch with Sync.");
        thrown.SqlState.Should().Be("54000");
    }

    [SkippableFact]
    public async Task A_statement_the_database_times_out_leaves_the_session_usable()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        // The server's own database sessions run with statement_timeout at 3 s; the schema load
        // and the reads below finish well inside it.
        await using var host = await Host.StartAsync("pgwire npgsql statement timeout", configure: null, statementTimeoutMs: 3000);
        await using var client = await host.ConnectAsync();
        (await QueryAsync(client.Connection, "SELECT id FROM items")).Should().HaveCount(2);

        PostgresException thrown;
        // A second connection holds the table's lock, so the read waits past the timeout.
        await using (var holder = new NpgsqlConnection(host.Database.ConnectionString))
        {
            await holder.OpenAsync();
            await using var tx = await holder.BeginTransactionAsync();
            await using (var lockCmd = new NpgsqlCommand("LOCK TABLE items IN ACCESS EXCLUSIVE MODE", holder, tx))
                await lockCmd.ExecuteNonQueryAsync();

            thrown = (await FluentActions.Awaiting(() => QueryAsync(client.Connection, "SELECT id, name FROM items"))
                .Should().ThrowAsync<PostgresException>()).Which;
            await tx.RollbackAsync();
        }

        // The bug's own signature first: Npgsql broke the connection on the code.
        await AssertSessionStillServes(client.Connection, thrown, client.Log);
        thrown.MessageText.Should().Be("canceling statement due to statement timeout");
        thrown.SqlState.Should().Be("57014", "the database cancelled the statement at its time limit: query_canceled");
    }

    [SkippableFact]
    public async Task A_value_the_database_cannot_read_as_its_column_type_leaves_the_session_usable()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var host = await Host.StartAsync("pgwire npgsql invalid value");
        await using var client = await host.ConnectAsync();

        var thrown = (await FluentActions.Awaiting(() => QueryAsync(client.Connection, "SELECT id FROM items WHERE tag = 'not-a-uuid'"))
            .Should().ThrowAsync<PostgresException>()).Which;

        // The bug's own signature first: Npgsql broke the connection on the code.
        await AssertSessionStillServes(client.Connection, thrown, client.Log);
        thrown.MessageText.Should().Be("a value could not be read as its column's type.");
        thrown.MessageText.Should().NotContain("not-a-uuid", "the rejected value never crosses the wire");
        thrown.SqlState.Should().Be("22000", "a value the column cannot hold is a data exception");
    }

    // ------------------------------------------------------------------ client

    private static NpgsqlCommand Command(string sql, NpgsqlConnection conn)
        => new(sql, conn) { AllResultTypesAreUnknown = true };

    private static async Task<List<Dictionary<string, object?>>> ReadAsync(NpgsqlCommand cmd)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static async Task<List<Dictionary<string, object?>>> QueryAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = Command(sql, conn);
        return await ReadAsync(cmd);
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly Microsoft.Extensions.Logging.Testing.FakeLogCollector _logs = new();
        private readonly ILoggerFactory _loggerFactory;

        public NpgsqlConnection Connection { get; }

        public Client(int port)
        {
            _loggerFactory = LoggerFactory.Create(b => b
                .SetMinimumLevel(LogLevel.Trace)
                .AddProvider(new Microsoft.Extensions.Logging.Testing.FakeLoggerProvider(_logs)));
            var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = port,
                Username = User,
                Password = Password,
                Database = "probe",
                SslMode = SslMode.Require,
                Pooling = false,
                Timeout = 15,
                CommandTimeout = 30,
            }.ConnectionString);
            builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
            builder.UseLoggerFactory(_loggerFactory);
            Connection = builder.Build().CreateConnection();
        }

        public string Log() => string.Join(Environment.NewLine, _logs.GetSnapshot()
            .Select(r => $"[{r.Level}] {r.Category}: {r.Message} :: {r.Exception}"));

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            _loggerFactory.Dispose();
        }
    }

    // ------------------------------------------------------------------ host

    /// <summary>A Kestrel host with only the pgwire front door, over a fresh PostgreSQL database.</summary>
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

        public TestDatabase Database { get; }
        public int PgPort { get; }

        private Host(TestDatabase database, WebApplication app, int pgPort)
        {
            Database = database;
            _app = app;
            PgPort = pgPort;
        }

        public async Task<Client> ConnectAsync()
        {
            var client = new Client(PgPort);
            await client.Connection.OpenAsync();
            return client;
        }

        public static async Task<Host> StartAsync(string purpose, Action<PgWireOptions>? configure = null, int? statementTimeoutMs = null)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.Postgres, purpose);
            try
            {
                await database.ExecuteAsync(Ddl);
                var server = new NpgsqlConnectionStringBuilder(database.ConnectionString);
#pragma warning disable CS0618 // BifrostQL's Postgres factory takes a connection string.
                server.ServerCompatibilityMode = ServerCompatibilityMode.NoTypeLoading;
#pragma warning restore CS0618
                if (statementTimeoutMs is { } ms)
                    server.Options = $"-c statement_timeout={ms}";
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                return await LoopbackPort.StartWithRetryAsync(() => StartOnceAsync(database, server.ConnectionString, configure));
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        private static async Task<Host> StartOnceAsync(TestDatabase database, string serverConnectionString, Action<PgWireOptions>? configure)
        {
            var pgPort = LoopbackPort.Probe();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = Endpoint,
            }).Build();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("Bifrost"))
                .BindConnectionString(serverConnectionString)
                .BindProvider("postgres"));
            builder.Services.AddSingleton<IPgCredentialStore>(new Credentials());
            builder.Services.AddBifrostPgwire(o =>
            {
                o.Port = pgPort;
                o.Endpoint = Endpoint;
                o.ServerCertificate = Certificate.Value;
                configure?.Invoke(o);
            });

            var app = builder.Build();
            app.UseBifrostQL();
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

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            await Database.DisposeAsync();
        }

        private sealed class Credentials : IPgCredentialStore
        {
            private readonly PgLogin _login = new(PgScramVerifier.Derive(Password),
                new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, User) }, "probe")));

            public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
                => Task.FromResult(username == User ? _login : null);
        }
    }
}
