using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The storm: players hammer every front door while the game master migrates, tightens and
/// loosens policy and fires reloads by every trigger. Every answer is checked against the policy
/// states that were live while it ran (the last acknowledged one when it started through the
/// newest attempted one when it ended): it must be exactly right under one of them, or a
/// documented refusal. Then the session and pool accounting must come back to zero, and a host
/// stopped mid-storm must shut down within its shutdown timeout.
/// </summary>
public sealed class ReloadChaosStormTests
{
    public static TheoryData<ChaosEngine> Engines => ReloadChaosTests.Engines;

    public static TheoryData<ChaosEngine, int> SoakCases
    {
        get
        {
            var data = new TheoryData<ChaosEngine, int>();
            foreach (var engine in new[] { ChaosEngine.Postgres, ChaosEngine.SqlServer, ChaosEngine.MySql, ChaosEngine.Sqlite })
                foreach (var seed in new[] { 7, 1337, 90210 })
                    data.Add(engine, seed);
            return data;
        }
    }

    /// <summary>A short, fixed storm in the scenario tier: one seed, few steps, every engine.</summary>
    [SkippableTheory]
    [Trait("Category", "Scenario")]
    [MemberData(nameof(Engines))]
    public Task A_short_storm_never_mixes_leaks_hangs_or_leaks_sessions(ChaosEngine engine)
        => RunStormAsync(engine, seed: 42, steps: 6, stopMidStorm: false);

    /// <summary>The soak: longer storms on pinned seeds (release tier only).</summary>
    [SkippableTheory]
    [Trait("Category", "Fuzz")]
    [MemberData(nameof(SoakCases))]
    public Task A_seeded_storm_never_mixes_leaks_hangs_or_leaks_sessions(ChaosEngine engine, int seed)
        => RunStormAsync(engine, seed, steps: 30, stopMidStorm: false);

    /// <summary>Stop the host while the storm runs: it must shut down within its shutdown timeout.</summary>
    [SkippableTheory]
    [Trait("Category", "Scenario")]
    [MemberData(nameof(Engines))]
    public Task Stopping_the_host_mid_storm_shuts_down_cleanly_within_the_timeout(ChaosEngine engine)
        => RunStormAsync(engine, seed: 4242, steps: 3, stopMidStorm: true);

    // ======================================================================== the storm

    /// <summary>The policy states the game master has made live, by version.</summary>
    private sealed class Timeline
    {
        private readonly object _gate = new();
        private readonly List<(Oracle.PolicyState State, bool DropPending)> _states = new() { (Oracle.Open, false) };
        private int _acked;

        public (int Acked, int Pending) Window()
        {
            lock (_gate)
                return (_acked, _states.Count - 1);
        }

        /// <summary>Starts a transition: requests from now on may see the new state.</summary>
        public void Propose(Oracle.PolicyState state, bool dropPending)
        {
            lock (_gate)
                _states.Add((state, dropPending));
        }

        /// <summary>The newest proposed state is now the one served.</summary>
        public void Ack()
        {
            lock (_gate)
                _acked = _states.Count - 1;
        }

        /// <summary>The proposal failed: the previous served state is served again, as a new version.</summary>
        public void Revert()
        {
            lock (_gate)
            {
                _states.Add((_states[_acked].State, false));
                _acked = _states.Count - 1;
            }
        }

        public Oracle.PolicyState Current
        {
            get
            {
                lock (_gate)
                    return _states[_acked].State;
            }
        }

        public IReadOnlyList<(Oracle.PolicyState State, bool DropPending)> Between(int from, int to)
        {
            lock (_gate)
                return _states.GetRange(from, to - from + 1).ToList();
        }
    }

    private sealed record Verdict(string Worker, string Door, int From, int To, string? Failure);

