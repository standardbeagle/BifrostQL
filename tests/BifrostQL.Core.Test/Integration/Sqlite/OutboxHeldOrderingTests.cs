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
/// A held event (a deferred change set's <c>pending_hold</c> outbox row) blocks the later events
/// of its key, the way a failed row does, until the hold is released (state <c>pending</c>) or
/// discarded (state <c>suppressed</c>). The dispatcher used to read only dispatchable rows, so a
/// later event for the same row was delivered first and the held one arrived after it on release.
/// </summary>
public sealed class OutboxHeldOrderingTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_outbox_held_ordering;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private SqliteDbConnFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("DROP TABLE IF EXISTS widgets");
        await Exec("DROP TABLE IF EXISTS __outbox");
        await Exec("CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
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
                dead          INTEGER NOT NULL DEFAULT 0,
                change_set_id INTEGER NULL,
                state         TEXT NULL
            )
            """);
        _factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(_factory, new MetadataLoader(new[]
        {
            "main.widgets { emit-events: insert,update,delete }",
            ":root { outbox-table: main.__outbox }",
        })).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task HeldRow_BlocksLaterRowsOfItsKey_AndReleaseDeliversThemInIdOrder()
    {
        var held = await SeedAsync(widgetId: 1, op: "update", state: DeferredOutboxColumns.PendingHold, changeSet: 7);
        var later = await SeedAsync(widgetId: 1, op: "update", state: DeferredOutboxColumns.Pending, changeSet: 8);
        var otherKey = await SeedAsync(widgetId: 2, op: "insert", state: null, changeSet: null);

        var first = new RecordingSink();
        await DrainAsync(first);

        first.Ids.Should().Equal(new[] { otherKey.ToString() },
            "widget 1's later event waits behind its held event; widget 2 is not held");
        (await DispatchedAsync(later)).Should().BeFalse();
        (await DispatchedAsync(held)).Should().BeFalse();

        // Release the hold the way DeferredOutboxReleaseEngine does.
        await Exec($"UPDATE __outbox SET state = '{DeferredOutboxColumns.Pending}' WHERE change_set_id = 7 AND state = '{DeferredOutboxColumns.PendingHold}'");

        var second = new RecordingSink();
        await DrainAsync(second);
        second.Ids.Should().Equal(new[] { held.ToString(), later.ToString() }, "release delivers the key's events in id order");
    }

    [Fact]
    public async Task DiscardedHold_NoLongerBlocksItsKey()
    {
        var discarded = await SeedAsync(widgetId: 1, op: "update", state: DeferredOutboxColumns.Suppressed, changeSet: 7);
        var later = await SeedAsync(widgetId: 1, op: "update", state: DeferredOutboxColumns.Pending, changeSet: 8);

        var sink = new RecordingSink();
        await DrainAsync(sink);

        sink.Ids.Should().Equal(new[] { later.ToString() }, "a suppressed (undone) event is never delivered and blocks nothing");
        (await DispatchedAsync(discarded)).Should().BeFalse();
    }

    private Task<DrainOutcome> DrainAsync(IEventSink sink) =>
        OutboxDispatcher.DrainOnceAsync(_model, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5, CancellationToken.None);

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> SeedAsync(long widgetId, string op, string? state, long? changeSet)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, change_set_id, state)
            VALUES ('main.widgets', @op, @payload, '2026-07-15T10:00:00.0000000', @changeSet, @state);
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@op", op);
        cmd.Parameters.AddWithValue("@payload", $$"""{"id":{{widgetId}},"name":"w"}""");
        cmd.Parameters.AddWithValue("@changeSet", (object?)changeSet ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@state", (object?)state ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<bool> DispatchedAsync(long id)
    {
        await using var cmd = new SqliteCommand("SELECT dispatched_at IS NOT NULL FROM __outbox WHERE id = @id", _keepAlive);
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 1;
    }

    private sealed class RecordingSink : IEventSink
    {
        public List<string> Ids { get; } = new();

        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Ids.Add(envelope["id"]!.ToString());
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }
}
