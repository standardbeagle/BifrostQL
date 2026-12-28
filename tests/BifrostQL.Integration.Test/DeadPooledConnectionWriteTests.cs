using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Operations;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The database ends every session while its connection sits idle in the server's pool (a restart,
/// a failover, an operator's kill). The next write draws one of those dead connections and must
/// still be stored, once, whichever mutation form sends it.
/// </summary>
public abstract class DeadPooledConnectionWriteTestBase : IAsyncLifetime
{
    private const int PooledConnections = 3;

    private TestDatabase? _db;
    private IHost? _host;
    private HttpClient _client = null!;

    private readonly CountingTransformer _transformer = new();

    protected CountingHook Hook { get; } = new();
    protected virtual string ConnectionString => _db!.ConnectionString;

    protected abstract TestEngine Engine { get; }
    protected abstract BifrostDbProvider Provider { get; }
    protected abstract void RegisterFactory();
    protected abstract IDbConnFactory CreateFactory(string connectionString);
    /// <summary><see cref="ConnectionString"/> with pooling off, for the test's own statements.</summary>
    protected abstract string Unpooled { get; }
    protected abstract string OtherSessionsSql { get; }
    protected abstract string KillSql(string session);
    protected abstract string TimestampType { get; }
    protected virtual string ExtraDdl => "";

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(Engine)) return;
        _db = await TestDatabases.CreateAsync(Engine, "dead_pool");
        await _db.ExecuteAsync(
            $"""
            CREATE TABLE notes (id INT NOT NULL PRIMARY KEY, title VARCHAR(100) NOT NULL);
            CREATE TABLE note_lines (id INT NOT NULL PRIMARY KEY, note_id INT NOT NULL, body VARCHAR(100) NOT NULL,
                CONSTRAINT fk_lines_notes FOREIGN KEY (note_id) REFERENCES notes(id));
            CREATE TABLE operation_ids (
                tenant VARCHAR(100) NOT NULL, caller VARCHAR(100) NOT NULL,
                operation_id VARCHAR(100) NOT NULL, field_name VARCHAR(100) NOT NULL,
                table_name VARCHAR(100) NOT NULL, action VARCHAR(20) NOT NULL, target_key VARCHAR(500) NOT NULL,
                input_hash VARCHAR(100) NOT NULL, result VARCHAR(500) NULL, created_at {TimestampType} NOT NULL,
                PRIMARY KEY (tenant, caller, operation_id, field_name));
            INSERT INTO notes (id, title) VALUES (1, 'one'), (2, 'two');
            {ExtraDdl}
            """);

        var metadata = new[]
        {
            ":root { operation-id-store: operation_ids; operations: addNote }",
            "*.operation_ids { visibility: hidden }",
            "*.notes { operation-id: optional; filtered-update: enabled; bulk-batch-threshold: 3 }",
        };
        var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < metadata.Length; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        RegisterFactory();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IBeforeCommitMutationHook>(Hook);
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(ConnectionString)
                    .BindProvider(Provider.ToString())
                    .AddOperation<AddNote>()
                    .AddMutationTransformers(new IMutationTransformer[] { _transformer }));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u-1") }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
        // The model loads on the first request, on connections of its own.
        AssertNoErrors(await PostAsync("{ notes { data { id } } }"));
        Hook.Reset();
        _transformer.CallsPerRow.Clear();
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
        }
        if (_db is not null) await _db.DisposeAsync();
    }

    public static readonly TheoryData<string, string> Writes = new()
    {
        { """notes(insert: { id: 9, title: "new" })""", "SELECT COUNT(*) FROM notes WHERE id = 9 AND title = 'new'" },
        { """notes(insert: { id: 9, title: "new" }, _operationId: "op-1")""", "SELECT COUNT(*) FROM notes n, operation_ids o WHERE n.id = 9 AND o.operation_id = 'op-1' AND o.result IS NOT NULL" },
        { """notes(update: { id: 1, title: "new" })""", "SELECT COUNT(*) FROM notes WHERE id = 1 AND title = 'new'" },
        { """notes(upsert: { id: 1, title: "new" })""", "SELECT COUNT(*) FROM notes WHERE id = 1 AND title = 'new'" },
        { """notes(delete: { id: 2 })""", "SELECT 2 - COUNT(*) FROM notes" },
        { """notes(updateWhere: { set: { title: "new" }, where: { id: { _eq: 1 } } })""", "SELECT COUNT(*) FROM notes WHERE title = 'new'" },
        { """notes_batch(actions: [{ insert: { id: 9, title: "new" } }, { update: { id: 1, title: "new" } }])""", "SELECT COUNT(*) - 1 FROM notes WHERE title = 'new'" },
        // Past bulk-batch-threshold: the set-based path.
        { """notes_batch(actions: [{ insert: { id: 7, title: "new" } }, { insert: { id: 8, title: "new" } }, { insert: { id: 9, title: "new" } }, { update: { id: 1, title: "new" } }])""", "SELECT COUNT(*) - 3 FROM notes WHERE title = 'new'" },
        { """notes(save: { id: 1, title: "new", note_lines: [{ id: 5, _op: insert, body: "new" }] })""", "SELECT COUNT(*) FROM note_lines l JOIN notes n ON n.id = l.note_id WHERE n.title = 'new' AND l.body = 'new'" },
        { """notes(sync: { id: 1, title: "new" })""", "SELECT COUNT(*) FROM notes WHERE id = 1 AND title = 'new'" },
        { "addNote", "SELECT COUNT(*) FROM notes WHERE id = 9 AND title = 'from the operation'" },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task The_write_is_stored_once(string mutation, string storedSql)
    {
        Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(Engine));
        await FillPoolAndKillItAsync();
        var operationsBefore = AddNote.Runs;

        AssertNoErrors(await PostAsync($"mutation {{ {mutation} }}"));

        Convert.ToInt32(await ScalarAsync(storedSql), CultureInfo.InvariantCulture).Should().Be(1);
        _transformer.CallsPerRow.Values.Should().NotContain(calls => calls != 1, "a transformer may act outside the database");
        Hook.CallsPerRow.Values.Should().NotContain(calls => calls != 1, "a hook may act outside the database");
        if (mutation == "addNote")
            (AddNote.Runs - operationsBefore).Should().Be(1, "an operation's own code may act outside the database");
    }

    /// <summary>
    /// Leaves <see cref="PooledConnections"/> idle connections in the server's pool (it is keyed by
    /// connection string, so the test can fill it), then ends every session of the database.
    /// </summary>
    protected async Task FillPoolAndKillItAsync()
    {
        var open = new List<DbConnection>();
        for (var i = 0; i < PooledConnections; i++)
        {
            var conn = CreateFactory(ConnectionString).GetConnection();
            await conn.OpenAsync();
            open.Add(conn);
        }
        foreach (var conn in open)
            await conn.DisposeAsync();

        var sessions = await ListAsync(OtherSessionsSql);
        sessions.Count.Should().BeGreaterThanOrEqualTo(PooledConnections, "the pool must hold what the kill is to end");
        foreach (var session in sessions)
            await ExecuteAsync(KillSql(session));
        for (var i = 0; (await ListAsync(OtherSessionsSql)).Count > 0; i++)
        {
            i.Should().BeLessThan(200, "every killed session ends");
            await Task.Delay(50);
        }
    }

    protected async Task<JsonDocument> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    protected static void AssertNoErrors(JsonDocument reply)
        => reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());

    protected async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = CreateFactory(Unpooled).GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private Task ExecuteAsync(string sql) => ScalarAsync(sql);

    private async Task<List<string>> ListAsync(string sql)
    {
        await using var conn = CreateFactory(Unpooled).GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
            values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
        return values;
    }

    /// <summary>A host's hook on the written table, which counts its calls for each row.</summary>
    protected sealed class CountingHook : IBeforeCommitMutationHook
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, int> CallsPerRow { get; } = new();

        /// <summary>Run on the write's connection, before anything is written.</summary>
        public string? Statement { get; set; }

        public void Reset() => CallsPerRow.Clear();

        // Off the tables of the forms that refuse a hook (updateWhere) or go set-based without one.
        public bool AppliesTo(IDbTable table) => Statement is not null || table.DbName == "note_lines";

        public async ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context)
        {
            CallsPerRow.AddOrUpdate($"{context.Table.DbName}:{context.Data["id"]}", 1, (_, n) => n + 1);
            if (Statement is not null)
            {
                await using var cmd = context.Connection!.CreateCommand();
                cmd.Transaction = context.Transaction;
                cmd.CommandText = Statement;
                await cmd.ExecuteNonQueryAsync();
            }
            return Array.Empty<string>();
        }
    }

    /// <summary>Counts how often the chain runs for each row of <c>notes</c>, and changes nothing.</summary>
    private sealed class CountingTransformer : IMutationTransformer
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, int> CallsPerRow { get; } = new();

        public int Priority => 200;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context) => table.DbName == "notes";

        public ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            CallsPerRow.AddOrUpdate(data.TryGetValue("id", out var id) ? $"{id}" : "set", 1, (_, n) => n + 1);
            return ValueTask.FromResult(new MutationTransformResult { MutationType = mutationType, Data = data });
        }
    }

    private sealed class AddNote : IBifrostOperation
    {
        private static int _runs;
        public static int Runs => Volatile.Read(ref _runs);

        public string Name => "addNote";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            Interlocked.Increment(ref _runs);
            await context.InsertAsync("notes", new Dictionary<string, object?> { ["id"] = 9, ["title"] = "from the operation" });
            return 1;
        }
    }
}

