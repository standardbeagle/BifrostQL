using System.Data.Common;
using System.Globalization;
using System.Net.Http;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// Live recording against real engines (spec 4, slice D): marker statements run on a plain
/// connection come back as <c>server</c> events, the pane's own (<c>bifrostui-dba</c>) queries
/// never do, every stop path removes what the recorder put on the server, and BifrostQL's own
/// generated SQL comes back as <c>api</c> events paired with the server's measurement. Each SQL
/// Server fixture uses its own host tag, so one test's sweep never touches another's session.
/// </summary>
[Collection(RecordingCollection.Name)]
public sealed class RecordingIntegrationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static void SkipUnlessConfigured(BifrostDbProvider engine) =>
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));

    private static string TestHostTag() => Convert.ToHexStringLower(Guid.NewGuid().ToByteArray())[..8];

    /// <summary>A session whose SQL Server recorder factory carries <paramref name="hostTag"/>.</summary>
    private static Task<DbaSession> SessionAsync(DbaTestDb db, DbaRecorderRegistry registry, string? hostTag = null, object? key = null,
        XeSessionOwner? owner = null, Func<XeSessionOwner, bool>? isAlive = null)
    {
        var factory = new DbaSessionFactory(registry, e => (hostTag, e) switch
        {
            (null, _) => DbaProviders.For(e),
            (_, BifrostDbProvider.SqlServer) => DbaProviders.For(e) with { Recorders = new SqlServerRecorderFactory(hostTag, owner, isAlive) },
            (_, BifrostDbProvider.MySql) => DbaProviders.For(e) with { Recorders = new MySqlRecorderFactory(hostTag) },
            _ => DbaProviders.For(e),
        });
        return factory.CreateAsync(key ?? db, db.ConnectionString, db.Engine, 60, false, CancellationToken.None);
    }

    private static DbaRecordingStartRequest Start(int sampleMs = 100) => new(0, false, true, true, sampleMs);

    /// <summary>Polls until <paramref name="done"/> holds for everything read so far, or the deadline.</summary>
    private static async Task<List<DbaCapturedStatement>> PollUntilAsync(
        DbaRecorderRegistry registry, string id, Func<IReadOnlyList<DbaCapturedStatement>, bool> done, List<DbaAggregateDelta>? aggregates = null)
    {
        var all = new List<DbaCapturedStatement>();
        long cursor = 0;
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            var poll = registry.Poll(id, cursor, 2000);
            all.AddRange(poll.Events);
            aggregates?.AddRange(poll.Aggregates);
            cursor = poll.NextSeq;
            if (done(all))
                return all;
            await Task.Delay(250);
        }
        return all;
    }

    private static async Task RunPlainAsync(DbaTestDb db, string sql)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Marker(BifrostDbProvider engine, string tag, int n) => engine switch
    {
        BifrostDbProvider.PostgreSql => $"/* {tag}-{n} */ SELECT pg_sleep(0.6), {n}",
        // total has no index: a full scan, which MySQL reports as examined rows with no index used.
        BifrostDbProvider.MySql => $"/* {tag}-{n} */ SELECT id, {n} FROM orders WHERE total > 999.4",
        _ => $"/* {tag}-{n} */ SELECT COUNT(*), {n} FROM orders WHERE status = N'open'",
    };

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task Marker_statements_are_captured_from_the_server_and_the_panes_own_queries_are_not(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-recording");
        await using var registry = new DbaRecorderRegistry();
        var session = await SessionAsync(db, registry, TestHostTag());
        var started = await registry.StartAsync(session, Start(), CancellationToken.None);
        started.ServerCapture.Status.Should().NotBe(DbaStatus.Unavailable, started.ServerCapture.Unavailable?.Sentence);

        var tag = "dba-rec-" + Guid.NewGuid().ToString("N")[..12];
        var probeTag = "dba-probe-" + Guid.NewGuid().ToString("N")[..12];
        for (var n = 1; n <= 3; n++)
            await RunPlainAsync(db, Marker(engine, tag, n));
        // The pane's own connection (application name bifrostui-dba) runs a query too.
        await using (var own = await session.OpenAsync(CancellationToken.None))
        await using (var cmd = session.Command(own, engine == BifrostDbProvider.PostgreSql
                         ? $"/* {probeTag} */ SELECT pg_sleep(0.6)" : $"/* {probeTag} */ SELECT COUNT(*) FROM orders"))
            await cmd.ExecuteScalarAsync();
        // One more marker after the probe: once it is captured, the probe would have been too.
        await RunPlainAsync(db, Marker(engine, tag, 4));

        var events = await PollUntilAsync(registry, started.RecordingId,
            all => Enumerable.Range(1, 4).All(n => all.Any(e => e.Source == "server" && e.Text.Contains($"{tag}-{n} ", StringComparison.Ordinal))));

        for (var n = 1; n <= 4; n++)
        {
            var hit = events.Where(e => e.Source == "server" && e.Text.Contains($"{tag}-{n} ", StringComparison.Ordinal)).ToArray();
            hit.Should().ContainSingle($"marker {n} is captured once (got: {string.Join(" | ", events.Select(e =>
                $"{e.Seq} {e.Source} {e.At} {e.DurationUs}us sampled={e.Sampled} session={e.SessionId} {e.Text[..Math.Min(60, e.Text.Length)]}"))})");
            hit[0].DurationUs.Should().BeGreaterThan(0);
            hit[0].Database.Should().Be(db.Name);
            hit[0].Fingerprint.Should().MatchRegex("^f:[0-9a-f]{16}$");
        }
        events.Should().NotContain(e => e.Text.Contains(probeTag, StringComparison.Ordinal), "DBA connections are excluded");
        if (engine == BifrostDbProvider.PostgreSql)
            events.Where(e => e.Text.Contains(tag, StringComparison.Ordinal)).Should().AllSatisfy(e => e.Sampled.Should().BeTrue());
        if (engine == BifrostDbProvider.MySql)
        {
            var first = events.First(e => e.Text.Contains($"{tag}-1 ", StringComparison.Ordinal));
            first.RowsExamined.Should().Be(20000, "the scan reads every order");
            first.NoIndexUsed.Should().BeTrue();
            first.Rows.Should().Be(20, "20 of the 20000 orders have total 999.5");
        }

        var stop = await registry.StopAsync(started.RecordingId);
        if (engine == BifrostDbProvider.SqlServer)
        {
            stop.Cleanup.Should().Be(DbaCleanupOutcome.Dropped);
            (await CountSessionsAsync(db, started.RecordingId)).Should().Be(0);
        }
    }

    /// <summary>
    /// A server event carries the time its statement finished, not the time the recorder read it:
    /// on a slow server a read lags by seconds, and the api event that sent the statement then
    /// never pairs. Marker 2 runs right after a read, so the next read comes about one sample interval
    /// (2.5 s) later: well past the 1 s the check allows.
    /// </summary>
    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task A_server_event_is_stamped_when_its_statement_finished_not_when_the_recorder_read_it(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-rec-time");
        await using var registry = new DbaRecorderRegistry();
        var session = await SessionAsync(db, registry, TestHostTag());
        var started = await registry.StartAsync(session, Start(sampleMs: 2500), CancellationToken.None);
        started.ServerCapture.Status.Should().NotBe(DbaStatus.Unavailable, started.ServerCapture.Unavailable?.Sentence);

        var tag = "dba-time-" + Guid.NewGuid().ToString("N")[..12];
        bool Has(IReadOnlyList<DbaCapturedStatement> all, int n) =>
            all.Any(e => e.Source == "server" && e.Text.Contains($"{tag}-{n} ", StringComparison.Ordinal));
        // Marker 1 shows up right after a read; marker 2 then waits most of an interval for the next.
        await RunPlainAsync(db, Marker(engine, tag, 1));
        (await PollUntilAsync(registry, started.RecordingId, all => Has(all, 1))).Should().Contain(e => e.Text.Contains($"{tag}-1 ", StringComparison.Ordinal));

        var sent = DateTimeOffset.UtcNow;
        await RunPlainAsync(db, Marker(engine, tag, 2));
        var returned = DateTimeOffset.UtcNow;
        var events = await PollUntilAsync(registry, started.RecordingId, all => Has(all, 2));

        var hit = events.Where(e => e.Source == "server" && e.Text.Contains($"{tag}-2 ", StringComparison.Ordinal)).ToArray();
        hit.Should().ContainSingle();
        var at = DateTimeOffset.Parse(hit[0].At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        // The server finished it between the send and the return; 1 s covers clock granularity.
        at.Should().BeOnOrAfter(sent - TimeSpan.FromSeconds(1)).And.BeOnOrBefore(returned + TimeSpan.FromSeconds(1),
            $"marker 2 returned at {returned:O}; the recorder read it later");
    }

    private static async Task<int> CountSessionsAsync(DbaTestDb db, string recordingId) =>
        Convert.ToInt32(await db.ScalarAsync(
            $"SELECT COUNT(*) FROM sys.server_event_sessions WHERE name LIKE N'bifrostui[_]rec[_]%[_]{recordingId[..8]}'"), CultureInfo.InvariantCulture);

    [SkippableFact]
    public async Task SqlServer_a_lease_without_polls_stops_the_recording_and_drops_its_session()
    {
        SkipUnlessConfigured(BifrostDbProvider.SqlServer);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-rec-lease");
        await using var registry = new DbaRecorderRegistry(new DbaRecorderRegistryOptions
        {
            Lease = TimeSpan.FromSeconds(2),
            TickInterval = TimeSpan.FromMilliseconds(250),
        });
        var session = await SessionAsync(db, registry, TestHostTag());
        var started = await registry.StartAsync(session, Start(), CancellationToken.None);
        (await CountSessionsAsync(db, started.RecordingId)).Should().Be(1, "the recording created its session");

        var until = DateTime.UtcNow + Deadline;
        while (registry.List().Recordings.Single().State == DbaRecordingState.Running && DateTime.UtcNow < until)
            await Task.Delay(250);

        var poll = registry.Poll(started.RecordingId, 0, 10);
        poll.State.Should().Be(DbaRecordingState.Stopped);
        poll.StopReason.Should().Be(DbaStopReason.Lease);
        // The recording reads Stopped as soon as the lease stops it; the drop runs after that,
        // on its own connection. Wait for the drop, not for a fixed time.
        var sessions = await CountSessionsAsync(db, started.RecordingId);
        while (sessions != 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(250);
            sessions = await CountSessionsAsync(db, started.RecordingId);
        }
        sessions.Should().Be(0, "the lease stop drops the recording's session");
    }

    /// <summary>An owner standing for another bifrostui process (its liveness is the test's to say).</summary>
    private static XeSessionOwner OtherProcess() =>
        new(Random.Shared.Next(1, int.MaxValue), (uint)Random.Shared.Next(), (uint)Random.Shared.Next());

    [SkippableFact]
    public async Task SqlServer_the_capability_sweep_drops_sessions_whose_owner_is_gone_and_keeps_live_owners_ones()
    {
        SkipUnlessConfigured(BifrostDbProvider.SqlServer);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-rec-sweep");
        var host = TestHostTag();
        var otherHost = TestHostTag();
        var self = OtherProcess();
        var live = OtherProcess();
        var gone = OtherProcess();
        var leaked = SqlServerXeSql.SessionName(host, self, "aaaaaaaa00000001");
        var owned = SqlServerXeSql.SessionName(host, self, "bbbbbbbb00000002");
        var otherLive = SqlServerXeSql.SessionName(host, live, "eeeeeeee00000005");
        var otherGone = SqlServerXeSql.SessionName(host, gone, "ffffffff00000006");
        var legacy = SqlServerXeSql.Prefix + host + "_99999999";
        var otherRunning = SqlServerXeSql.SessionName(otherHost, gone, "cccccccc00000003");
        var otherStopped = SqlServerXeSql.SessionName(otherHost, live, "dddddddd00000004");
        string[] all = [leaked, owned, otherLive, otherGone, legacy, otherRunning, otherStopped];
        try
        {
            // Sessions created outside any recorder of this process: a crashed bifrostui's, an
            // older build's, and another live window's.
            foreach (var name in all)
                await db.ExecuteAsync(SqlServerXeSql.CreateAndStart(name, 0, 1, 1, false, false));
            await db.ExecuteAsync($"ALTER EVENT SESSION [{otherStopped}] ON SERVER STATE = STOP");

            var factory = new SqlServerRecorderFactory(host, self, o => o != gone);
            await using var registry = new DbaRecorderRegistry();
            var session = await SessionAsync(db, registry, host);
            var swept = await factory.SweepAsync(session, [owned], CancellationToken.None);

            var left = await NamesAsync(db, host, otherHost);
            left.Should().BeEquivalentTo([owned, otherLive, otherRunning],
                "a session its registry holds, one a live process owns and another host's young running one stay; " +
                "this process's unheld one, a gone owner's, an older build's and a stopped one are dropped");
            swept.DroppedSessions.Should().BeGreaterThanOrEqualTo(4);
        }
        finally
        {
            foreach (var name in all)
                await db.ExecuteAsync($"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{name}') DROP EVENT SESSION [{name}] ON SERVER");
        }
    }

    /// <summary>
    /// Two bifrostui windows of one user on one machine (one host tag, two processes): each one's
    /// capability sweep keeps the other's live recording, and the survivor's sweep drops the
    /// recording of the one whose process ended without stopping it.
    /// </summary>
    [SkippableFact]
    public async Task SqlServer_two_processes_recording_on_one_host_keep_each_other_s_sessions_until_one_is_gone()
    {
        SkipUnlessConfigured(BifrostDbProvider.SqlServer);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-rec-crash");
        var host = TestHostTag();
        var a = OtherProcess();
        var b = OtherProcess();
        var aGone = false;
        bool IsAlive(XeSessionOwner o) => o != a || !aGone;
        var first = new DbaRecorderRegistry();
        await using var second = new DbaRecorderRegistry();
        var firstSession = await SessionAsync(db, first, host, owner: a, isAlive: IsAlive);
        var secondSession = await SessionAsync(db, second, host, owner: b, isAlive: IsAlive);
        var one = await first.StartAsync(firstSession, Start(), CancellationToken.None);
        var two = await second.StartAsync(secondSession, Start(), CancellationToken.None);

        await firstSession.Provider.Recorders.SweepAsync(firstSession, first.OwnedServerSessions(), CancellationToken.None);
        await secondSession.Provider.Recorders.SweepAsync(secondSession, second.OwnedServerSessions(), CancellationToken.None);
        (await CountSessionsAsync(db, one.RecordingId)).Should().Be(1, "the second window's sweep keeps the first's live recording");
        (await CountSessionsAsync(db, two.RecordingId)).Should().Be(1, "the first window's sweep keeps the second's live recording");

        // A crash: the first window's process ends and nothing stops its recorder.
        aGone = true;
        await secondSession.Provider.Recorders.SweepAsync(secondSession, second.OwnedServerSessions(), CancellationToken.None);
        (await CountSessionsAsync(db, one.RecordingId)).Should().Be(0, "its owner is gone");
        (await CountSessionsAsync(db, two.RecordingId)).Should().Be(1);
        await first.DisposeAsync();
    }

    private static async Task<List<string>> NamesAsync(DbaTestDb db, params string[] hosts)
    {
        var names = new List<string>();
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sys.server_event_sessions WHERE name LIKE N'bifrostui[_]rec[_]%'";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var name = r.GetString(0);
            if (hosts.Any(h => SqlServerXeSql.IsHost(name, h)))
                names.Add(name);
        }
        return names;
    }

    [SkippableFact]
    public async Task Postgres_statements_deltas_count_a_fast_marker_when_pg_stat_statements_is_loaded()
    {
        SkipUnlessConfigured(BifrostDbProvider.PostgreSql);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.PostgreSql, "dba-rec-pgss");
        try { await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements"); }
        catch (DbException) { /* not installable here: the probe below takes the other branch */ }
        await using var registry = new DbaRecorderRegistry();
        var session = await SessionAsync(db, registry);
        var started = await registry.StartAsync(session, Start(), CancellationToken.None);

        var loaded = session.Capabilities.Has(DbaCapabilityFlags.PgStatStatements) && session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded);
        if (!loaded)
        {
            started.ServerCapture.Partial.Should().Contain(p => p.Code == DbaReasonCode.ExtensionMissing && p.Sentence == PostgresRecorder.NoStatementsSentence);
            return;
        }

        var tag = "dba-fast-" + Guid.NewGuid().ToString("N")[..12];
        for (var i = 0; i < 5; i++)
            await RunPlainAsync(db, $"/* {tag} */ SELECT id FROM customers WHERE id = {i + 1}");
        var aggregates = new List<DbaAggregateDelta>();
        await PollUntilAsync(registry, started.RecordingId, _ => aggregates.Any(a => a.Text.Contains(tag, StringComparison.Ordinal)), aggregates);
        var hit = aggregates.Where(a => a.Text.Contains(tag, StringComparison.Ordinal)).ToArray();
        hit.Should().NotBeEmpty("pg_stat_statements counts statements sampling can miss");
        hit.Sum(a => a.Calls).Should().Be(5);
        aggregates.Should().NotContain(a => a.Text.Contains("pg_stat_activity", StringComparison.Ordinal), "the recorder's own reads are left out");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MySql_full_history_turned_on_for_a_recording_is_turned_off_again_when_it_ends(bool byDispose)
    {
        SkipUnlessConfigured(BifrostDbProvider.MySql);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.MySql, "dba-rec-history");
        var original = (string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql);
        try
        {
            await db.ExecuteAsync(MySqlHistoryLong.OffSql);
            var registry = new DbaRecorderRegistry();
            var key = new object();
            var session = await SessionAsync(db, registry, TestHostTag(), key: key);

            var preview = await session.Provider.Ddl.RenderAsync(session,
                new DbaDdlPreviewRequest("mysql-history-long-on", [], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);
            preview.Data!.Statements.Should().Equal(MySqlHistoryLong.OnSql);
            preview.Data.CanApply.Should().BeTrue(preview.Data.CannotApplyReason);
            await DbaDdlExecutor.ExecuteAsync(session, preview.Data, CancellationToken.None);
            ((string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql)).Should().Be("YES");

            var started = await registry.StartAsync(session, Start(), CancellationToken.None);
            var sweep = await session.Provider.Recorders.SweepAsync(session, registry.OwnedServerSessions(), CancellationToken.None);
            sweep.MysqlHistoryLongLeftOn.Should().BeFalse("a live recording will turn it off");

            if (byDispose)
                await registry.DisposeAsync();
            else
                (await registry.StopAsync(started.RecordingId)).Cleanup.Should().Be(DbaCleanupOutcome.Dropped);

            ((string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql)).Should().Be("NO");
            if (!byDispose)
                await registry.DisposeAsync();
        }
        finally
        {
            await db.ExecuteAsync(original == "YES" ? MySqlHistoryLong.OnSql : MySqlHistoryLong.OffSql);
        }
    }

    [SkippableFact]
    public async Task MySql_the_sweep_reports_full_history_left_on_with_no_recording()
    {
        SkipUnlessConfigured(BifrostDbProvider.MySql);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.MySql, "dba-rec-lefton");
        var original = (string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql);
        try
        {
            await using var registry = new DbaRecorderRegistry();
            var session = await SessionAsync(db, registry, TestHostTag());
            await db.ExecuteAsync(MySqlHistoryLong.OnSql);
            (await session.Provider.Recorders.SweepAsync(session, [], CancellationToken.None)).MysqlHistoryLongLeftOn.Should().BeTrue();
            await db.ExecuteAsync(MySqlHistoryLong.OffSql);
            (await session.Provider.Recorders.SweepAsync(session, [], CancellationToken.None)).MysqlHistoryLongLeftOn.Should().BeFalse();
        }
        finally
        {
            await db.ExecuteAsync(original == "YES" ? MySqlHistoryLong.OnSql : MySqlHistoryLong.OffSql);
        }
    }

    /// <summary>
    /// Two bifrostui windows (two registries, one server): the first turns full history on for
    /// its recording, the second records too. The second's sweep must not call it "left on" while
    /// the first records, and the first's stop must not turn it off under the second's recording.
    /// Once neither records, the sweep reports it left on.
    /// </summary>
    [SkippableFact]
    public async Task MySql_full_history_is_neither_reported_left_on_nor_turned_off_while_another_window_records()
    {
        SkipUnlessConfigured(BifrostDbProvider.MySql);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.MySql, "dba-rec-hl-two");
        var original = (string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql);
        var scope = TestHostTag();
        try
        {
            await db.ExecuteAsync(MySqlHistoryLong.OffSql);
            await using var firstRegistry = new DbaRecorderRegistry();
            await using var secondRegistry = new DbaRecorderRegistry();
            var first = await SessionAsync(db, firstRegistry, scope, key: new object());
            var second = await SessionAsync(db, secondRegistry, scope, key: new object());
            var preview = await first.Provider.Ddl.RenderAsync(first,
                new DbaDdlPreviewRequest("mysql-history-long-on", [], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);
            await DbaDdlExecutor.ExecuteAsync(first, preview.Data!, CancellationToken.None);

            var one = await firstRegistry.StartAsync(first, Start(), CancellationToken.None);
            (await second.Provider.Recorders.SweepAsync(second, secondRegistry.OwnedServerSessions(), CancellationToken.None))
                .MysqlHistoryLongLeftOn.Should().BeFalse("the first window's live recording will turn it off");

            var two = await secondRegistry.StartAsync(second, Start(), CancellationToken.None);
            var stopped = await firstRegistry.StopAsync(one.RecordingId);
            stopped.Cleanup.Should().Be(DbaCleanupOutcome.NothingToDrop);
            ((string?)await db.ScalarAsync(MySqlHistoryLong.ReadSql)).Should().Be("YES", "the second window still records with it");

            await secondRegistry.StopAsync(two.RecordingId);
            await secondRegistry.DisposeAsync();
            await firstRegistry.DisposeAsync();
            (await second.Provider.Recorders.SweepAsync(second, [], CancellationToken.None))
                .MysqlHistoryLongLeftOn.Should().BeTrue("no recording uses it any more and none will turn it off");
        }
        finally
        {
            await db.ExecuteAsync(original == "YES" ? MySqlHistoryLong.OnSql : MySqlHistoryLong.OffSql);
        }
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    [InlineData(BifrostDbProvider.Sqlite)]
    public async Task BifrostQL_reads_during_a_recording_come_back_as_api_events_paired_with_the_server(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-rec-api");
        await using var registry = new DbaRecorderRegistry();
        var session = await SessionAsync(db, registry, TestHostTag());
        var started = await registry.StartAsync(session, Start(), CancellationToken.None);

        await using var app = await GraphQlHostAsync(db, registry);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string query = """{"query":"query { orders(filter: { customer_id: { _eq: 7 } }) { data { id total } } }"}""";
        using var response = await client.PostAsync("/graphql", new StringContent(query, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        body.Should().NotContain("\"errors\"");

        var server = engine != BifrostDbProvider.Sqlite;
        // The pair's link sits on whichever half arrived second: the api event when the server's
        // measurement came first (the sampler ran ahead of a client still reading its rows, as
        // on a loaded host), the server event otherwise. The UI and the workload source read
        // both; so does this test.
        var events = await PollUntilAsync(registry, started.RecordingId, all =>
            all.Any(e => e.Source == "api") && (!server || Pairs(all).Any()));

        var api = events.Where(e => e.Source == "api").ToArray();
        api.Should().NotBeEmpty();
        api[0].GraphQlPath.Should().Be("orders");
        api[0].Text.Should().Contain("orders");
        api[0].Rows.Should().BeGreaterThan(0);
        api[0].Database.Should().NotBeNull();
        if (server)
        {
            var pairs = Pairs(events).ToArray();
            pairs.Should().NotBeEmpty($"a server event pairs with the api event (got {string.Join(" | ", events.Select(e =>
                $"{e.Seq} {e.Source} {e.At} {e.DurationUs}us db={e.Database} s={e.SessionId} ->{e.CorrelatedSeq} {Flat(e.Text)}"))})");
            pairs[0].Api.GraphQlPath.Should().Be("orders");
        }
    }

    /// <summary>Every (api, server) pair in <paramref name="events"/>, whichever half carries the link.</summary>
    private static IEnumerable<(DbaCapturedStatement Api, DbaCapturedStatement Server)> Pairs(IReadOnlyList<DbaCapturedStatement> events)
    {
        var bySeq = events.ToDictionary(e => e.Seq);
        foreach (var e in events)
        {
            if (e.CorrelatedSeq is not { } other || !bySeq.TryGetValue(other, out var partner))
                continue;
            if (e.Source == "api" && partner.Source == "server")
                yield return (e, partner);
            else if (e.Source == "server" && partner.Source == "api")
                yield return (partner, e);
        }
    }

    /// <summary>One line of at most 120 characters, for failure messages.</summary>
    private static string Flat(string text)
    {
        var flat = string.Join(' ', text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return flat[..Math.Min(120, flat.Length)];
    }

    private static async Task<WebApplication> GraphQlHostAsync(DbaTestDb db, DbaRecorderRegistry registry)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        }).Build();
        builder.Services.AddRouting();
        builder.Services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .BindConnectionString(db.ConnectionString)
            .BindProvider(DbaCapabilities.EngineName(db.Engine)));
        // The UI host's registration (BifrostUiWebHost): the observer feeds the registry.
        builder.Services.AddSingleton<IDbaWorkloadSink>(registry);
        builder.Services.AddSingleton<IQueryObserver>(sp => new DbaRecordingObserver(sp.GetRequiredService<IDbaWorkloadSink>()));
        var app = builder.Build();
        app.UseBifrostQL();
        await app.StartAsync();
        return app;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RecordingCollection
{
    public const string Name = "dba-recording";
}
