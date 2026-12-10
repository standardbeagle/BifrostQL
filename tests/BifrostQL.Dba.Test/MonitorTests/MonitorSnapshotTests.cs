using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Monitor;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.MonitorTests;

/// <summary>
/// The monitor snapshot on each engine against the standard fixture: tiles populate, blocking
/// shows the pair with the head blocker, I/O has rows for the test database's files, the cache
/// hit ratio is a percentage, and the FK flow carries the fixture's foreign keys.
/// </summary>
public sealed class MonitorSnapshotTests
{
    private static readonly IReadOnlySet<string> All = DbaMonitorRequest.Parts.ToHashSet();

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Every_tile_answers_and_the_flow_names_the_fixture_keys(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-monitor");
        if (engine == BifrostDbProvider.Sqlite)
            await db.ExecuteAsync("ANALYZE");
        var session = await db.SessionAsync();

        var sections = await session.Provider.Monitor.SnapshotAsync(session, new DbaMonitorRequest(All), CancellationToken.None);

        sections.Keys.Should().BeEquivalentTo(DbaMonitorRequest.Parts);
        sections.Values.Should().NotContain(s => s.Unavailable != null && s.Unavailable.Code == DbaReasonCode.NotImplemented);

        var flow = sections[DbaMonitorBase.FkFlowPart];
        flow.Data.Should().NotBeNull();
        var edges = flow.Data!.Rows.Select(r => ($"{r.Values["parentTable"]}", $"{r.Values["childTable"]}")).ToList();
        edges.Should().Contain(("customers", "orders")).And.Contain(("orders", "order_lines"));
        var lines = flow.Data.Rows.Single(r => $"{r.Values["childTable"]}" == "order_lines");
        Convert.ToDouble(lines.Values["childRows"], CultureInfo.InvariantCulture).Should().BeGreaterThan(0, "the child's row estimate sizes the band");

        var io = sections["io"];
        io.Status.Should().Be(DbaStatus.Ok);
        io.Data!.Rows.Should().NotBeEmpty();
        if (engine == BifrostDbProvider.Sqlite)
        {
            io.Data.Rows.Single(r => $"{r.Values["database"]}" == "main").Values["sizeBytes"].Should().BeOfType<long>().Which.Should().BeGreaterThan(0);
            foreach (var part in new[] { "waits", "sessions", "blocking", "running", "throughput" })
                sections[part].Unavailable!.Code.Should().Be(DbaReasonCode.NotApplicable, part);
            return;
        }

        if (engine == BifrostDbProvider.SqlServer)
            io.Data.Rows.Should().Contain(r => $"{r.Values["database"]}" == db.Name, "the test database's own files are listed");

        var cache = sections["cache"].Data!.Counters;
        cache.Should().ContainKey("bufferHitPct");
        cache["bufferHitPct"].Should().BeInRange(0, 100);

        var throughput = sections["throughput"].Data!.Counters;
        throughput.Keys.Should().Contain(k => k.EndsWith(DbaMonitorBase.TotalSuffix, StringComparison.Ordinal));

        sections["waits"].Status.Should().NotBe(DbaStatus.Unavailable);
        sections["sessions"].Data!.Counters.Should().ContainKey("active");
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task A_held_row_lock_shows_as_a_blocking_pair_with_the_holder_at_the_head(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-monitor-blocking");
        var session = await db.SessionAsync();

        await using var holder = db.CreateConnection();
        await holder.OpenAsync();
        var holderId = await SessionIdAsync(holder, engine);
        await using var tx = await holder.BeginTransactionAsync();
        await ExecAsync(holder, tx, "UPDATE orders SET status = 'held' WHERE id = 1");

        await using var waiter = db.CreateConnection();
        await waiter.OpenAsync();
        var waiterId = await SessionIdAsync(waiter, engine);
        using var cancelWaiter = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var blocked = Task.Run(async () =>
        {
            try { await ExecAsync(waiter, null, "UPDATE orders SET status = 'waiting' WHERE id = 1", cancelWaiter.Token); }
            catch (Exception) { /* the rollback releases it, or the 60 s cancel ends a stuck wait; either way the test's assertions already ran */ }
        });

        try
        {
            DbaSection<DbaMonitorData>? blocking = null;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                var sections = await session.Provider.Monitor.SnapshotAsync(session, new DbaMonitorRequest(new HashSet<string> { "blocking", "sessions" }), CancellationToken.None);
                blocking = sections["blocking"];
                if (blocking.Data?.Rows.Any(r => $"{r.Values["sessionId"]}" == waiterId) == true)
                    break;
                await Task.Delay(200);
            }

            blocking!.Data.Should().NotBeNull();
            var rows = blocking.Data!.Rows;
            // The section is server-wide, and the test servers are shared by every test class and
            // checkout: other sessions' chains (even a real deadlock) may be in it. Every check
            // below is about this test's two sessions.
            var seen = string.Join(" | ", rows.Select(r =>
                $"{r.Values["sessionId"]} by={r.Values["blockedBy"]} head={r.Values["head"]} hb={r.Values["headBlocker"]} cycle={r.Values["inCycle"]} state={r.Values.GetValueOrDefault("state")} wait={r.Values.GetValueOrDefault("waitType")}"));
            var waiterRow = rows.Single(r => $"{r.Values["sessionId"]}" == waiterId);
            waiterRow.Values["blockedBy"].Should().Be(holderId, seen);
            waiterRow.Values["headBlocker"].Should().Be(holderId, seen);
            waiterRow.Values["inCycle"].Should().Be(false, seen);
            var head = rows.Single(r => $"{r.Values["sessionId"]}" == holderId);
            head.Values["head"].Should().Be(true, seen);
            head.Values["blockedBy"].Should().BeNull(seen);
            head.Values["inCycle"].Should().Be(false, seen);
            head.Values["blockedCount"].Should().Be(1L, seen);
            head.Values["state"].Should().Be(SessionStates.IdleInTransaction, "the holder sleeps inside its open transaction ({0})", seen);
            blocking.Data.Counters["blocked"].Should().BeGreaterThanOrEqualTo(1);
        }
        finally
        {
            await tx.RollbackAsync();
            await blocked.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    [SkippableFact]
    public async Task Without_view_server_state_the_session_tiles_say_only_your_own_session_shows()
    {
        const BifrostDbProvider engine = BifrostDbProvider.SqlServer;
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-monitor-lowpriv");
        // A real login (EXECUTE AS USER sandboxes server-scope DMVs differently from a login
        // that simply lacks VIEW SERVER STATE). Test-authored names; dropped in finally.
        var login = "dba_mon_" + Guid.NewGuid().ToString("N")[..10];
        var password = "Lp!" + Guid.NewGuid().ToString("N") + "aA1";
        await db.ExecuteAsync($"CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF");
        try
        {
            await db.ExecuteAsync($"CREATE USER [{login}] FOR LOGIN [{login}]");
            var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString)
            {
                UserID = login,
                Password = password,
                IntegratedSecurity = false,
                Pooling = false,
            }.ConnectionString;
            var factory = new DbaSessionFactory(new BifrostQL.Dba.Recording.DbaRecorderRegistry());
            var session = await factory.CreateAsync(new object(), cs, engine, 60, false, CancellationToken.None);

            session.Capabilities.Has(DbaCapabilityFlags.ViewServerState).Should().BeFalse();
            var sections = await session.Provider.Monitor.SnapshotAsync(session, new DbaMonitorRequest(new HashSet<string> { "sessions", "io", "waits" }), CancellationToken.None);

            sections["sessions"].Status.Should().Be(DbaStatus.Partial);
            sections["sessions"].Partial.Select(p => p.Sentence).Should().Contain("Partial: only your own session is visible.");
            sections["io"].Status.Should().Be(DbaStatus.Unavailable);
            sections["io"].Unavailable!.Code.Should().Be(DbaReasonCode.Permission);
            sections["waits"].Unavailable!.Code.Should().Be(DbaReasonCode.Permission);
        }
        finally
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            await db.ExecuteAsync($"IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'{login}') DROP USER [{login}]");
            await db.ExecuteAsync($"DROP LOGIN [{login}]");
        }
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer, "LCK_M_")]
    [InlineData(BifrostDbProvider.MySql, "innodb/row_lock_wait")]
    public async Task A_wait_in_progress_shows_in_the_waits_tile_before_it_ends(BifrostDbProvider engine, string waitTypePrefix)
    {
        // H-02: the cumulative wait views count a wait when it ends, so a live block showed
        // "Nothing is waiting." beside the blocking chain.
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-monitor-waitnow");
        var session = await db.SessionAsync();

        await using var holder = db.CreateConnection();
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await ExecAsync(holder, tx, "UPDATE orders SET status = 'held' WHERE id = 1");
        await using var waiter = db.CreateConnection();
        await waiter.OpenAsync();
        using var cancelWaiter = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var blocked = Task.Run(async () =>
        {
            try { await ExecAsync(waiter, null, "UPDATE orders SET status = 'waiting' WHERE id = 1", cancelWaiter.Token); }
            catch (Exception) { /* released by the rollback below */ }
        });

        try
        {
            DbaRow? row = null;
            for (var attempt = 0; attempt < 50 && row is null; attempt++)
            {
                await Task.Delay(200);
                var sections = await session.Provider.Monitor.SnapshotAsync(session, new DbaMonitorRequest(new HashSet<string> { "waits" }), CancellationToken.None);
                row = sections["waits"].Data?.Rows.FirstOrDefault(r =>
                    $"{r.Values["waitType"]}".StartsWith(waitTypePrefix, StringComparison.Ordinal)
                    && r.Values.GetValueOrDefault(DbaMonitorBase.WaitingNowColumn) is long n && n > 0);
            }

            row.Should().NotBeNull($"the waiter's {waitTypePrefix} wait is in progress");
            Convert.ToDouble(row!.Values[DbaMonitorBase.WaitingNowMsColumn], CultureInfo.InvariantCulture).Should().BeGreaterThan(0);
        }
        finally
        {
            await tx.RollbackAsync();
            await blocked.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    private static async Task<string> SessionIdAsync(DbConnection conn, BifrostDbProvider engine)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = engine switch
        {
            BifrostDbProvider.SqlServer => "SELECT CAST(@@SPID AS nvarchar(12))",
            BifrostDbProvider.PostgreSql => "SELECT pg_backend_pid()::text",
            _ => "SELECT CAST(CONNECTION_ID() AS CHAR)",
        };
        return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture)!;
    }

    private static async Task ExecAsync(DbConnection conn, DbTransaction? tx, string sql, CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.CommandTimeout = 60;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
