using System.Net;
using BifrostQL.Ngsql;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Data.SqlClient;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The engine-specific edges of ReloadChaos: NOTIFY on the Postgres <c>schema-reload-channel</c>
/// (and the refusal of that key everywhere else), a SQL Server schema read that dies under DDL
/// (issue #80: keep the old model, report it, never retry), and the game master revoking a gRPC
/// write grant mid-session.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class ReloadChaosEngineTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    public static TheoryData<ChaosEngine> Engines => ReloadChaosTests.Engines;

    public static TheoryData<ChaosEngine> NonNotifyEngines => new() { ChaosEngine.SqlServer, ChaosEngine.MySql, ChaosEngine.Sqlite };

    /// <summary>
    /// Postgres: a NOTIFY reloads every listening host, and a burst of twenty NOTIFYs committed
    /// while a reload is parked coalesces into that reload plus one more.
    /// </summary>
    [Fact]
    public async Task Notify_reloads_and_a_burst_of_twenty_notifies_coalesces()
    {
        Assert.SkipUnless(ChaosDatabase.IsAvailable(ChaosEngine.Postgres), ChaosDatabase.UnavailableReason(ChaosEngine.Postgres));
        await using var db = await ChaosDatabase.CreateAsync(ChaosEngine.Postgres, "reload chaos notify");
        await using var host = await ChaosHost.StartAsync(db);
        await using var drift = await PlayerSession.OpenAsync(host, ChaosHost.Drift);
        await WaitForListenerAsync(db);
        var openHash = await host.CurrentSchemaHashAsync();

        host.Policy.TenantFiltered = true;
        host.Policy.DenySecretToken = true;
        await db.ExecuteAsync($"NOTIFY {ChaosHost.NotifyChannel}");
        var tightHash = await WaitForHashChangeAsync(host, openHash);
        (await drift.AskEveryDoorAsync()).Select(a => Oracle.Check(a, ChaosHost.Drift, Oracle.Tight))
            .Where(f => f is not null).Should().BeEmpty("a NOTIFY reload is acknowledged once the fingerprint moved");

        // Burst: park the reload the first NOTIFY starts, commit twenty more behind it.
        host.Policy.DenySecretToken = false;
        var loads = host.Policy.Loads;
        var requested = host.Reloads.Requests;
        var parked = host.Policy.HoldNextLoad();
        await db.ExecuteAsync($"NOTIFY {ChaosHost.NotifyChannel}, 'first'");
        await parked.WaitAsync(Bound);
        // Distinct payloads, so Postgres delivers all twenty (it folds identical ones in a transaction).
        await db.ExecuteAsync("BEGIN; " + string.Concat(Enumerable.Range(0, 20)
            .Select(i => $"NOTIFY {ChaosHost.NotifyChannel}, 'burst-{i}'; ")) + "COMMIT;");
        // Barrier: the listener turned every notification into a reload request.
        await host.Reloads.WaitForRequestsAsync(requested + 21).WaitAsync(Bound);
        host.Policy.Release();
        var looseHash = await WaitForHashChangeAsync(host, tightHash);
        looseHash.Should().NotBe(openHash, "the tenant filter is still on");
        // The parked reload publishes before the queued one starts, so the new hash is no sign
        // that the queued one ran: wait for the reloads behind all twenty-one requests.
        await host.Reloads.WaitForCompletedAsync(requested + 21).WaitAsync(Bound);
        (host.Policy.Loads - loads).Should().Be(2,
            "twenty-one notifications ran the parked reload and one queued behind it");
        (await drift.AskEveryDoorAsync()).Select(a => Oracle.Check(a, ChaosHost.Drift, Oracle.Tight with { SecretDenied = false }))
            .Where(f => f is not null).Should().BeEmpty();
        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// Off Postgres the <c>schema-reload-channel</c> key is refused at model load: a host
    /// configured with it does not come up serving data, and a reload whose metadata source adds
    /// it fails and keeps the old model.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonNotifyEngines))]
    public async Task The_reload_channel_key_is_refused_at_model_load_off_postgres(ChaosEngine engine)
    {
        Assert.SkipUnless(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));

        // Static configuration: the first endpoint's model loads at host start, and refuses.
        await using (var db = await ChaosDatabase.CreateAsync(engine, "reload chaos channel refused"))
        {
            var start = async () =>
            {
                await using var host = await ChaosHost.StartAsync(db, rules: ChaosHost.StaticRules(engine, withChannel: true));
            };
            (await start.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("schema-reload-channel");
        }

        // At runtime: the game master's policy store starts naming a channel.
        await using (var db = await ChaosDatabase.CreateAsync(engine, "reload chaos channel runtime"))
        {
            await using var host = await ChaosHost.StartAsync(db, rules: ChaosHost.StaticRules(engine, withChannel: false));
            await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);
            var hash = await host.CurrentSchemaHashAsync();
            host.Policy.ReloadChannel = ChaosHost.NotifyChannel;
            host.Policy.TenantFiltered = true;
            var answer = await host.ReloadViaHttpAsync();
            answer.Status.Should().Be(HttpStatusCode.ServiceUnavailable, answer.Body);
            answer.SchemaHash.Should().Be(hash);
            (await ash.AskEveryDoorAsync()).Select(a => Oracle.Check(a, ChaosHost.Ash, Oracle.Open))
                .Where(f => f is not null).Should().BeEmpty("the refused reload kept the open model");
            host.UnexpectedErrors("schema-reload-channel", "reload").Should().BeEmpty();
        }
    }

    /// <summary>
    /// SQL Server, issue #80: a reload whose schema read is stuck behind uncommitted DDL and then
    /// dies (its session is killed, as a deadlock victim's would be) keeps the old model, reports
    /// 503 without driver text, and is not retried; the next reload succeeds.
    /// </summary>
    [Fact]
    public async Task A_sql_server_schema_read_that_dies_under_ddl_keeps_the_old_model_and_is_not_retried()
    {
        Assert.SkipUnless(ChaosDatabase.IsAvailable(ChaosEngine.SqlServer), ChaosDatabase.UnavailableReason(ChaosEngine.SqlServer));
        await using var db = await ChaosDatabase.CreateAsync(ChaosEngine.SqlServer, "reload chaos ddl victim");
        await using var host = await ChaosHost.StartAsync(db);
        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);
        var hash = await host.CurrentSchemaHashAsync();

        await using var migration = (SqlConnection)db.CreateConnection();
        await migration.OpenAsync();
        await using var tx = (SqlTransaction)await migration.BeginTransactionAsync();
        await using (var ddl = new SqlCommand("ALTER TABLE players ADD half_done INT NULL", migration, tx))
            await ddl.ExecuteNonQueryAsync();
        int migrationSpid;
        await using (var spid = new SqlCommand("SELECT @@SPID", migration, tx))
            migrationSpid = Convert.ToInt32(await spid.ExecuteScalarAsync());

        var loads = host.Policy.Loads;
        var reload = host.ReloadViaHttpAsync();
        var victim = await WaitForBlockedSessionAsync(db, migrationSpid, reload);
        if (victim is null)
        {
            // The reader did not block on the uncommitted DDL (it reads without waiting on it).
            // Then the reload must have finished on the committed schema: the half-done column
            // is not in it.
            var done = await reload.WaitAsync(Bound);
            done.Status.Should().Be(HttpStatusCode.OK, done.Body);
            await tx.RollbackAsync();
            using var doc = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id half_done } } }");
            doc.RootElement.TryGetProperty("errors", out _).Should().BeTrue("uncommitted DDL never reaches the model");
            return;
        }
        await db.ExecuteAsync($"KILL {victim}");
        var answer = await reload.WaitAsync(Bound);
        await tx.RollbackAsync();

        answer.Status.Should().Be(HttpStatusCode.ServiceUnavailable, answer.Body);
        answer.SchemaHash.Should().Be(hash);
        host.Policy.Loads.Should().Be(loads + 1, "a failed reload is never retried");
        (await host.CurrentSchemaHashAsync()).Should().Be(hash);
        (await ash.AskEveryDoorAsync()).Select(a => Oracle.Check(a, ChaosHost.Ash, Oracle.Open))
            .Where(f => f is not null).Should().BeEmpty("the old model is still served");
        answer.Body.Should().NotContain("KILL").And.NotContain("severe error", "driver text stays off the wire");
        // (The fault itself is logged through BifrostErrorSink, a process-wide logger; not observable per host.)

        // Once the migration is gone, the next reload succeeds: the failure was not sticky.
        var next = await host.ReloadViaHttpAsync();
        next.Status.Should().Be(HttpStatusCode.OK, next.Body);
        next.Changed.Should().BeFalse("the rolled-back DDL left the schema as it was");
    }

    /// <summary>
    /// The game master revokes chat_log's <c>grpc-write</c> grant: from the next call its Insert
    /// answers UNIMPLEMENTED (exactly like a method that never existed), and restoring the grant
    /// reopens it. The database is the oracle for which inserts landed.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Revoking_grpc_write_closes_the_insert_method_from_the_next_call(ChaosEngine engine)
    {
        Assert.SkipUnless(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));
        await using var db = await ChaosDatabase.CreateAsync(engine, "reload chaos grpc write");
        await using var host = await ChaosHost.StartAsync(db);
        using var grpc = new GrpcClient(host);

        (await grpc.InsertChatAsync(ChaosHost.Ash, 100, "w1", 1, "lava is hot")).Should().Be(1);

        host.Policy.ChatGrpcWritable = false;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);
        var revoked = async () => await grpc.InsertChatAsync(ChaosHost.Ash, 101, "w1", 1, "should not land");
        (await revoked.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unimplemented);

        host.Policy.ChatGrpcWritable = true;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);
        (await grpc.InsertChatAsync(ChaosHost.Ash, 102, "w1", 1, "back in business")).Should().Be(1);

        (await db.ScalarAsync("SELECT COUNT(*) FROM chat_log WHERE id IN (100, 101, 102)")).Should().Be(2);
        (await db.ScalarAsync("SELECT COUNT(*) FROM chat_log WHERE id = 101")).Should().Be(0, "the revoked insert never ran");
        host.UnexpectedErrors().Should().BeEmpty();
    }

    // ---------------------------------------------------------------- helpers (bounded polls on database state)

    private static async Task WaitForListenerAsync(ChaosDatabase db)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (await db.ScalarAsync(
                   $"SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = '{PostgresNotificationListener.ApplicationName}' AND query ILIKE 'LISTEN%'") == 0)
            await Task.Delay(25, timeout.Token);
    }

    private static async Task<string> WaitForHashChangeAsync(ChaosHost host, string from)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (true)
        {
            var hash = await host.CurrentSchemaHashAsync();
            if (hash != from)
                return hash;
            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<int?> WaitForBlockedSessionAsync(ChaosDatabase db, int blocker, Task reload)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (!reload.IsCompleted)
        {
            var victim = await db.ScalarAsync(
                $"SELECT ISNULL(MIN(session_id), 0) FROM sys.dm_exec_requests WHERE blocking_session_id = {blocker}");
            if (victim != 0)
                return (int)victim;
            await Task.Delay(25, timeout.Token);
        }
        return null;
    }
}
