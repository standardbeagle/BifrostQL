using System.Text.Json.Nodes;
using System.Threading.Channels;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Statewalk.Driver;

return await DriverHost.RunAsync(new OutboxBackoffDriver());

/// <summary>
/// Drives models/outbox-backoff.kdl through OutboxDispatcher's own loop and OutboxRequeue, on a SQLite outbox and a fake
/// clock. The loop arms one timer per wait: the driver reads it to know that a pass has ended, and how long the loop waits.
/// </summary>
sealed class OutboxBackoffDriver : IDriverHandler
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Backoff = TimeSpan.FromHours(1);

    private SqliteConnection? _database;
    private SqliteDbConnFactory _factory = null!;
    private IDbModel _model = null!;
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;
    private LoopClock _clock = null!;
    private Receiver _receiver = null!;
    private OutboxRequeue _requeue = null!;
    private DateTimeOffset _nextPass;
    private int _orders;
    private bool _late, _ignored;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "outbox-backoff", Adapters = ["dispatcher"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "empty-outbox")
            return DriverHost.Unsupported($"no fixture '{request.Fixture}'");
        await ShutdownAsync();
        if (_database is null)
            await CreateAsync();
        await ScalarAsync("DELETE FROM __outbox");
        _orders = 1;
        _late = _ignored = false;
        _clock = new LoopClock();
        _receiver = new Receiver(_clock, this);
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = _model, ["connFactory"] = _factory,
        })));
        var dispatcher = new OutboxDispatcher(endpoints, _receiver, jitter: () => 1.0,
            delivery: new OutboxDeliverySettings(TimeSpan.Zero, maxAttempts: 2, Backoff, Backoff)) { PollInterval = Poll, Time = _clock };
        _requeue = new OutboxRequeue(endpoints, dispatcher);
        _stop = new CancellationTokenSource();
        _loop = dispatcher.RunAsync(_stop.Token);
        await PassEndsAsync(ct);
        return DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
    {
        switch (request.Action)
        {
            case "changeOrder1" or "changeOrder1Again":
                await ChangeAsync(order: 1);
                return DriverHost.Done();
            case "changeAnotherOrder":
                await ChangeAsync(++_orders);
                return DriverHost.Done();
            case "mend":
                _receiver.Accepts = true;
                return DriverHost.Done();
            case "poll":
                await PassAsync(Poll, ct);
                _late |= await HealthyAsync() > 0;
                return DriverHost.Done();
            case "backoffEnds":
                await PassAsync(_receiver.DueAt - _clock.GetUtcNow(), ct);
                return DriverHost.Done();
            case "requeue":
                if (await _requeue.RequeueAsync(cancellationToken: ct) != 1)
                    return Reply.Fault("no dead event was re-queued");
                _receiver.DueAt = _clock.GetUtcNow();
                // A dispatcher that is not woken arms no timer: the clock stands still.
                _ignored |= !await PassEndsAsync(ct, within: TimeSpan.FromSeconds(3));
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
    }

    public async Task<Reply> ObserveAsync(Request request, CancellationToken ct) => DriverHost.Ok("Draining") with
    {
        Fields = new()
        {
            ["stuck"] = (string?)await ScalarAsync(
                "SELECT CASE WHEN dispatched_at IS NOT NULL THEN 'delivered' WHEN dead THEN 'dead' WHEN attempts > 0 THEN 'waiting' ELSE 'new' END " +
                "FROM __outbox WHERE payload = '{\"id\":1}' ORDER BY id LIMIT 1") ?? "none",
            ["later"] = Convert.ToInt32(await ScalarAsync(
                "SELECT COUNT(*) FROM __outbox WHERE payload = '{\"id\":1}' AND dispatched_at IS NULL AND id > (SELECT MIN(id) FROM __outbox WHERE payload = '{\"id\":1}')")),
            ["healthy"] = await HealthyAsync(),
            ["accepts"] = _receiver.Accepts,
            ["late"] = _late,
            ["overtaken"] = _receiver.Overtaken,
            ["early"] = _receiver.Early,
            ["ignored"] = _ignored,
        },
    };

    public async Task ShutdownAsync()
    {
        _stop?.Cancel();
        await _loop;
    }

    private async Task PassAsync(TimeSpan time, CancellationToken ct)
    {
        _clock.Advance(time);
        if (_clock.GetUtcNow() >= _nextPass && !await PassEndsAsync(ct, TimeSpan.FromSeconds(30)))
            throw new TimeoutException("the dispatcher was due and ended no pass");
    }

    /// <summary>Waits until the loop waits again; false when it does not within <paramref name="within"/>.</summary>
    private async Task<bool> PassEndsAsync(CancellationToken ct, TimeSpan? within = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(within ?? TimeSpan.FromSeconds(30));
        try
        {
            _nextPass = await _clock.Waits.Reader.ReadAsync(limit.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<int> HealthyAsync() => Convert.ToInt32(await ScalarAsync(
        "SELECT COUNT(*) FROM __outbox WHERE payload <> '{\"id\":1}' AND dispatched_at IS NULL"));

    private Task ChangeAsync(int order) => ScalarAsync(
        $"INSERT INTO __outbox (aggregate, op, payload, created_at) VALUES ('main.orders', 'update', '{{\"id\":{order}}}', '2026-07-15T10:00:00.0000000')");

    private async Task CreateAsync()
    {
        var connection = $"Data Source=outbox_backoff_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _database = new SqliteConnection(connection);
        await _database.OpenAsync();
        await ScalarAsync("CREATE TABLE orders (id INTEGER PRIMARY KEY)");
        await ScalarAsync("CREATE TABLE __outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0)");
        _factory = new SqliteDbConnFactory(connection);
        _model = await new DbModelLoader(_factory, new MetadataLoader(new[] { ":root { outbox-table: main.__outbox }" })).LoadAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var command = _database!.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() is { } value and not DBNull ? value : null;
    }

    /// <summary>The receiver: it refuses order 1 until it is mended, and notes an event that comes too early or out of order.</summary>
    private sealed class Receiver(TimeProvider clock, OutboxBackoffDriver driver) : IEventSink
    {
        private string? _first;

        public bool Accepts { get; set; }
        public bool Early { get; private set; }
        public bool Overtaken { get; private set; }
        public DateTimeOffset DueAt { get; set; }

        public async ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            if (envelope["subject"]!.ToString() != "1")
                return EventDeliveryResult.Delivered;
            _first ??= idempotencyKey;
            if (idempotencyKey != _first)
                Overtaken |= Convert.ToInt32(await driver.ScalarAsync($"SELECT COUNT(*) FROM __outbox WHERE id = {_first} AND dispatched_at IS NULL AND NOT dead")) > 0;
            else
                Early |= clock.GetUtcNow() < DueAt;
            if (Accepts)
                return EventDeliveryResult.Delivered;
            if (idempotencyKey == _first)
                DueAt = clock.GetUtcNow() + Backoff;
            return EventDeliveryResult.TransientFailure;
        }
    }

    /// <summary>A fake clock that says until when the loop waits, each time it begins to.</summary>
    private sealed class LoopClock : FakeTimeProvider
    {
        public Channel<DateTimeOffset> Waits { get; } = Channel.CreateUnbounded<DateTimeOffset>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Waits.Writer.TryWrite(GetUtcNow() + dueTime);
            return timer;
        }
    }
}
