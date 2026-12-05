using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.TestDatabaseInfrastructure;

/// <summary>
/// The sweep against a real server. The databases are created under crafted names; the liveness
/// probe is the production one except for this process (alive) and one pid no process can have
/// (dead), so a concurrent run's databases are judged exactly as a real sweep would judge them.
/// </summary>
public sealed class StaleDatabaseSweepTests
{
    public static IEnumerable<object[]> Engines => Enum.GetValues<TestEngine>().Select(e => new object[] { e });

    // Above every platform's pid_max, so no live process has it.
    private const int DeadPid = 999_999_999;

    private static bool OwnerAlive(int pid, DateTime created)
        => pid == Environment.ProcessId || (pid != DeadPid && StaleDatabasePolicy.IsOwnerAlive(pid, created));

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Sweep_DropsDeadAndExpiredDatabases_AndLeavesLiveForeignAndLegacyOnes(TestEngine engine)
    {
        var master = TestDatabases.MasterConnectionString(engine);
        Skip.If(master is null, TestDatabases.NotConfiguredReason(engine));
        // This process's own once-per-engine sweep (run by the first CreateAsync, maybe from a
        // parallel test) would race this one for the crafted databases; let it finish first.
        await using (await TestDatabases.CreateAsync(engine, "sweep settle"))
        {
        }
        var now = DateTime.UtcNow;

        string Crafted(TimeSpan age, int pid, string purpose)
            => new TestDatabaseName(now - age, TestDatabaseName.ThisHost, pid, Random.Shared.Next(0x10000), purpose).ToString();

        var deadPastGrace = Crafted(TimeSpan.FromMinutes(30), DeadPid, "sweep_dead_old");
        var deadInGrace = Crafted(TimeSpan.FromMinutes(2), DeadPid, "sweep_dead_new");
        var livePastHardLimit = Crafted(TimeSpan.FromHours(25), Environment.ProcessId, "sweep_live_expired");
        // Created now, not backdated: the release tier runs a test process per TFM against the
        // same server, and their own sweeps judge this name with the real liveness probe, which
        // (rightly) calls a database older than its owner process dead. A backdated "live" name
        // was dropped by the other TFM's sweep, so it only looked live to this one.
        var liveInHardLimit = Crafted(TimeSpan.Zero, Environment.ProcessId, "sweep_live");
        var foreign = $"bftx_sweep_{Guid.NewGuid():N}"[..30];
        var freshLegacy = $"bifrost_test_{Guid.NewGuid():N}";
        var all = new[] { deadPastGrace, deadInGrace, livePastHardLimit, liveInHardLimit, foreign, freshLegacy };

        foreach (var name in all)
            await CreateRawAsync(engine, master!, name);
        try
        {
            var result = await StaleDatabaseSweep.RunAsync(engine, master!, new StaleDatabasePolicy(), now, OwnerAlive);

            result.Failed.Should().BeEmpty();
            // Not "result.Dropped contains them": a concurrent test process's own sweep (same
            // policy) may drop the dead and expired names first, and then this sweep never sees
            // them. That they are gone is asserted on the listing below; that this sweep
            // decides them right is pinned by the policy's unit tests.
            result.Dropped.Should().NotContain(new[] { deadInGrace, liveInHardLimit, foreign, freshLegacy });

            var left = (await StaleDatabaseSweep.ListAsync(engine, master!)).Select(d => d.Name).ToHashSet();
            left.Should().NotContain(new[] { deadPastGrace, livePastHardLimit });
            left.Should().Contain(new[] { deadInGrace, liveInHardLimit, foreign, freshLegacy });
        }
        finally
        {
            foreach (var name in all)
                await TestDatabaseDrop.DropAsync(engine, master!, name);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task List_ReportsTheServerAgeOfANonEmptyDatabase(TestEngine engine)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var db = await TestDatabases.CreateAsync(engine, "sweep list age");
        await db.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY)");

        var listed = (await StaleDatabaseSweep.ListAsync(engine, db.MasterConnectionString)).Single(d => d.Name == db.Name);

        // Legacy names carry no time, so the sweep needs the server's own account of their age.
        listed.ServerAge.Should().NotBeNull();
        listed.ServerAge!.Value.Should().BeLessThan(TimeSpan.FromMinutes(10));
    }

    /// <summary>
    /// The release tier runs three test hosts against one server, so databases appear and vanish
    /// while a run lists them. On Postgres the listing stats each database's PG_VERSION file; a
    /// database dropped between its pg_database row and the stat failed the whole listing with
    /// 58P01 (seen on net11, 2026-12-04). The churn uses a foreign prefix so no sweep touches it.
    /// </summary>
    [SkippableFact]
    public async Task List_SurvivesDatabasesDroppedWhileListing_Postgres()
    {
        var master = TestDatabases.MasterConnectionString(TestEngine.Postgres);
        Skip.If(master is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));

        using var stop = new CancellationTokenSource();
        var churned = new List<string>();
        var dropped = 0;
        var churn = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var name = $"bftx_churn_{Guid.NewGuid():N}"[..30];
                lock (churned) churned.Add(name);
                await CreateRawAsync(TestEngine.Postgres, master!, name);
                await TestDatabaseDrop.DropAsync(TestEngine.Postgres, master!, name);
                Interlocked.Increment(ref dropped);
            }
        });
        try
        {
            // Bounded by drop cycles, not listings: a listing is far faster than a
            // create+drop, so a fixed listing count can finish before any drop lands.
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (Volatile.Read(ref dropped) < 40 && DateTime.UtcNow < deadline && !churn.IsCompleted)
                await StaleDatabaseSweep.ListAsync(TestEngine.Postgres, master!);
        }
        finally
        {
            stop.Cancel();
            try { await churn; }
            finally
            {
                foreach (var name in churned)
                    await TestDatabaseDrop.DropAsync(TestEngine.Postgres, master!, name);
            }
        }

        dropped.Should().BeGreaterThanOrEqualTo(40, "the listing must actually race some drops");
    }

    private static async Task CreateRawAsync(TestEngine engine, string master, string name)
    {
        await using DbConnection conn = engine switch
        {
            TestEngine.SqlServer => new SqlConnection(master),
            TestEngine.Postgres => new NpgsqlConnection(master),
            _ => new MySqlConnection(master),
        };
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = engine switch
        {
            TestEngine.SqlServer => $"CREATE DATABASE [{name}]",
            TestEngine.Postgres => $"CREATE DATABASE \"{name}\"",
            _ => $"CREATE DATABASE `{name}`",
        };
        await cmd.ExecuteNonQueryAsync();
    }
}
