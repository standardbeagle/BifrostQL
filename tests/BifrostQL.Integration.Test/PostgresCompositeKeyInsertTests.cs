using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// An insert into a PostgreSQL table with a composite primary key read its identity with
/// <c>SELECT lastval()</c>, which throws "lastval is not yet defined in this session" on a
/// connection that has advanced no sequence: the insert failed with <c>DATABASE_ERROR</c>
/// (and its batch rolled back) whenever the pool handed out such a connection, and succeeded
/// on one that had. The insert now returns no identity; the written key names the row.
/// The database has no sequence at all, so no pooled session can have defined
/// <c>lastval()</c>.
/// </summary>
public sealed class PostgresCompositeKeyInsertTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE positions (account_id INT NOT NULL, instrument_id INT NOT NULL, quantity INT NOT NULL,
            PRIMARY KEY (account_id, instrument_id));
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("composite_key_insert", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task An_insert_into_a_composite_key_table_writes_the_row()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(
            "mutation { positions(insert: { account_id: 0, instrument_id: 2, quantity: 5 }) }"));

        (await _host.CountAsync("SELECT count(*) FROM positions WHERE account_id = 0 AND instrument_id = 2 AND quantity = 5")).Should().Be(1);
    }

    /// <summary>
    /// Control, green with or without the fix: with no hook applying, a batch's run of inserts goes
    /// out as one multi-row <c>INSERT … RETURNING</c> and never read <c>lastval()</c>. A batch whose
    /// inserts run one by one (a CDC <c>emit-events</c> table) did, as the StockExchange scenario's
    /// <c>positions_batch</c> showed.
    /// </summary>
    [Fact]
    public async Task A_batch_of_inserts_and_an_update_on_a_composite_key_table_commits()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        await _host!.CountAsync("INSERT INTO positions VALUES (1, 1, 1) RETURNING 1");

        var reply = await _host.PostAsync(
            "mutation { positions_batch(actions: [{ insert: { account_id: 1, instrument_id: 2, quantity: 3 } }, " +
            "{ insert: { account_id: 2, instrument_id: 1, quantity: 4 } }, { update: { account_id: 1, instrument_id: 1, quantity: 9 } }]) }");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("positions_batch").GetInt32().Should().Be(3);
        (await _host.RowsAsync("SELECT account_id, instrument_id, quantity FROM positions ORDER BY 1, 2"))
            .Select(r => $"{r["account_id"]}/{r["instrument_id"]}={r["quantity"]}")
            .Should().Equal("1/1=9", "1/2=3", "2/1=4");
    }
}
