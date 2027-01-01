using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// End-to-end proof of the CDC outbox dispatcher drain pass (slices 4a + 4b). Outbox rows
/// are seeded directly; a scripted fake <see cref="IEventSink"/> drives the branches the
/// drain must get right:
/// <list type="bullet">
///   <item>Delivered → the row is stamped <c>dispatched_at</c> and its <c>attempts</c> is left alone.</item>
///   <item>TransientFailure → <c>attempts</c> is incremented and <c>dispatched_at</c> stays null.</item>
///   <item>Per-PK ordering: same-key events deliver in id order; a stuck key never blocks a healthy one.</item>
///   <item>Dead-letter: a row that exhausts its attempt budget flips <c>dead</c> and is never re-dispatched.</item>
///   <item>The CloudEvents id is passed as the delivery idempotency key on every call.</item>
/// </list>
/// </summary>
public sealed class OutboxDispatcherTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_outbox_dispatcher_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private SqliteDbConnFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS widgets");
        await Exec("DROP TABLE IF EXISTS orders");
        await Exec("DROP TABLE IF EXISTS __outbox");
        await Exec(
            """
            CREATE TABLE widgets (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            )
            """);
        // A SECOND tracked aggregate sharing widgets' single-column integer PK shape. Because the
        // __outbox table is shared across ALL tracked tables, an orders row and a widgets row can
        // carry the SAME PK value (subject) — the case the per-key grouping must keep isolated.
        await Exec(
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            )
            """);
        await Exec(
            """
            CREATE TABLE __outbox (
                id            INTEGER PRIMARY KEY,
                aggregate     TEXT NOT NULL,
                op            TEXT NOT NULL,
                payload       TEXT NOT NULL,
                tenant        TEXT NULL,
                created_at    TEXT NOT NULL DEFAULT (datetime('now')),
                dispatched_at TEXT NULL,
                attempts      INTEGER NOT NULL DEFAULT 0,
                dead          INTEGER NOT NULL DEFAULT 0
            )
            """);

        _factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            "main.widgets { emit-events: insert,update,delete }",
            "main.orders { emit-events: insert,update,delete }",
            ":root { outbox-table: main.__outbox }",
        })).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    // Seeds one undelivered outbox row for widget <paramref name="widgetId"/> and returns its outbox id.
    // The widget id becomes the CloudEvents subject (row PK), so two rows sharing widgetId share a key.
    private async Task<long> SeedRowAsync(long widgetId, string op = "insert", int attempts = 0, int dead = 0)
        => await SeedRowForAsync("main.widgets", widgetId, op, attempts, dead);

    // Seeds one undelivered outbox row for an arbitrary tracked <paramref name="aggregate"/> whose PK
    // value is <paramref name="pk"/>. Two aggregates may share a PK value; the grouping key must keep
    // them in separate buckets so one cannot head-of-line-block the other.
    private async Task<long> SeedRowForAsync(string aggregate, long pk, string op = "insert", int attempts = 0, int dead = 0)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, attempts, dead)
            VALUES (@aggregate, @op, @payload, '2026-07-15T10:00:00.0000000', @attempts, @dead);
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@aggregate", aggregate);
        cmd.Parameters.AddWithValue("@op", op);
        cmd.Parameters.AddWithValue("@payload", $$"""{"id":{{pk}},"name":"row-{{pk}}"}""");
        cmd.Parameters.AddWithValue("@attempts", attempts);
        cmd.Parameters.AddWithValue("@dead", dead);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<(bool dispatched, long attempts, bool dead)> ReadRowAsync(long outboxId)
    {
        await using var cmd = new SqliteCommand(
            "SELECT dispatched_at, attempts, dead FROM __outbox WHERE id = @id", _keepAlive);
        cmd.Parameters.AddWithValue("@id", outboxId);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (!reader.IsDBNull(0), reader.GetInt64(1), reader.GetInt64(2) != 0);
    }

    // A scripted sink: the delivery body is supplied per test (it may return a result, throw,
    // or cancel). It records the id, subject, and the idempotency key it was handed.
    private sealed class ScriptedSink : IEventSink
    {
        private readonly Func<JsonObject, EventDeliveryResult> _decide;
        public List<string> ReceivedSubjects { get; } = new();
        public List<string> ReceivedIds { get; } = new();
        public List<string> IdempotencyKeys { get; } = new();
        public List<JsonObject> ReceivedEnvelopes { get; } = new();

        public ScriptedSink(EventDeliveryResult result) => _decide = _ => result;
        public ScriptedSink(Func<JsonObject, EventDeliveryResult> decide) => _decide = decide;

        public ValueTask<EventDeliveryResult> DeliverAsync(
            JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            ReceivedSubjects.Add(envelope["subject"]!.ToString());
            ReceivedIds.Add(envelope["id"]!.ToString());
            IdempotencyKeys.Add(idempotencyKey);
            ReceivedEnvelopes.Add(envelope);
            return ValueTask.FromResult(_decide(envelope));
        }
    }

    // The back-off after a first failure: half of the 1 s base, as a pass outside the loop has no jitter.
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(0.5);

    private Task<DrainOutcome> DrainAsync(IEventSink sink, int maxAttempts = 5) =>
        OutboxDispatcher.DrainOnceAsync(
            _model, _factory, sink, logger: null, batchSize: 100, maxAttempts, CancellationToken.None);

    [Fact]
    public async Task Delivered_StampsDispatchedAt_AndLeavesAttempts()
    {
        var outboxId = await SeedRowAsync(1);
        var sink = new ScriptedSink(EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(sink);

        outcome.Delivered.Should().Be(1);
        outcome.NextRetry.Should().BeNull("a delivered pass has no failure");

        var (dispatched, attempts, dead) = await ReadRowAsync(outboxId);
        dispatched.Should().BeTrue("a delivered event is stamped dispatched_at");
        attempts.Should().Be(0, "a successful delivery does not touch the attempt counter");
        dead.Should().BeFalse();

        sink.ReceivedSubjects.Should().ContainSingle().Which.Should().Be("1", "the subject is the row primary key");
        // The idempotency key handed to the sink is exactly the CloudEvents id (the outbox row id).
        sink.IdempotencyKeys.Should().ContainSingle().Which.Should().Be(sink.ReceivedIds[0]);
        sink.IdempotencyKeys[0].Should().Be(outboxId.ToString());
    }

    [Fact]
    public async Task TransientFailure_IncrementsAttempts_AndLeavesDispatchedAtNull()
    {
        var outboxId = await SeedRowAsync(1);
        var sink = new ScriptedSink(EventDeliveryResult.TransientFailure);

        var outcome = await DrainAsync(sink);

        outcome.Delivered.Should().Be(0);
        outcome.NextRetry.Should().Be(FirstRetry, "the post-increment attempt count feeds the backoff");

        var (dispatched, attempts, dead) = await ReadRowAsync(outboxId);
        dispatched.Should().BeFalse("a transient failure must NOT stamp dispatched_at");
        attempts.Should().Be(1, "a transient failure increments the attempt counter");
        dead.Should().BeFalse("one failure is far below the attempt budget");
    }

    [Fact]
    public async Task SinkThrow_IsConvertedToTransientFailure()
    {
        // A sink that throws must be caught and treated as a transient failure — never leaked
        // to the host — with the attempt counter advanced just like a returned TransientFailure.
        var outboxId = await SeedRowAsync(1);
        var sink = new ScriptedSink(_ => throw new InvalidOperationException("sink is down"));

        var outcome = await DrainAsync(sink);

        outcome.Delivered.Should().Be(0);
        outcome.NextRetry.Should().Be(FirstRetry, "an escaped exception is a transient failure");

        var (dispatched, attempts, _) = await ReadRowAsync(outboxId);
        dispatched.Should().BeFalse();
        attempts.Should().Be(1, "a throwing sink advances the attempt counter");
    }

    [Fact]
    public async Task Cancellation_MidDrain_PropagatesAndStopsWork()
    {
        // Two eligible rows for DIFFERENT keys. The sink cancels while delivering the first,
        // so the drain must observe the token and abort the second — not swallow the cancel.
        await SeedRowAsync(1);
        await SeedRowAsync(2);
        using var cts = new CancellationTokenSource();
        var sink = new ScriptedSink(_ =>
        {
            cts.Cancel();
            return EventDeliveryResult.Delivered;
        });

        var act = () => OutboxDispatcher.DrainOnceAsync(
            _model, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled drain must not be swallowed");
        sink.ReceivedSubjects.Should().ContainSingle("the drain aborts after the cancellation is observed");
    }

    [Fact]
    public async Task NoOutboxConfigured_IsANoOp()
    {
        // A host with no outbox-table metadata must read nothing and call nothing.
        var noCdcModel = await new DbModelLoader(_factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var sink = new ScriptedSink(EventDeliveryResult.Delivered);

        var outcome = await OutboxDispatcher.DrainOnceAsync(
            noCdcModel, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5, CancellationToken.None);

        outcome.Should().Be(DrainOutcome.Idle);
        sink.ReceivedSubjects.Should().BeEmpty("a non-CDC host never touches the sink");
    }

    [Fact]
    public async Task PerKeyOrdering_StuckKeyDoesNotBlockHealthyKey()
    {
        // Key "1": two events in id order (insert then update). Key "2": one event.
        // The sink fails key "1" but delivers key "2" — proving key "2" drains PAST the
        // stuck key "1" (no global head-of-line stall) while key "1"'s second event stays
        // blocked behind its still-pending first event (same-key order preserved).
        var oneInsert = await SeedRowAsync(1, op: "insert");
        var oneUpdate = await SeedRowAsync(1, op: "update");
        var twoInsert = await SeedRowAsync(2, op: "insert");

        var failKeyOne = new ScriptedSink(env =>
            env["subject"]!.ToString() == "1"
                ? EventDeliveryResult.TransientFailure
                : EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(failKeyOne);

        outcome.Delivered.Should().Be(1, "only key \"2\" delivered");
        outcome.NextRetry.Should().Be(FirstRetry);

        (await ReadRowAsync(oneInsert)).attempts.Should().Be(1, "key \"1\" head failed once");
        (await ReadRowAsync(oneInsert)).dispatched.Should().BeFalse();
        (await ReadRowAsync(oneUpdate)).attempts.Should().Be(0, "key \"1\" second event is blocked, never attempted");
        (await ReadRowAsync(oneUpdate)).dispatched.Should().BeFalse();
        (await ReadRowAsync(twoInsert)).dispatched.Should().BeTrue("key \"2\" drained past the stuck key \"1\"");

        // The stuck key's second event was never handed to the sink this pass.
        failKeyOne.ReceivedSubjects.Should().Equal("1", "2");

        // Recover: the sink now delivers everything. Key "1"'s two events must arrive in id order.
        var deliverAll = new ScriptedSink(EventDeliveryResult.Delivered);
        var recovery = await DrainAsync(deliverAll);

        recovery.Delivered.Should().Be(2, "both of key \"1\"'s events deliver now");
        (await ReadRowAsync(oneInsert)).dispatched.Should().BeTrue();
        (await ReadRowAsync(oneUpdate)).dispatched.Should().BeTrue();
        // id order within the key: the insert (lower id) is delivered before the update.
        deliverAll.ReceivedIds.Should().Equal(oneInsert.ToString(), oneUpdate.ToString());
    }

    [Fact]
    public async Task PerKeyOrdering_StuckKeyFillingTheWholeBatch_DoesNotBlockAHealthyKeyBehindIt()
    {
        // Key "1" queues a full batch (3 rows at batch size 3) and its head keeps failing; key
        // "2"'s one event sits behind them in id order. The pass read only the first batch, so
        // every pass re-read key "1"'s rows and key "2" waited until key "1" dead-lettered row
        // by row: one stuck key stalled the whole stream. Key "2" must deliver in the same pass,
        // and key "1" must keep its order (only its head tried).
        var stuck = new List<long>();
        for (var i = 0; i < 3; i++)
            stuck.Add(await SeedRowAsync(1, op: i == 0 ? "insert" : "update"));
        var healthy = await SeedRowAsync(2, op: "insert");

        var failKeyOne = new ScriptedSink(env =>
            env["subject"]!.ToString() == "1"
                ? EventDeliveryResult.TransientFailure
                : EventDeliveryResult.Delivered);

        var outcome = await OutboxDispatcher.DrainOnceAsync(
            _model, _factory, failKeyOne, logger: null, batchSize: 3, maxAttempts: 5, CancellationToken.None);

        (await ReadRowAsync(healthy)).dispatched.Should().BeTrue("key \"2\" drains past the stuck key's full batch");
        outcome.Delivered.Should().Be(1);
        outcome.NextRetry.Should().Be(FirstRetry);
        failKeyOne.ReceivedSubjects.Should().Equal(new[] { "1", "2" },
            "key \"1\" is tried once at its head and its later rows are never handed over out of order");
        (await ReadRowAsync(stuck[0])).attempts.Should().Be(1);
        foreach (var later in stuck.Skip(1))
            (await ReadRowAsync(later)).Should().Be((false, 0L, false), "key \"1\"'s later rows stay pending behind its head");
    }

    [Fact]
    public async Task PerKeyOrdering_StuckAggregateDoesNotBlockOtherAggregateSharingPk()
    {
        // The __outbox is shared across ALL tracked tables, so two DIFFERENT aggregates can carry
        // the SAME PK value: widgets/1 and orders/1 both produce subject "1". If the grouping key
        // were the subject alone they would collapse into one bucket and a stuck widgets/1 would
        // head-of-line-block orders/1. The key is (aggregate, subject), so they are distinct keys:
        // widgets/1 backing off must NOT stop orders/1 from delivering this same pass.
        var widgetOne = await SeedRowForAsync("main.widgets", 1, op: "insert");
        var orderOne = await SeedRowForAsync("main.orders", 1, op: "insert");

        // Fail only the widgets aggregate; deliver everything else. Both rows share subject "1",
        // so the sink MUST discriminate on the envelope source (the aggregate), not the subject.
        var failWidgets = new ScriptedSink(env =>
            env["source"]!.ToString() == "main.widgets"
                ? EventDeliveryResult.TransientFailure
                : EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(failWidgets);

        outcome.Delivered.Should().Be(1, "orders/1 delivered even though widgets/1 shares its subject and is stuck");
        outcome.NextRetry.Should().Be(FirstRetry, "only widgets/1 failed");

        (await ReadRowAsync(widgetOne)).attempts.Should().Be(1, "the stuck widgets/1 was attempted and backed off");
        (await ReadRowAsync(widgetOne)).dispatched.Should().BeFalse("widgets/1 must stay pending for retry");
        (await ReadRowAsync(orderOne)).dispatched.Should().BeTrue(
            "orders/1 drained despite sharing PK value with the stuck widgets/1 — cross-aggregate isolation holds");

        // Both rows (same subject "1") were handed to the sink; the failing aggregate did not
        // block the healthy one.
        failWidgets.ReceivedSubjects.Should().Equal("1", "1");
        failWidgets.ReceivedSubjects.Should().OnlyContain(s => s == "1", "both aggregates share the PK subject");
    }

    [Fact]
    public async Task PermanentFailure_DeadLettersAtOnce_WithoutBackoff_AndTheKeyMovesOn()
    {
        // Two rows on ONE key: the sink refuses the first for good. It is dead-lettered on its
        // first attempt (not after the budget), the pass reports no backoff, and the key's next
        // row is still delivered in the same pass.
        var refused = await SeedRowAsync(1, "insert");
        var next = await SeedRowAsync(1, "update");
        var sink = new ScriptedSink(env =>
            env["id"]!.ToString() == refused.ToString()
                ? EventDeliveryResult.PermanentFailure
                : EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(sink, maxAttempts: 5);

        outcome.NextRetry.Should().BeNull("a permanent refusal is not retried");
        outcome.DeadLettered.Should().Be(1);
        outcome.Delivered.Should().Be(1);

        var (dispatched, attempts, dead) = await ReadRowAsync(refused);
        dead.Should().BeTrue("a permanent refusal dead-letters on the first attempt");
        attempts.Should().Be(1);
        dispatched.Should().BeFalse();
        (await ReadRowAsync(next)).dispatched.Should().BeTrue("the dead row no longer holds its key");

        await DrainAsync(sink, maxAttempts: 5);
        sink.ReceivedIds.Should().Equal(refused.ToString(), next.ToString());
    }

    // Seeds a row the way SQL (a trigger, a scheduled job) writes one straight into the outbox.
    private async Task<long> SeedRawAsync(string aggregate, string payload)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at)
            VALUES (@aggregate, 'insert', @payload, '2026-07-15T10:00:00.0000000');
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@aggregate", aggregate);
        cmd.Parameters.AddWithValue("@payload", payload);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ApplicationEvent_WhoseAggregateNamesNoTable_IsDeliveredWithTheRowIdAsSubject()
    {
        // 'email.invitation' names no table and its payload has no key column. Before
        // application events, ComputeSubject threw ("unknown aggregate") and the row burned its
        // attempt budget into the dead letter.
        var first = await SeedRawAsync("email.invitation", """{"To":"ada@example.test"}""");
        var second = await SeedRawAsync("email.invitation", """{"To":"bob@example.test"}""");
        var sink = new ScriptedSink(EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(sink);

        outcome.Delivered.Should().Be(2);
        sink.ReceivedSubjects.Should().Equal(first.ToString(), second.ToString());
        (await ReadRowAsync(first)).dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task PostmarkRouting_EndToEnd_SqlWrittenEmailRowGoesToPostmark_TableRowToTheDefaultSink()
    {
        var email = await SeedRawAsync("email.invitation",
            """{"To":"ada@example.test","TemplateModel":{"name":"Ada"}}""");
        var widget = await SeedRowAsync(5);
        var bounced = await SeedRawAsync("email.reminder", """{"To":"gone@example.test"}""");

        var handler = PostmarkEventSinkTests.StubHandler.Respond(System.Net.HttpStatusCode.OK, """{"ErrorCode":0}""");
        var postmark = new PostmarkEventSink(
            new HttpClient(new SwitchingHandler(handler, refuseTo: "gone@example.test"))
            {
                BaseAddress = PostmarkEventSink.DefaultBaseAddress,
            },
            PostmarkEventSinkTests.Settings());
        var fallback = new ScriptedSink(EventDeliveryResult.Delivered);
        var router = new AggregatePrefixRoutingSink("email.", postmark, fallback);

        var outcome = await DrainAsync(router);

        outcome.Delivered.Should().Be(2);
        outcome.DeadLettered.Should().Be(1, "Postmark's inactive-recipient refusal is permanent");
        fallback.ReceivedIds.Should().Equal(new[] { widget.ToString() }, "only the table row reaches the default sink");
        handler.Calls.Should().Be(1);
        var body = JsonNode.Parse(handler.Body!)!;
        body["TemplateAlias"]!.GetValue<string>().Should().Be("invitation");
        body["TemplateModel"]!["name"]!.GetValue<string>().Should().Be("Ada");
        body["Metadata"]!["bifrost-event-id"]!.GetValue<string>().Should().Be(email.ToString());

        (await ReadRowAsync(email)).dispatched.Should().BeTrue();
        (await ReadRowAsync(widget)).dispatched.Should().BeTrue();
        var refused = await ReadRowAsync(bounced);
        refused.dead.Should().BeTrue();
        refused.attempts.Should().Be(1);
    }

    // Answers 422 / ErrorCode 406 (inactive recipient) for one address and forwards the rest.
    private sealed class SwitchingHandler : DelegatingHandler
    {
        private readonly string _refuseTo;

        public SwitchingHandler(HttpMessageHandler inner, string refuseTo) : base(inner) => _refuseTo = refuseTo;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (body.Contains(_refuseTo, StringComparison.Ordinal))
                return new HttpResponseMessage((System.Net.HttpStatusCode)422)
                {
                    Content = new StringContent("""{"ErrorCode":406,"Message":"inactive"}"""),
                };
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task DeadLetter_AfterExactlyMaxAttempts_AndNeverReDispatched()
    {
        // An always-failing sink must dead-letter the row after EXACTLY maxAttempts attempts,
        // then never hand it to the sink again (the eligible read excludes dead rows).
        const int maxAttempts = 3;
        var outboxId = await SeedRowAsync(1);
        var alwaysFail = new ScriptedSink(EventDeliveryResult.TransientFailure);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await DrainAsync(alwaysFail, maxAttempts);
            var (_, attempts, dead) = await ReadRowAsync(outboxId);
            attempts.Should().Be(attempt, "each pass makes exactly one more attempt on the key head");
            if (attempt < maxAttempts)
                dead.Should().BeFalse("still within the attempt budget");
            else
                dead.Should().BeTrue("the budget is exhausted at exactly maxAttempts");
        }

        alwaysFail.ReceivedSubjects.Should().HaveCount(maxAttempts, "the sink was tried exactly maxAttempts times");

        // A further pass must not re-dispatch the dead-lettered row.
        await DrainAsync(alwaysFail, maxAttempts);
        alwaysFail.ReceivedSubjects.Should().HaveCount(maxAttempts, "a dead-lettered row is never re-dispatched");

        // The row is left in place for operator inspection — never deleted.
        var (dispatched, finalAttempts, finalDead) = await ReadRowAsync(outboxId);
        dispatched.Should().BeFalse("a dead-lettered row was never delivered");
        finalDead.Should().BeTrue();
        finalAttempts.Should().Be(maxAttempts);
    }

    // Seeds one undelivered outbox row for widgets with an explicit tenant and a custom
    // payload (so a redactable non-key column can be asserted on the delivered event).
    private async Task<long> SeedWidgetWithTenantAsync(long widgetId, string? tenant, string payload)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, tenant, created_at, attempts, dead)
            VALUES ('main.widgets', 'insert', @payload, @tenant, '2026-07-15T10:00:00.0000000', 0, 0);
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@payload", payload);
        cmd.Parameters.AddWithValue("@tenant", (object?)tenant ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Subscription_TenantScopesDelivery_AndRedactsPayload()
    {
        // A subscription bound to tenant-x with the 'secret' column redacted. widgets is on
        // the allow-list. Seed a tenant-x row, a tenant-y row, and a null-tenant row — only
        // the tenant-x event may reach the sink, and its payload must carry 'name' but not
        // 'secret'. The excluded rows must be consumed (stamped) so they never recirculate.
        var subscriptionModel = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            "main.widgets { emit-events: insert,update,delete }",
            "main.orders { emit-events: insert,update,delete }",
            ":root { outbox-table: main.__outbox; subscription-tables: main.widgets; " +
                "subscription-tenant: tenant-x; subscription-redact: secret }",
        })).LoadAsync();

        var tenantX = await SeedWidgetWithTenantAsync(
            1, "tenant-x", """{"id":1,"name":"keep-me","secret":"strip-me"}""");
        var tenantY = await SeedWidgetWithTenantAsync(
            2, "tenant-y", """{"id":2,"name":"other-tenant","secret":"strip-me"}""");
        var nullTenant = await SeedWidgetWithTenantAsync(
            3, null, """{"id":3,"name":"no-tenant","secret":"strip-me"}""");

        var sink = new ScriptedSink(EventDeliveryResult.Delivered);
        var outcome = await OutboxDispatcher.DrainOnceAsync(
            subscriptionModel, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5, CancellationToken.None);

        // Exactly the tenant-x event delivered; the tenant-y and null-tenant rows never
        // reached the sink.
        outcome.Delivered.Should().Be(1, "only the tenant-x row is in scope");
        sink.ReceivedSubjects.Should().ContainSingle().Which.Should().Be("1");

        var delivered = sink.ReceivedEnvelopes.Single();
        var data = delivered["data"]!.AsObject();
        data.ContainsKey("secret").Should().BeFalse("the redacted column is stripped before the sink");
        data.ContainsKey("name").Should().BeTrue("a non-redacted column is preserved");
        data["id"]!.GetValue<int>().Should().Be(1, "the key column is never redacted");
        delivered["tenant"]!.ToString().Should().Be("tenant-x", "the CloudEvents tenant extension still emits");

        // Delivered tenant-x row is stamped; the out-of-scope rows are ALSO stamped
        // (consumed) so a subsequent poll does not re-evaluate them forever.
        (await ReadRowAsync(tenantX)).dispatched.Should().BeTrue("the delivered row is stamped");
        (await ReadRowAsync(tenantY)).dispatched.Should().BeTrue("an out-of-tenant row is consumed, not recirculated");
        (await ReadRowAsync(nullTenant)).dispatched.Should().BeTrue("a null-tenant row is consumed, not recirculated");
        (await ReadRowAsync(tenantY)).attempts.Should().Be(0, "a filtered row is not a delivery failure");

        // A second drain delivers nothing — the filtered rows did not recirculate.
        var second = new ScriptedSink(EventDeliveryResult.Delivered);
        var secondOutcome = await OutboxDispatcher.DrainOnceAsync(
            subscriptionModel, _factory, second, logger: null, batchSize: 100, maxAttempts: 5, CancellationToken.None);
        secondOutcome.Delivered.Should().Be(0);
        second.ReceivedSubjects.Should().BeEmpty("every eligible row was consumed on the first pass");
    }

    [Fact]
    public async Task Subscription_FullBatchOfRoutedAwayRows_RunsTheNextPassAtOnce()
    {
        // A batch made entirely of rows the subscription routes to nobody (wrong tenant) is
        // stamped in full. Those rows used every batch slot, so more are likely queued: the
        // next pass must run at once, not after the poll interval (which drained a backlog of
        // filtered rows at one batch per 5 s).
        var subscriptionModel = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            "main.widgets { emit-events: insert,update,delete }",
            ":root { outbox-table: main.__outbox; subscription-tables: main.widgets; subscription-tenant: tenant-x }",
        })).LoadAsync();
        await SeedWidgetWithTenantAsync(1, "tenant-y", """{"id":1,"name":"a"}""");
        await SeedWidgetWithTenantAsync(2, "tenant-y", """{"id":2,"name":"b"}""");
        await SeedWidgetWithTenantAsync(3, "tenant-y", """{"id":3,"name":"c"}""");

        var sink = new ScriptedSink(EventDeliveryResult.Delivered);
        var outcome = await OutboxDispatcher.DrainOnceAsync(
            subscriptionModel, _factory, sink, logger: null, batchSize: 2, maxAttempts: 5, CancellationToken.None);

        sink.ReceivedSubjects.Should().BeEmpty("every row in the batch is out of the subscription's tenant");
        outcome.Delivered.Should().Be(0);
        outcome.Consumed.Should().Be(2, "both rows of the batch were stamped without delivery");
        OutboxDispatcher.NextDelay(outcome, batchSize: 2)
            .Should().Be(TimeSpan.Zero, "a full batch of consumed rows means more rows are queued");
    }

    [Fact]
    public async Task RunAsync_ModelWithoutOutbox_KeepsPolling_AndDrainsAfterAReloadAddsOne()
    {
        // The first model the host resolves has no outbox-table. A later reload (schema or
        // metadata change resets the path cache) adds one. The loop must still be running to
        // drain it; it used to return for good on the first outbox-less pass.
        var noOutboxModel = await new DbModelLoader(_factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        await SeedRowAsync(1);

        var loads = 0;
        var firstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new BifrostQL.Core.Schema.PathCache<GraphQL.Inputs>();
        cache.AddLoader("/graphql", () =>
        {
            var model = Interlocked.Increment(ref loads) == 1 ? noOutboxModel : _model;
            firstLoad.TrySetResult();
            return Task.FromResult(new GraphQL.Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["connFactory"] = _factory,
            }));
        });

        var deliveredOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new ScriptedSink(_ =>
        {
            deliveredOnce.TrySetResult();
            return EventDeliveryResult.Delivered;
        });
        using var cts = new CancellationTokenSource();
        var dispatcher = new OutboxDispatcher(cache, sink, jitter: () => 0.0);
        var run = dispatcher.RunAsync(cts.Token);

        await firstLoad.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cache.ResetAll(); // the reload: the next pass resolves the outbox-bearing model

        var finished = await Task.WhenAny(deliveredOnce.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        cts.Cancel();
        await run;

        finished.Should().BeSameAs(deliveredOnce.Task,
            "the loop must survive an outbox-less model and drain the outbox a reload adds");
        loads.Should().BeGreaterThan(1, "the dispatcher re-resolved the model after the reset");
    }

    [Fact]
    public async Task RunAsync_AfterAPartialDrain_WaitsThePollInterval_NotTheDefault()
    {
        // A pass that drained less than a batch means the queue is empty, and the loop waits
        // PollInterval before the next pass. NextDelay returned the 5 s default there instead,
        // so a shortened PollInterval held only for passes that found no outbox at all.
        // The loop waits on an injected fake clock: the test reads the wait the loop arms after
        // the partial-drain pass, then advances exactly PollInterval and expects the second row.
        // Wall-clock budgets (30 s) only bound a hang; they never decide slow from wrong.
        var cache = new BifrostQL.Core.Schema.PathCache<GraphQL.Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new GraphQL.Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["connFactory"] = _factory,
        })));
        await SeedRowAsync(1);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = 0;
        var sink = new ScriptedSink(_ =>
        {
            (Interlocked.Increment(ref deliveries) == 1 ? first : second).TrySetResult();
            return EventDeliveryResult.Delivered;
        });
        var poll = TimeSpan.FromMilliseconds(20);
        var clock = new RecordingClock();
        using var cts = new CancellationTokenSource();
        var dispatcher = new OutboxDispatcher(cache, sink, jitter: () => 0.0) { PollInterval = poll, Time = clock };
        var run = dispatcher.RunAsync(cts.Token);
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var armed = await clock.Armed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            armed.Should().Be(poll, "the pass after a partial drain waits PollInterval (20 ms), not the 5 s default");

            await SeedRowAsync(2);
            clock.Advance(poll);
            await second.Task.WaitAsync(TimeSpan.FromSeconds(30));
            deliveries.Should().Be(2, "one PollInterval of clock time runs the pass that delivers the second row");
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);

    // The loop over the test's outbox on a fake clock. The receiver refuses key "1" while
    // refusing() is true; a back-off lasts an hour and the idle poll five seconds.
    private async Task WithLoopAsync(
        Func<bool> refusing, int maxAttempts, Func<RecordingClock, ScriptedSink, OutboxRequeue, Task> test)
    {
        var cache = new BifrostQL.Core.Schema.PathCache<GraphQL.Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new GraphQL.Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["connFactory"] = _factory,
        })));
        var sink = new ScriptedSink(env => env["subject"]!.ToString() == "1" && refusing()
            ? EventDeliveryResult.TransientFailure
            : EventDeliveryResult.Delivered);
        var clock = new RecordingClock();
        var hour = TimeSpan.FromHours(1);
        var dispatcher = new OutboxDispatcher(cache, sink, jitter: () => 1.0,
            delivery: new OutboxDeliverySettings(TimeSpan.Zero, maxAttempts, hour, hour))
        {
            PollInterval = Poll,
            Time = clock,
        };
        using var cts = new CancellationTokenSource();
        var run = dispatcher.RunAsync(cts.Token);
        try
        {
            await test(clock, sink, new OutboxRequeue(cache, dispatcher));
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    // The wait the loop armed after its latest pass. The 10 s only bound a hang.
    private static async Task<TimeSpan> NextWaitAsync(RecordingClock clock)
        => await clock.Armed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task RunAsync_ARowInItsBackoff_DoesNotDelayAHealthyRow_NorLetItsKeyOvertakeIt()
    {
        // The whole loop slept the failing row's back-off (up to five minutes), so an event
        // written meanwhile for another key waited for it.
        var refuse = true;
        var stuck = await SeedRowAsync(1);
        await WithLoopAsync(() => refuse, maxAttempts: 0, async (clock, sink, _) =>
        {
            (await NextWaitAsync(clock)).Should().Be(Poll, "the loop keeps looking for other rows while key \"1\" backs off");
            var later = await SeedRowAsync(1, op: "update");
            var healthy = await SeedRowAsync(2);

            clock.Advance(Poll);
            (await NextWaitAsync(clock)).Should().Be(Poll, "a row that is not due brings no pass sooner than the idle poll");

            (await ReadRowAsync(healthy)).dispatched.Should().BeTrue("key \"2\" does not wait for key \"1\"");
            (await ReadRowAsync(stuck)).attempts.Should().Be(1, "key \"1\" is not tried again before its back-off ends");
            (await ReadRowAsync(later)).Should().Be((false, 0L, false), "key \"1\"'s later event stays behind its first");

            refuse = false;
            clock.Advance(TimeSpan.FromHours(1));
            await NextWaitAsync(clock);
            sink.ReceivedIds.Should().Equal(stuck.ToString(), healthy.ToString(), stuck.ToString(), later.ToString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requeue_WakesTheLoop_WithoutAWakeChannel(bool anotherRowBacksOff)
    {
        // The signal was heeded only by a loop that listened on a PostgreSQL wake channel and
        // had no failure to back off from; otherwise the row waited for the next pass.
        if (anotherRowBacksOff)
            await SeedRowAsync(1);
        var dead = await SeedRowAsync(2, attempts: 3, dead: 1);
        await WithLoopAsync(() => true, maxAttempts: 0, async (clock, _, requeue) =>
        {
            await NextWaitAsync(clock);

            (await requeue.RequeueAsync()).Should().Be(1);
            var woken = async () => await NextWaitAsync(clock); // the clock has not moved

            await woken.Should().NotThrowAsync("the re-queue starts a pass");
            (await ReadRowAsync(dead)).dispatched.Should().BeTrue("a re-queued row goes at once");
        });
    }

    [Fact]
    public async Task Requeue_OfARowThatDiedOnThisHost_StartsItsRetriesAfresh()
    {
        var id = await SeedRowAsync(1);
        var refuse = true;
        await WithLoopAsync(() => refuse, maxAttempts: 2, async (clock, _, requeue) =>
        {
            await NextWaitAsync(clock);
            clock.Advance(TimeSpan.FromHours(1));
            await NextWaitAsync(clock);
            (await ReadRowAsync(id)).Should().Be((false, 2L, true));

            refuse = false;
            (await requeue.RequeueAsync()).Should().Be(1);
            var woken = async () => await NextWaitAsync(clock);
            await woken.Should().NotThrowAsync("the re-queue starts a pass");
            (await ReadRowAsync(id)).dispatched.Should().BeTrue("no back-off from before the re-queue holds it");
        });
    }

    /// <summary>A fake clock that reports the due time of every timer armed on it, so a test
    /// reads the wait the dispatcher chose and advances only once it is waiting.</summary>
    private sealed class RecordingClock : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        public global::System.Threading.Channels.Channel<TimeSpan> Armed { get; } =
            global::System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    [Fact]
    public async Task SkipsAlreadyDispatchedAndDeadRows()
    {
        // A dead row and an already-dispatched row are ineligible; only the pending one drains.
        await Exec(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, dead)
            VALUES ('main.widgets', 'insert', '{"id":9,"name":"dead"}', '2026-07-15T10:00:00.0000000', 1)
            """);
        await Exec(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, dispatched_at)
            VALUES ('main.widgets', 'insert', '{"id":8,"name":"done"}', '2026-07-15T10:00:00.0000000', '2026-07-15T10:05:00.0000000')
            """);
        var pending = await SeedRowAsync(1);
        var sink = new ScriptedSink(EventDeliveryResult.Delivered);

        var outcome = await DrainAsync(sink);

        outcome.Delivered.Should().Be(1, "only the pending, non-dead row is eligible");
        sink.ReceivedSubjects.Should().ContainSingle();
        (await ReadRowAsync(pending)).dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_keys_still_deliver_each_key_in_id_order()
    {
        // Keys overlap under Cdc:Delivery:MaxConcurrency; a key's own events must not.
        for (var round = 0; round < 4; round++)
            for (var widget = 1; widget <= 3; widget++)
                await SeedRowAsync(widget, op: round == 0 ? "insert" : "update");
        var sink = new OrderSink();

        await OutboxDispatcher.DrainOnceAsync(
            _model, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5, CancellationToken.None, maxConcurrency: 3);

        sink.Order.Should().HaveCount(12);
        foreach (var perKey in sink.Order.GroupBy(o => o.Subject))
            perKey.Select(o => o.Id).Should().BeInAscendingOrder($"widget {perKey.Key}'s events go in id order");
    }

    private sealed class OrderSink : IEventSink
    {
        public List<(string Subject, long Id)> Order { get; } = new();

        public async ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken); // overlapping sends, so a misordering would show
            lock (Order)
                Order.Add((envelope["subject"]!.ToString(), long.Parse(envelope["id"]!.ToString())));
            return EventDeliveryResult.Delivered;
        }
    }
}
