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
/// The outbox claim columns (<c>claimed_by</c>, <c>claimed_until</c>) let several hosts drain one
/// outbox. A row another host holds under a live claim is not delivered, and it holds its key, so
/// this host never delivers a later event of that key first. A claim that lapsed (its host
/// stopped) is taken over. A delivered row's claim is cleared. The concurrent proof against real
/// engines is <c>OutboxConcurrentDispatcherTests</c>.
/// </summary>
public sealed class OutboxClaimTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_outbox_claims;Mode=Memory;Cache=Shared";
    private const string Live = "2999-01-01 00:00:00";
    private const string Lapsed = "2000-01-01 00:00:00";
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
                claimed_by    TEXT NULL,
                claimed_until TEXT NULL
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
    public async Task RowUnderAnotherHostsLiveClaim_IsNotDelivered_AndHoldsItsKey()
    {
        var claimedElsewhere = await SeedAsync(widgetId: 1, claimedBy: "other-host", claimedUntil: Live);
        var laterSameKey = await SeedAsync(widgetId: 1);
        var otherKey = await SeedAsync(widgetId: 2);

        var sink = new RecordingSink();
        await DrainAsync(sink);

        sink.Ids.Should().Equal(new[] { otherKey.ToString() },
            "widget 1's first event is another host's, so its later event must wait for it");
        (await ClaimOfAsync(claimedElsewhere)).Should().Be(("other-host", false), "another host's claim is left alone");
        (await ClaimOfAsync(laterSameKey)).Should().Be(((string?)null, false));
    }

    [Fact]
    public async Task LapsedClaim_IsTakenOver_AndDeliveredRowsClearTheirClaim()
    {
        var lapsed = await SeedAsync(widgetId: 1, claimedBy: "crashed-host", claimedUntil: Lapsed);
        var next = await SeedAsync(widgetId: 1);

        var sink = new RecordingSink();
        await DrainAsync(sink);

        sink.Ids.Should().Equal(new[] { lapsed.ToString(), next.ToString() }, "a stopped host's rows are retried, in id order");
        (await ClaimOfAsync(lapsed)).Should().Be(((string?)null, true));
        (await ClaimOfAsync(next)).Should().Be(((string?)null, true));
    }

    // Claims are stamped and compared with the database server's clock, never the host's: a
    // host whose clock runs hours ahead must not read another host's live claim as lapsed.
    [Fact]
    public async Task HostClockFarAhead_DoesNotTakeAnotherHostsLiveClaim()
    {
        var claimedElsewhere = await SeedAsync(widgetId: 1, claimedBy: "other-host");
        await StampClaimAsync(claimedElsewhere, "datetime('now', '+120 seconds')");
        var otherKey = await SeedAsync(widgetId: 2);

        var sink = new RecordingSink();
        await DrainAsync(sink, utcNow: () => DateTime.UtcNow.AddHours(6));

        sink.Ids.Should().Equal(new[] { otherKey.ToString() },
            "the claim has two minutes left by the database's clock, whatever this host's clock says");
        (await ClaimOfAsync(claimedElsewhere)).Should().Be(("other-host", false));
    }

    // The mirror case: a host whose clock runs hours behind still takes a claim that lapsed by
    // the database's clock, so a stopped host's rows are not stranded behind a slow clock.
    [Fact]
    public async Task HostClockFarBehind_StillTakesAClaimTheDatabaseSeesAsLapsed()
    {
        var lapsed = await SeedAsync(widgetId: 1, claimedBy: "crashed-host");
        await StampClaimAsync(lapsed, "datetime('now', '-60 seconds')");

        var sink = new RecordingSink();
        await DrainAsync(sink, utcNow: () => DateTime.UtcNow.AddHours(-6));

        sink.Ids.Should().Equal(new[] { lapsed.ToString() }, "the claim lapsed a minute ago by the database's clock");
        (await ClaimOfAsync(lapsed)).Should().Be(((string?)null, true));
    }

    private Task<DrainOutcome> DrainAsync(IEventSink sink, Func<DateTime>? utcNow = null) =>
        OutboxDispatcher.DrainOnceAsync(_model, _factory, sink, logger: null, batchSize: 100, maxAttempts: 5,
            CancellationToken.None, utcNow: utcNow);

    // Stamps claimed_until with an SQLite time expression (a test constant), evaluated by the database.
    private async Task StampClaimAsync(long id, string untilSql)
    {
        await using var cmd = new SqliteCommand($"UPDATE __outbox SET claimed_until = {untilSql} WHERE id = @id", _keepAlive);
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> SeedAsync(long widgetId, string? claimedBy = null, string? claimedUntil = null)
    {
        await using var cmd = new SqliteCommand(
            """
            INSERT INTO __outbox(aggregate, op, payload, created_at, claimed_by, claimed_until)
            VALUES ('main.widgets', 'update', @payload, '2026-07-15T10:00:00.0000000', @claimedBy, @claimedUntil);
            SELECT last_insert_rowid();
            """, _keepAlive);
        cmd.Parameters.AddWithValue("@payload", $$"""{"id":{{widgetId}},"name":"w"}""");
        cmd.Parameters.AddWithValue("@claimedBy", (object?)claimedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@claimedUntil", (object?)claimedUntil ?? DBNull.Value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<(string? ClaimedBy, bool Dispatched)> ClaimOfAsync(long id)
    {
        await using var cmd = new SqliteCommand("SELECT claimed_by, dispatched_at IS NOT NULL FROM __outbox WHERE id = @id", _keepAlive);
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1) == 1);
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