[Collection(DeadPooledConnectionCollection.Name)]
public sealed class PostgresDeadPooledConnectionWriteTests : DeadPooledConnectionWriteTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override BifrostDbProvider Provider => BifrostDbProvider.PostgreSql;
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
    protected override IDbConnFactory CreateFactory(string connectionString) => new PostgresDbConnFactory(connectionString);
    protected override string Unpooled => new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString;
    protected override string OtherSessionsSql => "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'";
    protected override string KillSql(string session) => $"SELECT pg_terminate_backend({session})";
    protected override string TimestampType => "TIMESTAMPTZ";

    // A sequence counts the attempts, because an ended session's transaction rolls back. The
    // deferred trigger runs inside COMMIT.
    protected override string ExtraDdl =>
        """
        CREATE SEQUENCE attempts;
        CREATE FUNCTION end_session() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF nextval('attempts') = 1 THEN PERFORM pg_terminate_backend(pg_backend_pid()); END IF;
            RETURN NULL;
        END $$;
        CREATE TRIGGER dies_at_once AFTER INSERT ON notes
            FOR EACH ROW WHEN (NEW.title = 'dies at once') EXECUTE FUNCTION end_session();
        CREATE CONSTRAINT TRIGGER dies_in_commit AFTER INSERT ON notes DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW WHEN (NEW.title = 'dies in commit') EXECUTE FUNCTION end_session();
        """;

    /// <summary>Control: the pool does hand out what the kill left in it, unchecked.</summary>
    [Fact]
    public async Task The_pool_hands_out_a_dead_connection()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));
        await FillPoolAndKillItAsync();

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1", conn, transaction);

        await cmd.Invoking(c => c.ExecuteScalarAsync()).Should().ThrowAsync<NpgsqlException>();
    }

    /// <summary>
    /// The session ends after the write's first statement, or while COMMIT runs: neither is
    /// repeated. The trigger ends only the first attempt's session, so a repeat would succeed.
    /// </summary>
    [Theory]
    [InlineData("dies at once")]
    [InlineData("dies in commit")]
    public async Task A_session_ended_during_the_write_is_answered_as_an_error(string title)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));

        var reply = await PostAsync($$"""mutation { notes(insert: { id: 9, title: "{{title}}" }) }""");

        reply.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("DATABASE_ERROR");
        Convert.ToInt32(await ScalarAsync("SELECT last_value FROM attempts")).Should().Be(1);
        Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM notes WHERE id = 9")).Should().Be(0);
    }

    /// <summary>
    /// The statement that proves the connection takes no snapshot, so a hook may still choose the
    /// transaction's isolation level, which PostgreSQL refuses once a query has run.
    /// </summary>
    [Fact]
    public async Task A_hook_may_still_set_the_isolation_level()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));
        Hook.Statement = "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE";
        await FillPoolAndKillItAsync();

        AssertNoErrors(await PostAsync("""mutation { notes(insert: { id: 9, title: "new" }) }"""));

        Hook.CallsPerRow.Should().Equal(new Dictionary<string, int> { ["notes:9"] = 1 });
    }
}

