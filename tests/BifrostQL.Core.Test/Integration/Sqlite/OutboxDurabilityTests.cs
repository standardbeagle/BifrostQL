using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A provider problem must never silently lose an event. These drive the dispatcher against a
/// real SQLite outbox of application events (<c>email.*</c>, each its own key) with a scripted
/// sink, the way a Postmark outage, a bad token or a rate limit looks to it.
/// </summary>
public sealed class OutboxDurabilityTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_outbox_durability_test;Mode=Memory;Cache=Shared";
    private static readonly DateTime Created = new(2026, 7, 15, 10, 0, 0, DateTimeKind.Utc);
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private SqliteDbConnFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("DROP TABLE IF EXISTS __outbox");
        await Exec(
            """
            CREATE TABLE __outbox (
                id            INTEGER PRIMARY KEY,
                aggregate     TEXT NOT NULL,
                op            TEXT NOT NULL,
                payload       TEXT NOT NULL,
                tenant        TEXT NULL,
                created_at    TEXT NOT NULL,
                dispatched_at TEXT NULL,
                attempts      INTEGER NOT NULL DEFAULT 0,
                dead          INTEGER NOT NULL DEFAULT 0
            )
            """);
        _factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            ":root { outbox-table: main.__outbox }",
        })).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> SeedAsync(string aggregate = "email.invitation", int attempts = 0, int dead = 0, DateTime? created = null)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, attempts, dead)
            VALUES (@aggregate, 'send', '{"To":"a@example.test"}', @created, @attempts, @dead);
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@aggregate", aggregate);
        cmd.Parameters.AddWithValue("@created", (created ?? Created).ToString("yyyy-MM-ddTHH:mm:ss.fffffff"));
        cmd.Parameters.AddWithValue("@attempts", attempts);
        cmd.Parameters.AddWithValue("@dead", dead);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<(bool Dispatched, long Attempts, bool Dead)> ReadAsync(long id)
    {
        await using var cmd = new SqliteCommand("SELECT dispatched_at, attempts, dead FROM __outbox WHERE id = @id", _keepAlive);
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (!reader.IsDBNull(0), reader.GetInt64(1), reader.GetInt64(2) != 0);
    }

    // The settings a host gets with no Cdc:Delivery section.
    private static OutboxDeliverySettings Defaults()
        => OutboxDeliverySettings.FromConfiguration(new ConfigurationBuilder().Build());

    private Task<DrainOutcome> DrainAsync(IEventSink sink, OutboxDeliverySettings delivery, DateTime now, int batchSize = 100)
        => OutboxDispatcher.DrainOnceAsync(_model, _factory, sink, logger: null, batchSize, delivery.MaxAttempts,
            CancellationToken.None, utcNow: () => now, retryFor: delivery.RetryFor);

    private sealed class ScriptedSink : IEventSink
    {
        private readonly Func<int, EventDeliveryResult> _decide;
        public int Calls;
        public ScriptedSink(Func<int, EventDeliveryResult> decide) => _decide = decide;

        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
            => ValueTask.FromResult(_decide(++Calls));
    }

    // F1: the old budget was 5 attempts in about 12.5 s. An outage that outlasts many passes
    // must leave the rows queued, and they deliver once the provider is back.
    [Fact]
    public async Task An_outage_longer_than_the_old_budget_delivers_afterwards()
    {
        var ids = new[] { await SeedAsync(), await SeedAsync(), await SeedAsync() };
        var down = true;
        var sink = new ScriptedSink(_ => down ? EventDeliveryResult.TransientFailure : EventDeliveryResult.Delivered);
        var delivery = Defaults();

        // Thirty failing passes over the first hour of the outage.
        for (var pass = 0; pass < 30; pass++)
            await DrainAsync(sink, delivery, Created.AddMinutes(2.0 * pass));
        foreach (var id in ids)
            (await ReadAsync(id)).Dead.Should().BeFalse("an hour-long outage is inside the default 72-hour budget");

        down = false;
        await DrainAsync(sink, delivery, Created.AddHours(1));
        foreach (var id in ids)
            (await ReadAsync(id)).Should().Be((true, 30L, false), "every queued event is delivered once the provider recovers");
    }

    [Fact]
    public void The_default_budget_is_time_based_and_long()
    {
        var delivery = Defaults();
        delivery.RetryFor.Should().Be(TimeSpan.FromHours(72));
        delivery.MaxAttempts.Should().Be(0, "no attempt cap by default: the age limit decides");
        delivery.MaxBackoff.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_row_past_RetryFor_dead_letters_only_after_its_own_minimum_attempts()
    {
        var delivery = Defaults();
        var floor = OutboxDeliverySettings.MinAttemptsBeforeAgeLimit;
        var young = await SeedAsync(attempts: 50);
        var oldFewTries = await SeedAsync(attempts: floor - 2, created: Created.AddHours(-80));
        var oldManyTries = await SeedAsync(attempts: floor - 1, created: Created.AddHours(-80));
        var sink = new ScriptedSink(_ => EventDeliveryResult.TransientFailure);

        await DrainAsync(sink, delivery, Created);

        (await ReadAsync(young)).Dead.Should().BeFalse("a young row is retried whatever its count");
        (await ReadAsync(oldFewTries)).Should().Be((false, (long)floor - 1, false),
            "an old row (a long pause, a re-queue) still gets its run of retries");
        (await ReadAsync(oldManyTries)).Should().Be((false, (long)floor, true),
            "past RetryFor with the minimum attempts made, the row is dead-lettered");
    }

    [Fact]
    public async Task A_configured_attempt_cap_still_dead_letters()
    {
        var delivery = new OutboxDeliverySettings(TimeSpan.FromHours(72), 3, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
        var id = await SeedAsync(attempts: 2);
        await DrainAsync(new ScriptedSink(_ => EventDeliveryResult.TransientFailure), delivery, Created);
        (await ReadAsync(id)).Should().Be((false, 3L, true));
    }

    [Fact]
    public async Task A_permanent_refusal_still_dead_letters_at_once()
    {
        var id = await SeedAsync();
        await DrainAsync(new ScriptedSink(_ => EventDeliveryResult.PermanentFailure), Defaults(), Created);
        (await ReadAsync(id)).Should().Be((false, 1L, true));
    }

    // F1: the supported replay of dead-lettered rows, instead of hand-written SQL.
    [Fact]
    public async Task Requeue_puts_dead_rows_back_and_they_deliver()
    {
        var mail1 = await SeedAsync(attempts: 5, dead: 1);
        var mail2 = await SeedAsync(attempts: 5, dead: 1);
        var other = await SeedAsync(aggregate: "http.call", attempts: 5, dead: 1);
        var live = await SeedAsync(attempts: 2);

        var count = await OutboxRequeue.RequeueAsync(_model, _factory,
            new OutboxRequeueFilter { AggregatePrefix = "email." }, CancellationToken.None);

        count.Should().Be(2, "only the dead email rows match");
        (await ReadAsync(mail1)).Should().Be((false, 0L, false));
        (await ReadAsync(mail2)).Should().Be((false, 0L, false));
        (await ReadAsync(other)).Dead.Should().BeTrue("the prefix filter leaves other aggregates dead");
        (await ReadAsync(live)).Attempts.Should().Be(2, "a row that is not dead is untouched");

        (await OutboxRequeue.RequeueAsync(_model, _factory, new OutboxRequeueFilter { Ids = new[] { other } }, CancellationToken.None))
            .Should().Be(1);

        var sink = new ScriptedSink(_ => EventDeliveryResult.Delivered);
        await DrainAsync(sink, Defaults(), Created);
        foreach (var id in new[] { mail1, mail2, other, live })
            (await ReadAsync(id)).Dispatched.Should().BeTrue();
    }

    [Theory]
    [InlineData("72h", 72 * 60)]
    [InlineData("30m", 30)]
    [InlineData("3.00:00:00", 72 * 60)]
    [InlineData("1d", 24 * 60)]
    public void RetryFor_parses_units_and_time_spans(string value, int minutes)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OutboxDeliverySettings.RetryForKey] = value,
        }).Build();
        OutboxDeliverySettings.FromConfiguration(config).RetryFor.Should().Be(TimeSpan.FromMinutes(minutes));
    }

    [Theory]
    [InlineData(OutboxDeliverySettings.RetryForKey, "soon")]
    [InlineData(OutboxDeliverySettings.MaxAttemptsKey, "-1")]
    [InlineData(OutboxDeliverySettings.BaseBackoffKey, "0s")]
    [InlineData(OutboxDeliverySettings.MaxBackoffKey, "1s")]
    public void A_bad_value_fails_naming_its_key(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [key] = value,
            [OutboxDeliverySettings.BaseBackoffKey] = key == OutboxDeliverySettings.BaseBackoffKey ? value : "2s",
        }).Build();
        var act = () => OutboxDeliverySettings.FromConfiguration(config);
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{key.Split(':')[^1]}*");
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(Created);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A real Postmark sink over a stub that counts requests and answers from a script.
    private static (IEventSink Sink, GuardedEventSink Guard, CountingHandler Handler) Postmark(
        Func<HttpRequestMessage, HttpResponseMessage> answer, ManualClock clock)
    {
        var handler = new CountingHandler(answer);
        var settings = PostmarkEventSinkTests.Settings();
        var sink = new PostmarkEventSink(new HttpClient(handler) { BaseAddress = PostmarkEventSink.DefaultBaseAddress }, settings);
        var guard = new GuardedEventSink("postmark", sink, Defaults(), clock, jitter: () => 0.0);
        return (new AggregatePrefixRoutingSink("email.", guard, null), guard, handler);
    }

    internal sealed class CountingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
        private int _sends;
        private int _searches;
        public CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;
        public int Sends => Volatile.Read(ref _sends);
        public int Searches => Volatile.Read(ref _searches);
        public List<string> SentEventIds { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                Interlocked.Increment(ref _searches);
            else
            {
                Interlocked.Increment(ref _sends);
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                lock (SentEventIds)
                    SentEventIds.Add(body["Metadata"]!["bifrost-event-id"]!.GetValue<string>());
            }
            return _answer(request);
        }
    }

    private static HttpResponseMessage Answer(int status, string body = "{}", TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        if (retryAfter is { } wait)
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
        return response;
    }

    // F5: a 429 used to be answered by sending every other queued row into the same refusal
    // (20 rows, 40 refused requests in 0.6 s). It now stops the sink for the pass.
    [Fact]
    public async Task A_429_stops_the_pass_and_backs_the_whole_sink_off()
    {
        var ids = new List<long>();
        for (var i = 0; i < 20; i++)
            ids.Add(await SeedAsync());
        var clock = new ManualClock();
        var refusing = true;
        var (sink, guard, handler) = Postmark(
            _ => refusing ? Answer(429, retryAfter: TimeSpan.FromSeconds(30)) : Answer(200, """{"MessageID":"m"}"""), clock);
        var delivery = Defaults();

        var outcome = await DrainAsync(sink, delivery, Created);

        handler.Sends.Should().Be(1, "after the first 429 no other row is sent into the same refusal");
        (await ReadAsync(ids[0])).Attempts.Should().Be(1);
        foreach (var id in ids.Skip(1))
            (await ReadAsync(id)).Should().Be((false, 0L, false), "a row the sink held back spends no attempt");
        OutboxDispatcher.NextDelay(outcome, 100, () => 0.0, null, delivery.BaseBackoff, delivery.MaxBackoff)
            .Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(30), "Retry-After is honoured");
        guard.Status.State.Should().Be(CdcSinkState.BackingOff);

        await DrainAsync(sink, delivery, Created.AddSeconds(10));
        handler.Sends.Should().Be(1, "inside the back-off nothing reaches the provider");

        clock.Now = clock.Now.AddSeconds(31);
        refusing = false;
        await DrainAsync(sink, delivery, Created.AddSeconds(31));
        handler.Sends.Should().Be(21, "once due, the probe succeeds and every row is sent once");
        foreach (var id in ids)
            (await ReadAsync(id)).Dispatched.Should().BeTrue();
        guard.Status.State.Should().Be(CdcSinkState.Healthy);
    }

    [Fact]
    public async Task A_server_error_backs_off_the_sink_but_not_other_sinks()
    {
        var mail = await SeedAsync();
        var mail2 = await SeedAsync();
        var hook = await SeedAsync(aggregate: "hook.ping");
        var clock = new ManualClock();
        var handler = new CountingHandler(_ => Answer(503));
        var postmark = new GuardedEventSink("postmark",
            new PostmarkEventSink(new HttpClient(handler) { BaseAddress = PostmarkEventSink.DefaultBaseAddress }, PostmarkEventSinkTests.Settings()),
            Defaults(), clock, jitter: () => 0.0);
        var other = new ScriptedSink(_ => EventDeliveryResult.Delivered);
        var sink = new AggregatePrefixRoutingSink("email.", postmark, other);

        await DrainAsync(sink, Defaults(), Created);

        handler.Sends.Should().Be(1);
        (await ReadAsync(mail2)).Should().Be((false, 0L, false));
        (await ReadAsync(hook)).Dispatched.Should().BeTrue("another sink's rows keep flowing while Postmark backs off");
        (await ReadAsync(mail)).Attempts.Should().Be(1);
    }

    // F2: a bad token used to be retried like any fault and dead-letter every email in 12.5 s,
    // with only warning lines to show for it. It now pauses the sink and holds the rows.
    [Fact]
    public async Task A_bad_token_holds_rows_without_spending_attempts_then_delivers()
    {
        var ids = new[] { await SeedAsync(), await SeedAsync(), await SeedAsync() };
        var clock = new ManualClock();
        var badToken = true;
        var (sink, guard, handler) = Postmark(
            _ => badToken ? Answer(401, """{"ErrorCode":10,"Message":"Bad or missing Server API token."}""") : Answer(200, """{"MessageID":"m"}"""),
            clock);
        var delivery = Defaults();

        await DrainAsync(sink, delivery, Created);
        handler.Sends.Should().Be(1, "the first 401 pauses the sink; no other email is sent");
        guard.Status.State.Should().Be(CdcSinkState.Paused);
        guard.Status.Reason.Should().Be("Postmark returned 401 with error code 10");

        // Two hours of a wrong token: the sink is probed now and then, and nothing is spent.
        for (var minute = 10; minute <= 120; minute += 10)
        {
            clock.Now = new DateTimeOffset(Created).AddMinutes(minute);
            await DrainAsync(sink, delivery, Created.AddMinutes(minute));
        }
        handler.Sends.Should().BeLessThan(20, "a paused sink is probed with back-off, not on every pass");
        foreach (var id in ids)
            (await ReadAsync(id)).Should().Be((false, 0L, false), "a configuration fault spends no attempt and kills no row");

        badToken = false;
        clock.Now = clock.Now.AddMinutes(10);
        await DrainAsync(sink, delivery, Created.AddMinutes(130));
        foreach (var id in ids)
            (await ReadAsync(id)).Dispatched.Should().BeTrue("once the token is fixed every held email goes");
        guard.Status.State.Should().Be(CdcSinkState.Healthy);
    }

    [Fact]
    public async Task A_configuration_reload_resumes_a_paused_sink_at_once()
    {
        var id = await SeedAsync();
        var clock = new ManualClock();
        var badToken = true;
        var (sink, guard, handler) = Postmark(_ => badToken ? Answer(401, """{"ErrorCode":10}""") : Answer(200), clock);

        await DrainAsync(sink, Defaults(), Created);
        guard.Status.State.Should().Be(CdcSinkState.Paused);

        badToken = false;
        guard.Resume("its configuration reloaded");
        await DrainAsync(sink, Defaults(), Created);
        (await ReadAsync(id)).Dispatched.Should().BeTrue("resuming does not wait for the next probe");
        handler.Sends.Should().Be(2);
    }

    [Theory]
    [InlineData(401, null)]
    [InlineData(403, null)]
    [InlineData(422, 400)]
    [InlineData(422, 401)]
    [InlineData(422, 405)]
    [InlineData(422, 412)]
    [InlineData(422, 413)]
    public void Token_sender_and_account_refusals_are_configuration_faults(int status, int? code)
        => PostmarkEventSink.ClassifyScope((System.Net.HttpStatusCode)status, code).Should().Be(EventFaultScope.Configuration);

    // F3: Postmark has no idempotency key. A send whose answer was lost was retried and
    // accepted again, so the email went out twice. The retry now asks Postmark first.
    [Fact]
    public async Task A_lost_answer_is_not_sent_twice()
    {
        var id = await SeedAsync();
        var clock = new ManualClock();
        var lose = true;
        CountingHandler? handler = null;
        var searches = new List<string>();
        var (sink, _, h) = Postmark(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                lock (searches) searches.Add(request.RequestUri!.PathAndQuery);
                var eventId = Uri.UnescapeDataString(request.RequestUri!.Query.Split("metadata_bifrost-event-id=")[1]);
                bool sent;
                lock (handler!.SentEventIds) sent = handler.SentEventIds.Contains(eventId);
                return Answer(200, sent
                    ? """{"TotalCount":1,"Messages":[{"MessageID":"0a129aee-e1cd-480d-b08d-4f48548ff48d","Status":"Sent"}]}"""
                    : """{"TotalCount":0,"Messages":[]}""");
            }
            if (lose)
            {
                lose = false; // Postmark took the email; the answer never came back.
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended");
            }
            return Answer(200, """{"MessageID":"second"}""");
        }, clock);
        handler = h;

        await DrainAsync(sink, Defaults(), Created);
        (await ReadAsync(id)).Should().Be((false, 1L, false));

        clock.Now = clock.Now.AddSeconds(31); // past the unknown-outcome delay
        await DrainAsync(sink, Defaults(), Created.AddSeconds(31));

        (await ReadAsync(id)).Dispatched.Should().BeTrue("the search found the accepted message");
        handler.Sends.Should().Be(1, "the email is not sent a second time");
        searches.Should().ContainSingle().Which.Should().Be(
            $"/messages/outbound?count=1&offset=0&metadata_bifrost-event-id={id}");
    }

    [Fact]
    public async Task An_unknown_outcome_waits_for_the_search_index_before_retrying()
    {
        await SeedAsync();
        var clock = new ManualClock();
        var (sink, _, _) = Postmark(_ => throw new TaskCanceledException("client timeout"), clock);

        var outcome = await DrainAsync(sink, Defaults(), Created);

        OutboxDispatcher.NextDelay(outcome, 100, () => 0.0).Should().BeGreaterThanOrEqualTo(PostmarkEventSink.UnknownOutcomeDelay);
    }

    [Fact]
    public async Task A_failed_search_falls_back_to_sending()
    {
        var id = await SeedAsync(attempts: 1); // a retry: the sink checks before sending
        var clock = new ManualClock();
        var (sink, _, handler) = Postmark(request => request.Method == HttpMethod.Get ? Answer(500) : Answer(200), clock);

        await DrainAsync(sink, Defaults(), Created);

        handler.Searches.Should().Be(1);
        handler.Sends.Should().Be(1, "mail is never held hostage to the search");
        (await ReadAsync(id)).Dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task A_first_attempt_sends_without_searching()
    {
        await SeedAsync();
        var (sink, _, handler) = Postmark(_ => Answer(200, """{"MessageID":"m"}"""), new ManualClock());
        await DrainAsync(sink, Defaults(), Created);
        handler.Searches.Should().Be(0);
        handler.Sends.Should().Be(1);
    }

    private sealed class SlowSink : IEventSink
    {
        private int _inFlight;
        public int MaxInFlight;
        public readonly List<string> Ids = new();

        public async ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            lock (Ids)
            {
                MaxInFlight = Math.Max(MaxInFlight, now);
                Ids.Add(idempotencyKey);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            Interlocked.Decrement(ref _inFlight);
            return EventDeliveryResult.Delivered;
        }
    }

    // F6: sends were strictly sequential, so one slow answer delayed every row behind it
    // (4 rows at 8 s each arrived at 8, 16, 24 and 32 s).
    [Fact]
    public async Task Slow_answers_overlap_up_to_the_concurrency_limit()
    {
        var ids = new List<long>();
        for (var i = 0; i < 8; i++)
            ids.Add(await SeedAsync());
        var sink = new SlowSink();
        var delivery = Defaults();
        delivery.MaxConcurrency.Should().Be(4, "the default is a small bound");

        await OutboxDispatcher.DrainOnceAsync(_model, _factory, sink, logger: null, 100, delivery.MaxAttempts,
            CancellationToken.None, utcNow: () => Created, retryFor: delivery.RetryFor, maxConcurrency: delivery.MaxConcurrency);

        sink.MaxInFlight.Should().Be(4, "four slow sends run at once, never more");
        foreach (var id in ids)
            (await ReadAsync(id)).Dispatched.Should().BeTrue();
    }

    [Fact]
    public void MaxConcurrency_is_configurable_and_at_least_one()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OutboxDeliverySettings.MaxConcurrencyKey] = "1",
        }).Build();
        OutboxDeliverySettings.FromConfiguration(config).MaxConcurrency.Should().Be(1);

        var zero = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OutboxDeliverySettings.MaxConcurrencyKey] = "0",
        }).Build();
        ((Action)(() => OutboxDeliverySettings.FromConfiguration(zero))).Should().Throw<InvalidOperationException>();
    }
}
