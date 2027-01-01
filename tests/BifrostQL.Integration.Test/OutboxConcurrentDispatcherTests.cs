using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using GraphQL;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Two hosts drain one CDC outbox at once. With the outbox's claim columns
/// (<c>claimed_by</c>, <c>claimed_until</c>), each dispatcher pass claims the rows it delivers, so
/// no row is delivered twice and every key's events still arrive in id order across both hosts.
/// Before the claim, both dispatchers read and delivered the same rows. Each engine runs two real
/// <see cref="OutboxDispatcher"/> loops (the hosted service's own <c>RunAsync</c>) against one
/// database.
/// </summary>
public sealed class OutboxConcurrentDispatcherTests
{
    // 150 keys with two events each: key k's first event has id k, its second id 150 + k. So the
    // first window one host locks holds only first events, the other host's next window holds the
    // remaining first events and the second events of the keys the first host holds, and both
    // hosts deliver.
    private const int Keys = 150;

    [Theory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.MySql)]
    // A host renews its claim by the rows its UPDATE changed, which NOCOUNT hides (#206).
    [InlineData(TestEngine.SqlServer, true)]
    public async Task TwoDispatchers_DeliverEachRowOnce_AndEachKeyInIdOrder(TestEngine engine, bool noCount = false)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var db = await TestDatabases.CreateAsync(engine, "outbox_two_hosts");
        foreach (var statement in Ddl(engine))
            await db.ExecuteAsync(statement);
        await SeedAsync(db);

        var schema = engine switch
        {
            TestEngine.Postgres => "public",
            TestEngine.SqlServer => "dbo",
            _ => db.Name,
        };
        var deliveries = new ConcurrentQueue<(string Host, long Id, string Subject, long Sequence)>();
        long sequence = 0;
        // Whichever host reaches its first delivery first holds it until the other host reaches
        // its own, so the two really drain at once: the first keeps its claimed rows in flight
        // while the second works around them. Either host may load its model first, so the
        // barrier is symmetric.
        var started = new Dictionary<string, TaskCompletionSource>
        {
            ["a"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ["b"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var cts = new CancellationTokenSource();
        var hosts = new[] { "a", "b" }.Select(async host =>
        {
            var factory = noCount ? new Infrastructure.NoCountSqlServerFactory(db.ConnectionString) : Factory(engine, db.ConnectionString);
            var model = await new DbModelLoader(factory, new MetadataLoader(new[]
            {
                $"{schema}.widgets {{ emit-events: insert,update }}",
                $":root {{ outbox-table: {schema}.__outbox }}",
            })).LoadAsync();
            var cache = new PathCache<Inputs>();
            cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["connFactory"] = factory,
            })));
            var sink = new RecordingSink(async envelope =>
            {
                if (started[host].TrySetResult())
                    await Task.WhenAny(started[host == "a" ? "b" : "a"].Task, Task.Delay(TimeSpan.FromSeconds(20)));
                deliveries.Enqueue((host, long.Parse(envelope["id"]!.ToString()), envelope["subject"]!.ToString(),
                    Interlocked.Increment(ref sequence)));
                await Task.Delay(2);
            });
            await new OutboxDispatcher(cache, sink, jitter: () => 0.0).RunAsync(cts.Token);
        }).ToList();

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline && await UndispatchedAsync(db) > 0)
            await Task.Delay(200);
        cts.Cancel();
        await Task.WhenAll(hosts);

        (await UndispatchedAsync(db)).Should().Be(0, "both hosts together drain the outbox");
        var all = deliveries.ToList();
        all.GroupBy(d => d.Id).Where(g => g.Count() > 1).Select(g => g.Key)
            .Should().BeEmpty("a claimed row is delivered by one host only");
        all.Should().HaveCount(Keys * 2);
        foreach (var key in all.GroupBy(d => d.Subject))
            key.OrderBy(d => d.Sequence).Select(d => d.Id).Should().BeInAscendingOrder(
                $"key {key.Key}'s events arrive in id order whichever host delivers them");
        started.Values.Should().OnlyContain(s => s.Task.IsCompleted,
            "control: each host reached a delivery while the other held its first claim");
        all.Select(d => d.Host).Distinct().Should().HaveCount(2, "control: both hosts drained at the same time");
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public async Task TwoDispatchers_ClaimingInATightLoop_NeverDeadlock(TestEngine engine)
    {
        // Two hosts claim the same window over and over. Every delivery fails transiently, so
        // no row is ever stamped: each pass locks the window's free rows, claims them, gives
        // the claims back, and the next pass claims again. On SQL Server the claim UPDATE ran
        // without READPAST: when it scanned the outbox it stopped on a row the other host had
        // locked (U from its UPDLOCK read, or X from its own claim UPDATE) while holding the
        // U locks of its own window, the other host did the same, and one pass died as the
        // deadlock victim (1205), surfacing as "drain pass failed". A pass that throws here is
        // that failure; the claim must skip the rows another host holds, never wait on them.
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var db = await TestDatabases.CreateAsync(engine, "outbox_claim_loop");
        foreach (var statement in Ddl(engine))
            await db.ExecuteAsync(statement);
        await SeedAsync(db);

        var schema = engine switch
        {
            TestEngine.Postgres => "public",
            TestEngine.SqlServer => "dbo",
            _ => db.Name,
        };
        var factory = Factory(engine, db.ConnectionString);
        var model = await new DbModelLoader(factory, new MetadataLoader(new[]
        {
            $"{schema}.widgets {{ emit-events: insert,update }}",
            $":root {{ outbox-table: {schema}.__outbox }}",
        })).LoadAsync();
        var sink = new RecordingSink(_ => Task.CompletedTask, EventDeliveryResult.TransientFailure);
        // The hosted loop sleeps between passes; the pass itself is what claims, so drive it
        // back to back (internal, reached by reflection: this assembly does not see Core's internals).
        var drainOnce = typeof(OutboxDispatcher).GetMethod("DrainOnceAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var passes = new int[2];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopAt = DateTime.UtcNow.AddSeconds(8);
        var hosts = Enumerable.Range(0, 2).Select(host => Task.Run(async () =>
        {
            await start.Task;
            // A pass-count floor keeps the loop meaningful on a slow box; the clock and a cap end it.
            while (passes[host] < 40 || (DateTime.UtcNow < stopAt && passes[host] < 400))
            {
                var pass = (Task)drainOnce.Invoke(null, new object?[]
                {
                    // ..., claimLease, utcNow, retryFor (none: only the attempt cap), maxConcurrency,
                    // retries (none: every pass claims every row again).
                    model, factory, sink, null, 100, int.MaxValue, CancellationToken.None, null, null, null, 1, null,
                })!;
                await pass;
                passes[host]++;
            }
        })).ToList();
        start.SetResult();

        var failures = new List<Exception>();
        foreach (var host in hosts)
        {
            try { await host; }
            catch (Exception ex) { failures.Add(ex); }
        }

        failures.Select(f => f.GetType().Name + ": " + f.Message).Should().BeEmpty(
            "two dispatchers claiming one outbox at once skip each other's rows instead of deadlocking");
        sink.Attempts.Should().BeGreaterThan(0, "control: the passes claimed and tried rows");
        passes.Should().OnlyContain(p => p >= 40, "control: both hosts ran their claim loop");
    }

    private static IDbConnFactory Factory(TestEngine engine, string connectionString) => engine switch
    {
        TestEngine.Postgres => new PostgresDbConnFactory(connectionString),
        TestEngine.SqlServer => new SqlServerDbConnFactory(connectionString),
        _ => new MySqlDbConnFactory(connectionString),
    };

    // The documented outbox DDL plus the two claim columns.
    private static string[] Ddl(TestEngine engine) => engine switch
    {
        TestEngine.Postgres => new[]
        {
            "CREATE TABLE public.widgets (id INT PRIMARY KEY, name TEXT NOT NULL)",
            """
            CREATE TABLE public.__outbox (
                id BIGSERIAL PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload JSONB NOT NULL,
                tenant TEXT NULL, created_at TIMESTAMPTZ NOT NULL DEFAULT now(), dispatched_at TIMESTAMPTZ NULL,
                attempts INT NOT NULL DEFAULT 0, dead BOOLEAN NOT NULL DEFAULT false,
                claimed_by TEXT NULL, claimed_until TIMESTAMPTZ NULL)
            """,
        },
        TestEngine.SqlServer => new[]
        {
            "CREATE TABLE dbo.widgets (id INT PRIMARY KEY, name NVARCHAR(64) NOT NULL)",
            """
            CREATE TABLE dbo.__outbox (
                id BIGINT IDENTITY(1,1) PRIMARY KEY, aggregate NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL,
                payload NVARCHAR(MAX) NOT NULL, tenant NVARCHAR(128) NULL,
                created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(), dispatched_at DATETIME2 NULL,
                attempts INT NOT NULL DEFAULT 0, dead BIT NOT NULL DEFAULT 0,
                claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL)
            """,
        },
        _ => new[]
        {
            "CREATE TABLE widgets (id INT PRIMARY KEY, name VARCHAR(64) NOT NULL)",
            """
            CREATE TABLE __outbox (
                id BIGINT AUTO_INCREMENT PRIMARY KEY, aggregate VARCHAR(256) NOT NULL, op VARCHAR(16) NOT NULL,
                payload JSON NOT NULL, tenant VARCHAR(128) NULL,
                created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6), dispatched_at DATETIME(6) NULL,
                attempts INT NOT NULL DEFAULT 0, dead TINYINT(1) NOT NULL DEFAULT 0,
                claimed_by VARCHAR(64) NULL, claimed_until DATETIME(6) NULL)
            """,
        },
    };

    private static async Task SeedAsync(TestDatabase db)
    {
        var aggregate = db.Engine switch
        {
            TestEngine.Postgres => "public.widgets",
            TestEngine.SqlServer => "dbo.widgets",
            _ => $"{db.Name}.widgets",
        };
        var values = new List<string>();
        foreach (var op in new[] { "insert", "update" })
            for (var key = 1; key <= Keys; key++)
                values.Add($"('{aggregate}', '{op}', '{{\"id\":{key},\"name\":\"w{key}\"}}')");
        // One statement, so the ids follow the VALUES order: key k's insert is id k, its update 150 + k.
        await db.ExecuteAsync($"INSERT INTO __outbox (aggregate, op, payload) VALUES {string.Join(", ", values)}");
    }

    private static async Task<long> UndispatchedAsync(TestDatabase db)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM __outbox WHERE dispatched_at IS NULL";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private sealed class RecordingSink(Func<JsonObject, Task> onDeliver, EventDeliveryResult result = EventDeliveryResult.Delivered) : IEventSink
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        public async ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            await onDeliver(envelope);
            return result;
        }
    }
}