[Collection(DeadPooledConnectionCollection.Name)]
public class SqlServerDeadPooledConnectionWriteTests : DeadPooledConnectionWriteTestBase
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override BifrostDbProvider Provider => BifrostDbProvider.SqlServer;
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
    protected override IDbConnFactory CreateFactory(string connectionString) => new SqlServerDbConnFactory(connectionString);
    protected override string Unpooled => new SqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString;
    protected override string OtherSessionsSql => "SELECT session_id FROM sys.dm_exec_sessions WHERE is_user_process = 1 AND database_id = DB_ID() AND session_id <> @@SPID";
    protected override string KillSql(string session) => $"KILL {session}";
    protected override string TimestampType => "DATETIME2";
}

/// <summary>
/// The same, where the server's close has not reached the client yet, as after a lost link.
/// SqlClient's pool drops a connection whose close it has seen, so only here does a write draw one.
/// </summary>
[Collection(DeadPooledConnectionCollection.Name)]
public sealed class SqlServerUnseenDeadConnectionWriteTests : SqlServerDeadPooledConnectionWriteTests
{
    private readonly CloseHidingRelay _relay = new();

    protected override string ConnectionString
    {
        get
        {
            var direct = new SqlConnectionStringBuilder(base.ConnectionString);
            return new SqlConnectionStringBuilder(direct.ConnectionString) { DataSource = _relay.For(direct.DataSource) }.ConnectionString;
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _relay.Dispose();
    }

    /// <summary>Control: the pool does hand out what the kill left in it.</summary>
    [Fact]
    public async Task The_pool_hands_out_a_dead_connection()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));
        await FillPoolAndKillItAsync();

        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1", conn);

        await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteScalarAsync());
    }

    /// <summary>Relays to the server, and passes its close on only when the client next writes.</summary>
    private sealed class CloseHidingRelay : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private string? _server;

        public string For(string dataSource)
        {
            if (_server is null)
            {
                _server = dataSource;
                _listener.Start();
                _ = AcceptAsync();
            }
            return $"127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}";
        }

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = RelayAsync(await _listener.AcceptTcpClientAsync());
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Stopped with the test.
            }
        }

        private async Task RelayAsync(TcpClient client)
        {
            using (client)
            using (var server = new TcpClient { NoDelay = true })
            {
                client.NoDelay = true;
                var address = _server!.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',');
                await server.ConnectAsync(address[0] is "." ? "localhost" : address[0],
                    address.Length > 1 ? int.Parse(address[1], CultureInfo.InvariantCulture) : 1433);
                var gate = new object();
                var (serverClosed, unanswered) = (false, false);
                _ = AnswerAsync();
                try
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await client.GetStream().ReadAsync(buffer)) > 0)
                    {
                        lock (gate)
                        {
                            unanswered = true;
                            if (serverClosed) return;
                        }
                        await server.GetStream().WriteAsync(buffer.AsMemory(0, read));
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // Either end went away: both close.
                }

                async Task AnswerAsync()
                {
                    try
                    {
                        var buffer = new byte[64 * 1024];
                        int read;
                        while ((read = await server.GetStream().ReadAsync(buffer)) > 0)
                        {
                            lock (gate) unanswered = false;
                            await client.GetStream().WriteAsync(buffer.AsMemory(0, read));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                    {
                        // Reset by the server: closed as well.
                    }
                    lock (gate)
                    {
                        serverClosed = true;
                        // A client that already waits for an answer sees the close now.
                        if (unanswered) client.Close();
                    }
                }
            }
        }
    }
}

[Collection(DeadPooledConnectionCollection.Name)]
public sealed class MySqlDeadPooledConnectionWriteTests : DeadPooledConnectionWriteTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override BifrostDbProvider Provider => BifrostDbProvider.MySql;
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
    protected override IDbConnFactory CreateFactory(string connectionString) => new MySqlDbConnFactory(connectionString);
    protected override string Unpooled => new MySqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString;
    protected override string OtherSessionsSql => "SELECT id FROM information_schema.processlist WHERE db = DATABASE() AND id <> CONNECTION_ID()";
    protected override string KillSql(string session) => $"KILL {session}";
    protected override string TimestampType => "DATETIME(6)";
}

/// <summary>
/// Runs apart from the other tests: many of them clear every pool of the process when they drop
/// their database, which would take away the dead connections these tests leave in a pool.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DeadPooledConnectionCollection
{
    public const string Name = "Dead pooled connections";
}