    private static async Task RunStormAsync(ChaosEngine engine, int seed, int steps, bool stopMidStorm)
    {
        Skip.IfNot(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));
        await using var db = await ChaosDatabase.CreateAsync(engine, $"reload chaos storm {seed}");
        var host = await ChaosHost.StartAsync(db);
        var hostDisposed = false;
        try
        {
            var random = new Random(seed);
            var timeline = new Timeline();
            var verdicts = new ConcurrentQueue<Verdict>();
            var poolSamples = new ConcurrentQueue<long>();
            using var stop = new CancellationTokenSource();

            // ---- players: two per world, each with a session on every door
            var personas = new[] { ChaosHost.Ash, ChaosHost.Drift, ChaosHost.Ash, ChaosHost.Drift };
            var sessions = new List<PlayerSession>();
            foreach (var p in personas)
                sessions.Add(await PlayerSession.OpenAsync(host, p));

            // Every worker has finished at least one full round before the game master starts,
            // and at least one more before the host is stopped: a barrier, not a sleep.
            var firstRound = new CountdownEvent(sessions.Count);
            var roundsDone = new int[sessions.Count];
            var workers = sessions.Select((session, index) => Task.Run(async () =>
            {
                var chunked = index % 2 == 0;
                while (!stop.IsCancellationRequested)
                {
                    var (from, _) = timeline.Window();
                    IReadOnlyList<DoorAnswer> answers;
                    try
                    {
                        answers = await session.AskEveryDoorAsync(chunked);
                    }
                    catch (Exception ex) when (stopMidStorm && stop.IsCancellationRequested || stopMidStorm && IsTransport(ex))
                    {
                        // Unanswered, the server's close waits out its 5 s handshake timeout.
                        await AnswerCloseQuietlyAsync(session);
                        return;
                    }
                    var (_, to) = timeline.Window();
                    var live = timeline.Between(from, to);
                    foreach (var answer in answers)
                    {
                        var ok = live.Any(s => Oracle.Check(answer, session.Persona, s.State) is null)
                                 || (answer.Rows is null && (answer.Refusal!.Contains("schema was reloaded", StringComparison.OrdinalIgnoreCase)
                                                             || live.Any(s => s.DropPending)));
                        verdicts.Enqueue(new Verdict(session.Persona.User + "#" + index, answer.Door, from, to,
                            ok ? null : string.Join(" | ", live.Select(s => Oracle.Check(answer, session.Persona, s.State)))));
                    }
                    if (Interlocked.Increment(ref roundsDone[index]) == 1)
                        firstRound.Signal();
                }
            })).ToList();
            firstRound.Wait(TimeSpan.FromSeconds(120)).Should().BeTrue("every player finished a first round");

            // ---- the game master
            var moodPresent = false;
            for (var step = 0; step < steps; step++)
            {
                if (stopMidStorm && step == steps - 1)
                    break;
                var action = random.Next(6);
                var current = timeline.Current;
                switch (action)
                {
                    case 0 or 1: // tighten or loosen policy, reload by a random trigger
                    {
                        var next = new Oracle.PolicyState(random.Next(2) == 0, random.Next(2) == 0);
                        timeline.Propose(next, false);
                        host.Policy.TenantFiltered = next.TenantFiltered;
                        host.Policy.DenySecretToken = next.SecretDenied;
                        await TriggerAsync(host, db, random, timeline);
                        break;
                    }
                    case 2: // migration: add or drop players.mood, then reload
                    {
                        var dropping = moodPresent;
                        timeline.Propose(current, dropPending: dropping);
                        await db.ExecuteAllAsync(dropping ? GameWorld.Migrations.DropMood(engine) : GameWorld.Migrations.AddMood(engine));
                        moodPresent = !moodPresent;
                        await TriggerAsync(host, db, random, timeline);
                        break;
                    }
                    case 3: // burst of 20 triggers at once
                    {
                        var next = new Oracle.PolicyState(!current.TenantFiltered, current.SecretDenied);
                        timeline.Propose(next, false);
                        host.Policy.TenantFiltered = next.TenantFiltered;
                        var loads = host.Policy.Loads;
                        // The first trigger's reload is parked in its metadata read until all
                        // twenty are in, so "at once" is a fact, not a timing hope.
                        var parked = host.Policy.HoldNextLoad();
                        var requested = host.Reloads.Requests;
                        var burst = new List<Task<bool>> { host.ReloadViaHttpAsync().ContinueWith(t => t.Result.Status == HttpStatusCode.OK) };
                        await parked.WaitAsync(TimeSpan.FromSeconds(60));
                        burst.AddRange(Enumerable.Range(1, 19).Select(i => i % 2 == 0
                            ? host.ReloadViaHttpAsync().ContinueWith(t => t.Result.Status == HttpStatusCode.OK)
                            : host.ReloadViaHostAsync().ContinueWith(t => t.Result.Succeeded)));
                        await host.Reloads.WaitForRequestsAsync(requested + 20).WaitAsync(TimeSpan.FromSeconds(60));
                        host.Policy.Release();
                        var results = await Task.WhenAll(burst).WaitAsync(TimeSpan.FromSeconds(120));
                        results.Should().OnlyContain(ok => ok);
                        (host.Policy.Loads - loads).Should().BeInRange(1, 2, "a burst of 20 runs at most two reloads");
                        timeline.Ack();
                        break;
                    }
                    case 4: // a reload that fails: the policy store is down
                    {
                        timeline.Propose(new Oracle.PolicyState(!current.TenantFiltered, !current.SecretDenied), false);
                        host.Policy.TenantFiltered = !current.TenantFiltered;
                        host.Policy.DenySecretToken = !current.SecretDenied;
                        host.Policy.FailNextLoad();
                        var answer = await host.ReloadViaHttpAsync();
                        answer.Status.Should().Be(HttpStatusCode.ServiceUnavailable, answer.Body);
                        host.Policy.TenantFiltered = current.TenantFiltered;
                        host.Policy.DenySecretToken = current.SecretDenied;
                        timeline.Revert();
                        break;
                    }
                    default: // ResetSchema, then force the next load with a request
                    {
                        var next = new Oracle.PolicyState(current.TenantFiltered, !current.SecretDenied);
                        timeline.Propose(next, false);
                        host.Policy.DenySecretToken = next.SecretDenied;
                        var requested = host.Reloads.Requests;
                        host.ResetSchema();
                        // Unwaited, a Postgres listener's catch-up reload fell inside the next step
                        // and a burst counted it as a third load.
                        await host.LoadAfterResetAsync(requested);
                        timeline.Ack();
                        break;
                    }
                }
                if (await db.OpenServerSessionsAsync() is { } open)
                    poolSamples.Enqueue(open);
            }

            if (stopMidStorm)
            {
                // Everyone is mid-request: one more full round each after the last game-master step.
                var target = roundsDone.Select(r => r + 1).ToArray();
                using (var settle = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
                    while (roundsDone.Select((r, i) => r >= target[i]).Any(x => !x))
                        await Task.Delay(10, settle.Token);
                var watch = Stopwatch.StartNew();
                using var shutdown = new CancellationTokenSource(ChaosHost.ShutdownTimeout);
                await host.StopAsync(shutdown.Token).WaitAsync(ChaosHost.ShutdownTimeout + TimeSpan.FromSeconds(5));
                // Graceful, not merely bounded: every connection closes when the host asks, so the
                // stop ends before its timeout instead of aborting what is left at it. The pgwire,
                // RESP and LDAP loops and the binary WebSocket ignored the request, so every stop
                // here took the full 15 s, then RST the players' 16 sessions, and only a 5 s
                // allowance for the teardown after the abort stood between that and a failure on a
                // loaded runner.
                watch.Elapsed.Should().BeLessThan(ChaosHost.ShutdownTimeout,
                    "every front door closes its sessions when the host stops, so none is left for the timeout to abort");
                stop.Cancel();
                await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
                foreach (var s in sessions)
                    await DisposeQuietlyAsync(s);
                await host.DisposeAsync();
                hostDisposed = true;
                host.Logs.GetSnapshot().Should().NotContain(r => r.Level == LogLevel.Critical);
                host.Logs.GetSnapshot().Where(r => r.Level >= LogLevel.Error && r.Message.Contains("Unhandled", StringComparison.OrdinalIgnoreCase))
                    .Should().BeEmpty("no request crashed the host while it stopped");
            }
            else
            {
                stop.Cancel();
                await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(120));
                foreach (var s in sessions)
                    await s.DisposeAsync();
                await WaitForSessionsToCloseAsync(host);
                // Allowed: injected reload faults, and the documented drop-pending refusal (the
                // storm drops a column before its reload, so the old model's read fails in the
                // database; gRPC and MCP log that DATABASE_ERROR at Error).
                host.UnexpectedErrors("injected", "A database error occurred while processing the request.").Should().BeEmpty();
            }

            verdicts.Should().NotBeEmpty();
            verdicts.Where(v => v.Failure is not null).Take(10).Should().BeEmpty(
                $"every answer is right under a live model or a documented refusal (seed {seed})");
            poolSamples.Should().NotContain(n => n > ChaosDatabase.PoolCap + 4,
                "BifrostQL's pool stays under its cap (plus the listener and the probe)");
        }
        finally
        {
            if (!hostDisposed)
                await host.DisposeAsync();
        }
    }

    private static bool IsTransport(Exception ex)
        => ex is IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException
               or HttpRequestException or OperationCanceledException or EndOfStreamException
               or Npgsql.NpgsqlException or global::Grpc.Core.RpcException or ObjectDisposedException
               or InvalidOperationException or TimeoutException
           || ex.InnerException is { } inner && IsTransport(inner);

    private static async Task AnswerCloseQuietlyAsync(PlayerSession session)
    {
        try
        {
            await session.Binary.AnswerCloseAsync();
        }
        catch (Exception ex) when (IsTransport(ex))
        {
        }
    }

    private static async Task DisposeQuietlyAsync(PlayerSession session)
    {
        try
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (IsTransport(ex))
        {
        }
    }

    private static async Task TriggerAsync(ChaosHost host, ChaosDatabase db, Random random, Timeline timeline)
    {
        var kind = random.Next(db.Engine == ChaosEngine.Postgres ? 3 : 2);
        switch (kind)
        {
            case 0:
            {
                var answer = await host.ReloadViaHttpAsync();
                answer.Status.Should().Be(HttpStatusCode.OK, answer.Body);
                break;
            }
            case 1:
            {
                var result = await host.ReloadViaHostAsync();
                result.Succeeded.Should().BeTrue(result.Error);
                break;
            }
            default:
            {
                // NOTIFY: acknowledged once the listener's reload has joined the reloader and
                // finished, then an HTTP reload behind it has answered. Without the first wait a
                // notification the listener picked up late reloaded after this step, inside the
                // next one, and could consume that step's injected load failure (a 503 step
                // answered 200, seen under release-tier load).
                var requested = host.Reloads.Requests;
                await db.ExecuteAsync($"NOTIFY {ChaosHost.NotifyChannel}");
                await host.Reloads.WaitForCompletedAsync(requested + 1).WaitAsync(TimeSpan.FromSeconds(60));
                var answer = await host.ReloadViaHttpAsync();
                answer.Status.Should().Be(HttpStatusCode.OK, answer.Body);
                break;
            }
        }
        timeline.Ack();
    }

    private static async Task WaitForSessionsToCloseAsync(ChaosHost host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        IReadOnlyDictionary<string, int> open;
        while ((open = host.OpenSessions()).Values.Any(v => v != 0))
        {
            try
            {
                await Task.Delay(25, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                open.Should().OnlyContain(kv => kv.Value == 0, "every session is released after its client disconnects");
                throw;
            }
        }
        open.Keys.Should().Contain(new[] { "PgwireConnectionLimiter", "RespConnectionLimiter", "LdapConnectionLimiter" },
            "the accounting read real limiters");
    }
}
