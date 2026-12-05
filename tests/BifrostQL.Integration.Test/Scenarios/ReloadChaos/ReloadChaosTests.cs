using System.Net;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// ReloadChaos: a live game world whose schema and policies change while players hold open
/// sessions on every front door. Each fact forces one nasty interleaving deterministically
/// (gates on the reload's metadata read and on a request about to reach the database), then
/// checks every answer against the C# oracle: correct under the old model, correct under the
/// new one, or a documented refusal. Never a mix, never a leak after a tightening reload is
/// acknowledged, never a hang (every wait is bounded), and every session released at the end.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class ReloadChaosTests
{
    public static TheoryData<ChaosEngine> Engines => new() { ChaosEngine.Postgres, ChaosEngine.SqlServer, ChaosEngine.MySql, ChaosEngine.Sqlite };

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private static async Task<(ChaosDatabase Db, ChaosHost Host)> StartAsync(ChaosEngine engine, string purpose)
    {
        Skip.IfNot(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));
        var db = await ChaosDatabase.CreateAsync(engine, "reload chaos " + purpose);
        try
        {
            return (db, await ChaosHost.StartAsync(db));
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static void AssertAll(IEnumerable<DoorAnswer> answers, ChaosHost.Persona persona, Oracle.PolicyState state, string when)
    {
        var failures = answers.Select(a => Oracle.Check(a, persona, state)).Where(f => f is not null).ToList();
        failures.Should().BeEmpty($"{persona.User} {when}");
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_tightening_reload_closes_every_open_session_on_every_front_door(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "tighten");
        await using var _db = db;
        await using var _host = host;

        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);
        await using var drift = await PlayerSession.OpenAsync(host, ChaosHost.Drift);

        // Control: in the open world every door shows every player with their token, so the
        // absences asserted after the tightening are produced by the policy, not by the door.
        AssertAll(await ash.AskEveryDoorAsync(), ChaosHost.Ash, Oracle.Open, "before the tightening");
        AssertAll(await drift.AskEveryDoorAsync(chunkedUpload: true), ChaosHost.Drift, Oracle.Open, "before the tightening");
        var openHash = await host.CurrentSchemaHashAsync();

        host.Policy.TenantFiltered = true;
        host.Policy.DenySecretToken = true;
        var ack = await host.ReloadViaHttpAsync();
        ack.Status.Should().Be(HttpStatusCode.OK, ack.Body);
        ack.Changed.Should().BeTrue("the policy changed");
        ack.SchemaHash.Should().NotBe(openHash).And.Be(await host.CurrentSchemaHashAsync());

        // Acknowledged: from here on no door, open session or new, may show another world's
        // players or anyone's token.
        AssertAll(await ash.AskEveryDoorAsync(chunkedUpload: true), ChaosHost.Ash, Oracle.Tight, "on open sessions after the tightening");
        AssertAll(await drift.AskEveryDoorAsync(), ChaosHost.Drift, Oracle.Tight, "on open sessions after the tightening");
        await using (var fresh = await PlayerSession.OpenAsync(host, ChaosHost.Drift))
            AssertAll(await fresh.AskEveryDoorAsync(), ChaosHost.Drift, Oracle.Tight, "on new sessions after the tightening");

        // Loosening is a reload too, and the same sessions see the open world again.
        host.Policy.TenantFiltered = false;
        host.Policy.DenySecretToken = false;
        ack = await host.ReloadViaHttpAsync();
        ack.Status.Should().Be(HttpStatusCode.OK, ack.Body);
        ack.SchemaHash.Should().Be(openHash, "the same schema and metadata fingerprint the same");
        AssertAll(await ash.AskEveryDoorAsync(), ChaosHost.Ash, Oracle.Open, "after the loosening");

        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// Twenty triggers at once, from the HTTP trigger and from host code, while the first reload
    /// is parked inside its metadata read: exactly two reloads run (the parked one and one queued
    /// behind it), every caller gets an answer, and <c>schemaHash</c>/<c>changed</c> move exactly
    /// when the model or its metadata did. While the reload is parked, players keep the old world.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_burst_of_twenty_triggers_runs_at_most_two_reloads_and_the_hash_moves_only_on_change(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "burst");
        await using var _db = db;
        await using var _host = host;
        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);
        var openHash = await host.CurrentSchemaHashAsync();

        // A reload with nothing changed: same fingerprint, changed=false.
        var noop = await host.ReloadViaHttpAsync();
        noop.Status.Should().Be(HttpStatusCode.OK, noop.Body);
        noop.Changed.Should().BeFalse("nothing changed");
        noop.SchemaHash.Should().Be(openHash);

        host.Policy.TenantFiltered = true;
        var loadsBefore = host.Policy.Loads;
        var parked = host.Policy.HoldNextLoad();
        var first = host.ReloadViaHttpAsync();
        await parked.WaitAsync(Bound);

        // The reload is mid-flight: the old model is still the one served, on every door.
        AssertAll(await ash.AskEveryDoorAsync(), ChaosHost.Ash, Oracle.Open, "while the reload is parked");

        var requested = host.Reloads.Requests;
        var http = Enumerable.Range(0, 10).Select(_ => host.ReloadViaHttpAsync()).ToList();
        var hosted = Enumerable.Range(0, 9).Select(_ => host.ReloadViaHostAsync()).ToList();
        // Barrier: all nineteen have joined the reloader (the HTTP ones through the trigger).
        await host.Reloads.WaitForRequestsAsync(requested + 19).WaitAsync(Bound);
        // Every queued caller is waiting on the one queued reload, which cannot start while the
        // first is parked: still exactly one load since the burst began.
        host.Policy.Loads.Should().Be(loadsBefore + 1);
        host.Policy.Release();

        var firstAnswer = await first.WaitAsync(Bound);
        var httpAnswers = await Task.WhenAll(http).WaitAsync(Bound);
        var hostedAnswers = await Task.WhenAll(hosted).WaitAsync(Bound);

        host.Policy.Loads.Should().Be(loadsBefore + 2, "a burst of 20 coalesces into the running reload plus one queued");
        firstAnswer.Status.Should().Be(HttpStatusCode.OK, firstAnswer.Body);
        firstAnswer.Changed.Should().BeTrue("the tenant filter was added before the burst");
        var tightHash = firstAnswer.SchemaHash;
        tightHash.Should().NotBe(openHash);
        httpAnswers.Should().OnlyContain(a => a.Status == HttpStatusCode.OK && a.SchemaHash == tightHash && !a.Changed,
            "the queued reload read the same schema and metadata the first one swapped in");
        hostedAnswers.Should().OnlyContain(r => r.Succeeded && r.SchemaHash == tightHash && !r.Changed);
        (await host.CurrentSchemaHashAsync()).Should().Be(tightHash);

        AssertAll(await ash.AskEveryDoorAsync(), ChaosHost.Ash, Oracle.Tight with { SecretDenied = false }, "after the burst");
        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// A reload that fails (its metadata read throws, as a schema read colliding with DDL would)
    /// keeps the old model, reports 503 with the hash still served, logs one server fault, and is
    /// not retried: exactly one load ran for it. The next reload succeeds normally.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_failed_reload_keeps_the_old_model_reports_it_and_is_not_retried(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "failed reload");
        await using var _db = db;
        await using var _host = host;
        await using var drift = await PlayerSession.OpenAsync(host, ChaosHost.Drift);
        var openHash = await host.CurrentSchemaHashAsync();

        host.Policy.TenantFiltered = true;
        host.Policy.DenySecretToken = true;
        host.Policy.FailNextLoad();
        var loads = host.Policy.Loads;
        var failed = await host.ReloadViaHttpAsync();

        failed.Status.Should().Be(HttpStatusCode.ServiceUnavailable, failed.Body);
        failed.StatusText.Should().Be("failed");
        failed.SchemaHash.Should().Be(openHash, "the kept model is the one reported");
        failed.Body.Should().NotContain("injected", "the cause goes to the log, not the wire");
        host.Policy.Loads.Should().Be(loads + 1, "a failed reload is never retried");
        (await host.CurrentSchemaHashAsync()).Should().Be(openHash);
        AssertAll(await drift.AskEveryDoorAsync(), ChaosHost.Drift, Oracle.Open, "after the failed reload");
        // The cause is logged through BifrostErrorSink, whose logger is process-wide (first host to
        // attach wins), so this host's own log is not where it lands in a shared test process.
        // The host-code trigger reports the same failure without the cause.
        host.Policy.FailNextLoad();
        var hostFailed = await host.ReloadViaHostAsync();
        hostFailed.Succeeded.Should().BeFalse();
        hostFailed.Error.Should().NotContain("injected");
        hostFailed.SchemaHash.Should().Be(openHash);
        host.Policy.Loads.Should().Be(loads + 2);

        var retry = await host.ReloadViaHttpAsync();
        retry.Status.Should().Be(HttpStatusCode.OK, retry.Body);
        retry.Changed.Should().BeTrue();
        AssertAll(await drift.AskEveryDoorAsync(), ChaosHost.Drift, Oracle.Tight, "after the next reload");
        host.UnexpectedErrors("injected").Should().BeEmpty();
    }

    /// <summary>
    /// <c>ResetSchema</c> (the desktop UI switching connection) lands while a reload is parked:
    /// the reload's model is discarded and the trigger answers 409 superseded; the next request
    /// loads the schema afresh, under the policy as it is now.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_reset_that_overtakes_a_reload_supersedes_it_with_409(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "superseded");
        await using var _db = db;
        await using var _host = host;
        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);

        var parked = host.Policy.HoldNextLoad();
        var reload = host.ReloadViaHttpAsync();
        await parked.WaitAsync(Bound);
        host.Policy.TenantFiltered = true;
        var requested = host.Reloads.Requests;
        host.ResetSchema();
        host.Policy.Release();

        var answer = await reload.WaitAsync(Bound);
        answer.Status.Should().Be(HttpStatusCode.Conflict, answer.Body);
        answer.StatusText.Should().Be("superseded");

        // Unwaited, a Postgres listener's catch-up reload swapped the model in the middle of the
        // doors below and RESP answered TRYAGAIN (CI, v0.4.37).
        await host.LoadAfterResetAsync(requested);

        // The reset dropped the model; the load forced above read the policy as it is now, tenant filter included.
        AssertAll(await ash.AskEveryDoorAsync(), ChaosHost.Ash, Oracle.Tight with { SecretDenied = false }, "after the reset");
        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// A request parked just before it reaches the database while a tightening reload is swapped
    /// in underneath it finishes on the model it started with, whole: GraphQL (two root fields
    /// on one model), RESP and gRPC. The very next request is served by the tightened model.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_request_in_flight_across_a_tightening_reload_answers_wholly_on_one_model(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "in flight");
        await using var _db = db;
        await using var _host = host;
        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);

        async Task<DoorAnswer> Straddle(Func<Task<DoorAnswer>> request)
        {
            var entered = host.Gate.Arm(c => RequestGate.IsUser(c, "ash", "players"));
            var running = request();
            await entered.WaitAsync(Bound);
            host.Policy.TenantFiltered = !host.Policy.TenantFiltered;
            host.Policy.DenySecretToken = !host.Policy.DenySecretToken;
            var ack = await host.ReloadViaHttpAsync().WaitAsync(Bound);
            ack.Status.Should().Be(HttpStatusCode.OK, ack.Body);
            host.Gate.Release();
            return await running.WaitAsync(Bound);
        }

        // Each door's single request is parked while the policy flips (Open -> Tight, then back):
        // the parked request is answered wholly by the state it started on (or refused with the
        // retryable "schema was reloaded"), and the next request by the new state.
        var doors = new (string Name, Func<Task<DoorAnswer>> Ask)[]
        {
            ("graphql", () => ash.GraphQlAsync(PlayerSession.WideGraphQl)),
            ("binary", () => ash.BinaryAsync(PlayerSession.WideGraphQl, chunkedUpload: true)),
            ("pgwire explicit", () => ash.PgAsync("SELECT id, handle, secret_token FROM players")),
            ("pgwire star", () => ash.PgAsync("SELECT * FROM players")),
            ("resp mget", () => ash.RespMGetAsync()),
            ("ldap", () => ash.LdapAsync()),
            ("grpc list", () => ash.GrpcListAsync()),
            ("grpc stream", () => ash.GrpcStreamAsync()),
            ("mcp", () => ash.McpAsync()),
        };
        // Every door starts from Open (a door that names the secret is refused before it reaches
        // the database once the policy is tight, so it could not be parked there).
        var failures = new List<string>();
        foreach (var (name, ask) in doors)
        {
            var parked = await Straddle(ask);
            if (Oracle.CheckEither(parked, ChaosHost.Ash, Oracle.Open, Oracle.Open) is { } f1)
                failures.Add($"{name} parked across Open->Tight: {f1}");
            if (Oracle.Check(await ask(), ChaosHost.Ash, Oracle.Tight) is { } f2)
                failures.Add($"{name} after Open->Tight: {f2}");
            host.Policy.TenantFiltered = false;
            host.Policy.DenySecretToken = false;
            (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);
        }
        failures.Should().BeEmpty();
        host.Policy.TenantFiltered = true;
        host.Policy.DenySecretToken = true;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);

        // Two root fields in one GraphQL request share one model, even when the reload lands
        // between their executions.
        var entered = host.Gate.Arm(c => RequestGate.IsUser(c, "ash", "players"));
        var both = host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id handle } } chat_log { data { id world_id } } }");
        await entered.WaitAsync(Bound);
        host.Policy.TenantFiltered = false;
        host.Policy.DenySecretToken = false;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);
        host.Gate.Release();
        using (var doc = await both.WaitAsync(Bound))
        {
            var data = doc.RootElement.GetProperty("data");
            data.GetProperty("players").GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetInt32())
                .Should().Equal(1, 2, 3);
            data.GetProperty("chat_log").GetProperty("data").EnumerateArray().Select(r => r.GetProperty("world_id").GetString())
                .Should().OnlyContain(w => w == "w1", "both root fields ran on the tight model the request started with");
        }
        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// Continuation tokens minted under the open world and spent after a tightening reload (a
    /// RESP SCAN cursor, an MCP nextCursor) must not carry the old world's reach: every page after
    /// the reload is filtered by the tight model, or the token is refused.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_continuation_token_minted_before_a_tightening_reload_cannot_reach_another_world(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "cursors");
        await using var _db = db;
        await using var _host = host;
        await using var drift = await PlayerSession.OpenAsync(host, ChaosHost.Drift);
        var driftIds = GameWorld.PlayersIn("w2").Select(p => p.Id).ToHashSet();

        // RESP: first SCAN page in the open world.
        var page = (List<object?>)(await drift.Resp.CallAsync("SCAN", "0", "MATCH", "players:*", "COUNT", "2"))!;
        var cursor = (string)page[0]!;
        cursor.Should().NotBe("0", "six players do not fit a page of two");
        ((List<object?>)page[1]!).Should().HaveCount(2);

        // MCP: first page of two in the open world.
        using var cts = new CancellationTokenSource(Bound);
        var first = await drift.McpSession.CallToolAsync("bifrost_query", new Dictionary<string, object?>
        {
            ["table"] = "players", ["detail"] = "full", ["page"] = new Dictionary<string, object?> { ["limit"] = 2 },
        }, cancellationToken: cts.Token);
        first.IsError.Should().NotBe(true);
        var firstRows = first.StructuredContent!.Value.GetProperty("rows");
        firstRows.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).Should().Equal(1, 2);
        var nextCursor = first.StructuredContent!.Value.GetProperty("nextCursor").GetString();

        host.Policy.TenantFiltered = true;
        host.Policy.DenySecretToken = true;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);

        // RESP: the rest of the walk, under the tight model.
        var rest = new List<string>();
        string? refused = null;
        for (var i = 0; i < 100 && cursor != "0"; i++)
        {
            var reply = await drift.Resp.CallAsync("SCAN", cursor, "MATCH", "players:*", "COUNT", "2");
            if (reply is RespClient.Error e)
            {
                refused = e.Message;
                break;
            }
            var items = (List<object?>)reply!;
            cursor = (string)items[0]!;
            rest.AddRange(((List<object?>)items[1]!).Select(k => (string)k!));
        }
        rest.Select(k => int.Parse(k["players:".Length..])).Should().OnlyContain(id => driftIds.Contains(id),
            $"a cursor from the open world must not walk w1 after the tightening (refused: {refused ?? "no"})");

        // MCP: the next page, under the tight model.
        var second = await drift.McpSession.CallToolAsync("bifrost_query", new Dictionary<string, object?>
        {
            ["page"] = new Dictionary<string, object?> { ["cursor"] = nextCursor },
        }, cancellationToken: cts.Token);
        if (second.IsError != true)
        {
            var rows = second.StructuredContent!.Value.GetProperty("rows").EnumerateArray().ToList();
            rows.Select(r => r.GetProperty("id").GetInt32()).Should().OnlyContain(id => driftIds.Contains(id),
                "an MCP cursor from the open world must not page through w1 after the tightening");
            rows.Where(r => r.TryGetProperty("secret_token", out var t) && t.ValueKind != System.Text.Json.JsonValueKind.Null)
                .Should().BeEmpty("nor carry the denied column");
        }
        host.UnexpectedErrors().Should().BeEmpty();
    }

    /// <summary>
    /// RESP MGET across two tables issues one read per table. When a tightening reload lands
    /// between them, the reply must be wholly old or a refusal: never the first table's rows from
    /// the open world beside the second table's rows filtered by the tight one.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task An_mget_across_tables_that_straddles_a_reload_is_never_a_mixed_answer(ChaosEngine engine)
    {
        var (db, host) = await StartAsync(engine, "mget straddle");
        await using var _db = db;
        await using var _host = host;
        await using var resp = await RespClient.ConnectAsync(host, ChaosHost.Ash);

        // Control: in the open world ash sees drift's player row and w2's chat line.
        var control = (List<object?>)(await resp.CallAsync("MGET", "players:4", "chat_log:3"))!;
        control.Should().OnlyContain(v => v is string, "both rows are visible in the open world");

        var entered = host.Gate.Arm(c => RequestGate.IsUser(c, "ash", "players"));
        var mget = resp.CallAsync("MGET", "players:4", "chat_log:3");
        await entered.WaitAsync(Bound);
        host.Policy.TenantFiltered = true;
        (await host.ReloadViaHttpAsync()).Status.Should().Be(HttpStatusCode.OK);
        host.Gate.Release();
        var reply = await mget.WaitAsync(Bound);

        if (reply is RespClient.Error error)
            error.Message.Should().Contain("schema was reloaded", "the only documented refusal here is the retryable one");
        else
            ((List<object?>)reply!).Should().OnlyContain(v => v is string,
                "a reply that is not refused must be wholly from the open model it started on: " + RespClient.Describe(reply));

        var after = (List<object?>)(await resp.CallAsync("MGET", "players:4", "chat_log:3"))!;
        after.Should().OnlyContain(v => v == null, "both rows belong to w2, which ash no longer sees");
        host.UnexpectedErrors().Should().BeEmpty();
    }
}
