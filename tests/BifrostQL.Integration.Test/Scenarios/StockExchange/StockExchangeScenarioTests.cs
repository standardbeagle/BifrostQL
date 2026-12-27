using System.Globalization;
using System.Net;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

/// <summary>
/// A toy stock exchange behind BifrostQL on every engine. Seeded traders submit mixed
/// insert/update/delete <c>_batch</c> mutations of orders, fills, ledger entries and positions,
/// some above <c>bulk-batch-threshold</c>, and one deliberately poisoned batch per round that fails
/// mid-way on a CHECK, a foreign key, an enum or the ledger trigger's overdraft refusal. After every
/// round direct SQL checks that the ledger balances, that positions equal the sum of fills, that
/// every table equals the oracle, so nothing of a failed batch persisted. Two hosts share
/// the database and both drain the CDC outbox. Mid-run, a migration adds <c>orders.client_tag</c>
/// and the schema reloads (<c>POST /_schema-reload</c>, or <c>NOTIFY</c> on PostgreSQL) while the
/// traders and readers keep going. Finally the read surfaces (grouped aggregates, a pivot,
/// multi-hop <c>_agg</c>, link sort, paging over the row ceiling) are compared with oracles.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class StockExchangeScenarioTests(ITestOutputHelper output)
{
    private const int Rounds = 6;
    private const int MigrationRound = 3;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [SkippableTheory]
    [InlineData(ExchangeEngine.SqlServer, 4, 20261204)]
    [InlineData(ExchangeEngine.Postgres, 4, 20261205)]
    [InlineData(ExchangeEngine.MySql, 4, 20261206)]
    // SQLite has one writer at a time: two traders, whose transactions queue on the write lock.
    [InlineData(ExchangeEngine.Sqlite, 2, 20261207)]
    public async Task Traders_trade_through_poisoned_batches_a_migration_and_two_cdc_dispatchers(
        ExchangeEngine engine, int traderCount, int seed)
    {
        Skip.IfNot(ExchangeDatabase.IsConfigured(engine), ExchangeDatabase.IsConfigured(engine) ? "" : ExchangeDatabase.NotConfiguredReason(engine));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using var db = await ExchangeDatabase.CreateAsync(engine, "stock exchange scenario");
        foreach (var statement in ExchangeSchema.Ddl(engine).Concat(ExchangeOracle.SeedSql(traderCount)))
            await db.ExecuteAsync(statement);

        var deliveries = new DeliveryLog();
        var metadata = ExchangeHost.Metadata(db, withReloadChannel: engine == ExchangeEngine.Postgres);
        await using var hostA = await ExchangeHost.StartAsync("a", db, deliveries, metadata);
        await using var hostB = await ExchangeHost.StartAsync("b", db, deliveries, metadata);
        var hosts = new[] { hostA, hostB };

        var oracle = new ExchangeOracle();
        oracle.SeedArchive();
        var traders = Enumerable.Range(0, traderCount)
            .Select(t => new Trader(t, seed, hosts[t % 2], oracle)).ToList();

        await Task.WhenAll(traders.Select(t => t.DepositAsync()));
        await CheckInvariantsAsync(db, oracle, traders, "after deposits");

        MigrationReport? migration = null;
        var linesBeforeMigration = Array.Empty<int>();
        var linesAfterMigration = Array.Empty<int>();
        for (var round = 1; round <= Rounds; round++)
        {
            foreach (var trader in traders)
                trader.BeginRound();
            var tagged = round > MigrationRound;
            var trading = traders.Select(t => t.RoundAsync(round, tagged)).ToList();
            if (round == MigrationRound)
            {
                linesBeforeMigration = hosts.Select(h => h.Logs.Lines.Count).ToArray();
                var migrating = MigrateAsync(db, hosts, traders);
                var readers = hosts.Select(h => ReadArchiveUntilAsync(h, migrating)).ToList();
                await Task.WhenAll(trading.Append(migrating).Concat(readers));
                migration = await migrating;
                migration = migration with { Reads = readers.Sum(r => r.Result) };
                linesAfterMigration = hosts.Select(h => h.Logs.Lines.Count).ToArray();
            }
            else
            {
                await Task.WhenAll(trading);
            }
            await CheckInvariantsAsync(db, oracle, traders, $"after round {round}");
        }
        output.WriteLine($"{engine}: trading done at {clock.Elapsed.TotalSeconds:F1}s");

        AssertPoisons(engine, traders.SelectMany(t => t.Poisons).ToList());
        traders.Sum(t => t.BulkSizedBatches).Should().BeGreaterThan(0, "control: some valid batches reached bulk-batch-threshold");
        var duringMigration = hosts.SelectMany((h, i) =>
            h.Logs.Lines.Take(linesAfterMigration[i]).Skip(linesBeforeMigration[i])).ToList();
        AssertBulkPathRan(engine, hosts, duringMigration);

        // The migration landed mid-round, both hosts serve the new column, and tagged orders were written.
        migration.Should().NotBeNull();
        migration!.Reads.Should().BeGreaterThan(0, "the readers ran while the migration landed");
        foreach (var host in hosts)
            (await host.OrderColumnsAsync()).Should().Contain("client_tag", $"host {host.Name} reloaded");
        oracle.Orders.Values.Count(o => o.Tag is not null).Should().BeGreaterThan(0, "control: orders after the migration carry a tag");
        var tags = await hostB.DataAsync(
            $"{{ orders(filter: {{ client_tag: {{ _eq: \"t0r{MigrationRound + 1}\" }} }}, sort: [id_asc], limit: {ExchangeOracle.Ceiling}) {{ data {{ id client_tag }} }} }}");
        tags.GetProperty("orders").GetProperty("data").EnumerateArray().Select(o => o.GetProperty("id").GetInt32())
            .Should().Equal(oracle.Orders.Values.Where(o => o.Tag == $"t0r{MigrationRound + 1}").Select(o => o.Id).OrderBy(i => i));

        await AssertCdcAsync(db, oracle, deliveries, hosts);
        output.WriteLine($"{engine}: cdc done at {clock.Elapsed.TotalSeconds:F1}s");

        await AssertReadsAsync(db, oracle, hostA, hostB);
        output.WriteLine($"{engine}: finished in {clock.Elapsed.TotalSeconds:F1}s " +
                         $"({oracle.Orders.Count} orders, {oracle.Fills.Count} fills, {oracle.Ledger.Count} ledger entries, {deliveries.All.Count} events)");
    }

    /// <summary>
    /// <c>schema-reload-channel</c> is PostgreSQL's alone: on the other engines model load refuses
    /// it: a host configured with it starts, but its model never loads and every request is refused.
    /// </summary>
    [SkippableTheory]
    [InlineData(ExchangeEngine.SqlServer)]
    [InlineData(ExchangeEngine.MySql)]
    [InlineData(ExchangeEngine.Sqlite)]
    public async Task The_notify_channel_is_refused_off_postgres(ExchangeEngine engine)
    {
        Skip.IfNot(ExchangeDatabase.IsConfigured(engine), ExchangeDatabase.IsConfigured(engine) ? "" : ExchangeDatabase.NotConfiguredReason(engine));
        await using var db = await ExchangeDatabase.CreateAsync(engine, "stock exchange channel refusal");
        foreach (var statement in ExchangeSchema.Ddl(engine))
            await db.ExecuteAsync(statement);

        // The host starts, but the endpoint's model never loads: every request is refused, and
        // the log names the key.
        await using (var refused = await ExchangeHost.StartAsync("a", db, new DeliveryLog(), ExchangeHost.Metadata(db, withReloadChannel: true)))
        {
            var reply = await refused.GraphQlAsync("{ instruments { total } }");
            reply.RootElement.GetProperty("errors")[0].GetProperty("message").GetString().Should().Be("The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.");
            refused.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Message.Contains(ChannelKey, StringComparison.Ordinal),
                "the load failure is logged naming the key");
        }

        // Control: the same metadata without the channel serves.
        await using var served = await ExchangeHost.StartAsync("a", db, new DeliveryLog(), ExchangeHost.Metadata(db, withReloadChannel: false));
        (await served.DataAsync("{ instruments { total } }")).GetProperty("instruments").GetProperty("total").GetInt32().Should().Be(0);
    }

    private const string ChannelKey = "schema-reload-channel";

    private sealed record MigrationReport(int Reads);

    /// <summary>
    /// Waits until every trader's order batch of the round has committed (so fills, ledger and
    /// position batches are still to come), adds <c>orders.client_tag</c>, and reloads both hosts.
    /// </summary>
    private async Task<MigrationReport> MigrateAsync(ExchangeDatabase db, IReadOnlyList<ExchangeHost> hosts, IReadOnlyList<Trader> traders)
    {
        await Task.WhenAll(traders.Select(t => t.OrdersCommitted.Task));
        foreach (var host in hosts)
            (await host.OrderColumnsAsync()).Should().NotContain("client_tag", "control: no column before the migration");
        await db.ExecuteAsync(ExchangeSchema.AddClientTag(db.Engine));

        if (db.Engine == ExchangeEngine.Postgres)
        {
            // One NOTIFY reloads every listening host.
            await db.ExecuteAsync($"NOTIFY {ExchangeSchema.ReloadChannel}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var host in hosts)
                while (!(await host.OrderColumnsAsync()).Contains("client_tag"))
                    await Task.Delay(20, timeout.Token);
        }
        else
        {
            foreach (var host in hosts)
            {
                var (status, body) = await host.ReloadAsync();
                status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
                body.RootElement.GetProperty("status").GetString().Should().Be("reloaded");
                body.RootElement.GetProperty("changed").GetBoolean().Should().BeTrue();
            }
        }
        return new MigrationReport(0);
    }

    /// <summary>
    /// Reads the archived orders (rows no trader touches) through GraphQL and OData until the
    /// migration finishes. Every answer must be the archive exactly; the only refusal allowed is
    /// the retryable "schema was reloaded" one.
    /// </summary>
    private static async Task<int> ReadArchiveUntilAsync(ExchangeHost host, Task migrating)
    {
        var expected = ExchangeOracle.ArchivedOrders()
            .Select(o => $"{o.Id}|{o.Quantity}|{ExchangeOracle.Dec(o.Price)}|{o.Status}").ToList();
        var reads = 0;
        var retried = 0;
        do
        {
            var reply = await host.GraphQlAsync(
                $"{{ orders(filter: {{ id: {{ _gte: {ExchangeOracle.ArchiveFirstOrder} }} }}, sort: [id_asc]) {{ data {{ id quantity price status }} }} }}");
            if (reply.RootElement.TryGetProperty("errors", out var errors))
            {
                errors[0].GetProperty("message").GetString().Should().Be(QueryIntentExecutor.StaleModelMessage, errors.GetRawText());
                retried++;
            }
            else
            {
                reply.RootElement.GetProperty("data").GetProperty("orders").GetProperty("data").EnumerateArray()
                    .Select(o => $"{o.GetProperty("id").GetInt32()}|{o.GetProperty("quantity").GetInt32()}|{Dec(o.GetProperty("price"))}|{o.GetProperty("status").GetString()}")
                    .Should().Equal(expected, $"GraphQL on host {host.Name} during the migration");
            }

            var (status, body) = await host.ODataAsync(
                $"/odata/orders?$filter=id ge {ExchangeOracle.ArchiveFirstOrder}&$orderby=id&$select=id,quantity,price,status");
            if (status != HttpStatusCode.OK)
            {
                body.RootElement.GetRawText().Should().Contain(QueryIntentExecutor.StaleModelMessage, $"OData {(int)status} on host {host.Name}");
                retried++;
            }
            else
            {
                body.RootElement.GetProperty("value").EnumerateArray()
                    .Select(o => $"{o.GetProperty("id").GetInt32()}|{o.GetProperty("quantity").GetInt32()}|{Dec(o.GetProperty("price"))}|{o.GetProperty("status").GetString()}")
                    .Should().Equal(expected, $"OData on host {host.Name} during the migration");
            }
            reads++;
        } while (!migrating.IsCompleted);
        return reads;
    }

    private static string Dec(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? ExchangeDatabase.Normalize(value.GetString()!)
        : ExchangeDatabase.Normalize(value.GetDecimal());

    /// <summary>The direct-SQL checks after every round.</summary>
    private static async Task CheckInvariantsAsync(ExchangeDatabase db, ExchangeOracle oracle, IReadOnlyList<Trader> traders, string when)
    {
        // The ledger balances.
        var debits = await db.DecimalAsync("SELECT SUM(amount) FROM ledger_entries WHERE side = 'D'");
        var credits = await db.DecimalAsync("SELECT SUM(amount) FROM ledger_entries WHERE side = 'C'");
        debits.Should().Be(credits, $"debits equal credits {when}");
        debits.Should().Be(oracle.Ledger.Values.Where(l => l.Side == "D").Sum(l => l.Amount), when);

        // The trigger kept each account's cash at its ledger balance; no client is overdrawn.
        var cash = await db.RowsAsync(
            "SELECT a.id, a.cash, (SELECT COALESCE(SUM(CASE WHEN l.side = 'C' THEN l.amount ELSE -l.amount END), 0) FROM ledger_entries l WHERE l.account_id = a.id) FROM accounts a ORDER BY a.id");
        foreach (var row in cash)
        {
            row[1].Should().Be(row[2], $"account {row[0]} cash equals its ledger balance {when}");
            var account = int.Parse(row[0]!, Inv);
            row[1].Should().Be(ExchangeOracle.Dec(oracle.Cash(account)), $"account {account} cash {when}");
        }
        foreach (var t in Enumerable.Range(0, traders.Count))
            oracle.Cash(ExchangeOracle.ClientAccount(t)).Should().BeGreaterThanOrEqualTo(0);

        // Positions equal the sum of fills.
        var drift = await db.RowsAsync(
            """
            SELECT p.account_id, p.instrument_id, p.quantity,
                   (SELECT COALESCE(SUM(CASE WHEN o.side = 'buy' THEN f.quantity ELSE -f.quantity END), 0)
                    FROM fills f JOIN orders o ON o.id = f.order_id
                    WHERE o.account_id = p.account_id AND f.instrument_id = p.instrument_id)
            FROM positions p
            """);
        foreach (var row in drift)
            row[2].Should().Be(row[3], $"position ({row[0]}, {row[1]}) equals the sum of its fills {when}");
        (await db.CountAsync(
            "SELECT COUNT(*) FROM (SELECT DISTINCT o.account_id, f.instrument_id FROM fills f JOIN orders o ON o.id = f.order_id) k")).Should()
            .BeLessThanOrEqualTo(drift.Count, $"every filled (account, instrument) has a position {when}");

        // Every table equals the oracle, so nothing of a failed batch persisted.
        await AssertRowsAsync(db, $"SELECT id, account_id, instrument_id, {db.Text("side")}, quantity, price, status, trade_day, "
                                  + (await HasColumnAsync(db, "orders", "client_tag") ? "client_tag" : db.Text("NULL")) + " FROM orders ORDER BY id",
            oracle.Orders.Values.OrderBy(o => o.Id).Select(o => o.Key()), $"orders {when}");
        await AssertRowsAsync(db, "SELECT id, order_id, instrument_id, quantity, price, trade_day FROM fills ORDER BY id",
            oracle.Fills.Values.OrderBy(f => f.Id).Select(f => f.Key()), $"fills {when}");
        await AssertRowsAsync(db, "SELECT id, txn_id, account_id, side, amount FROM ledger_entries ORDER BY id",
            oracle.Ledger.Values.OrderBy(l => l.Id).Select(l => l.Key()), $"ledger {when}");
        await AssertRowsAsync(db, "SELECT account_id, instrument_id, quantity FROM positions ORDER BY account_id, instrument_id",
            oracle.Positions.OrderBy(p => p.Key.Account).ThenBy(p => p.Key.Instrument)
                .Select(p => new[] { p.Key.Account.ToString(Inv), p.Key.Instrument.ToString(Inv), p.Value.ToString(Inv) }),
            $"positions {when}");

        // One outbox row per committed fill and position write; a failed batch wrote none.
        (await db.CountAsync("SELECT COUNT(*) FROM __outbox")).Should().Be(oracle.ExpectedEvents, $"outbox rows {when}");
    }

    private static async Task<bool> HasColumnAsync(ExchangeDatabase db, string table, string column)
    {
        try
        {
            await db.RowsAsync($"SELECT {column} FROM {table} WHERE 1 = 0");
            return true;
        }
        catch (System.Data.Common.DbException)
        {
            return false;
        }
    }

    private static async Task AssertRowsAsync(ExchangeDatabase db, string sql, IEnumerable<string[]> expected, string what)
    {
        var actual = (await db.RowsAsync(sql)).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToList();
        var wanted = expected.Select(r => string.Join("|", r)).ToList();
        var missing = wanted.Except(actual).Take(5).ToList();
        var extra = actual.Except(wanted).Take(5).ToList();
        if (missing.Count > 0 || extra.Count > 0 || actual.Count != wanted.Count)
            throw new Xunit.Sdk.XunitException(
                $"{what}: {actual.Count} rows, expected {wanted.Count}.\n missing: {string.Join("; ", missing)}\n extra: {string.Join("; ", extra)}");
    }

    /// <summary>Each poisoned batch failed whole, naming its action and the rule it broke.</summary>
    private void AssertPoisons(ExchangeEngine engine, IReadOnlyList<PoisonOutcome> poisons)
    {
        foreach (var p in poisons)
            output.WriteLine($"poison t{p.Trader} r{p.Round} {p.Kind} size {p.Size} at {p.PoisonIndex}: code={p.Code} index={p.ActionIndex} constraint={p.Constraint} message={p.Message}");
        poisons.Select(p => p.Kind).Distinct().Should().HaveCount(Enum.GetValues<PoisonKind>().Length, "every poison kind ran");
        poisons.Where(p => p.Size >= 50).Select(p => p.Table).Distinct().Should().Contain(new[] { "orders", "ledger_entries" },
            "control: poisoned batches at bulk size on the set-based tables");

        foreach (var p in poisons)
        {
            var (code, constraint, message) = ExpectedRefusal(engine, p.Kind);
            var because = $"t{p.Trader} r{p.Round} {p.Kind} ({p.Size} actions, poison at {p.PoisonIndex}): {p.Raw}";
            p.HadData.Should().BeFalse(because);
            p.Code.Should().Be(code, because);
            p.ActionIndex.Should().Be(p.PoisonIndex, because);
            p.Constraint.Should().Be(constraint, because);
            if (message is not null)
                p.Message.Should().Be(message, because);
        }
    }

    /// <summary>The documented refusal per poison kind and engine.</summary>
    private static (string Code, string? Constraint, string? Message) ExpectedRefusal(ExchangeEngine engine, PoisonKind kind) => kind switch
    {
        PoisonKind.QuantityCheck => ("CHECK_VIOLATION", "orders_quantity_positive", null),
        PoisonKind.PriceCheck => ("CHECK_VIOLATION", "orders_price_positive", null),
        // PostgreSQL's enum type refuses the cast (22P02); the others check a list.
        PoisonKind.SideEnum => engine switch
        {
            ExchangeEngine.Postgres => ("INVALID_VALUE", null, null),
            ExchangeEngine.MySql => ("INVALID_VALUE", null, null),
            _ => ("CHECK_VIOLATION", "orders_side_enum", null),
        },
        PoisonKind.MissingOrder => ("FOREIGN_KEY_VIOLATION", engine == ExchangeEngine.Sqlite ? null : "fills_order_fk", null),
        _ => ("VALIDATION_FAILED", engine == ExchangeEngine.Postgres ? "ledger_no_overdraft" : null, ExchangeSchema.OverdraftMessage),
    };

    private static bool IsOvertakenByMigration(ExchangeEngine engine, (string Category, LogLevel Level, string Message) line) =>
        engine == ExchangeEngine.SqlServer
        && line.Category == "BifrostQL.BulkBatch"
        && line.Message.StartsWith("Bulk batch staging failed for orders;", StringComparison.Ordinal)
        && line.Message.Contains("BulkBatchStagingException: Schema changed after the target table was created.", StringComparison.Ordinal);

    /// <summary>
    /// The set-based path ran for the bulk-sized order and ledger batches: the planner logs a
    /// "skipped" line for a batch it refuses, and logged one for fills (their CDC hook) but none
    /// for orders or the ledger. SQLite has no bulk executor.
    /// </summary>
    private void AssertBulkPathRan(
        ExchangeEngine engine, IReadOnlyList<ExchangeHost> hosts,
        IReadOnlyList<(string Category, LogLevel Level, string Message)> duringMigration)
    {
        var lines = hosts.SelectMany(h => h.Logs.Lines).Where(l => l.Category == "BifrostQL.BulkBatch").ToList();
        // No batch falls back from staging. A label the enum lacks used to reach binary COPY on
        // PostgreSQL (22P02) and fall back to the per-row path; server validation now refuses it
        // from the native type's own labels, with the same INVALID_VALUE, before anything stages.
        // AssertPoisons pins that the enum poison ran; PostgresBulkBatchChunkedStagingTests is the
        // control that a staging failure still logs this warning.
        var fallbacks = lines.Where(l => l.Level >= LogLevel.Warning).Select(l => l.Message).ToList();
        // One cause is allowed, and only in the round of the migration: SQL Server refuses to clone
        // orders into the staging table when the new column lands in between (error 539), and the
        // batch then runs per row, as it should.
        var overtaken = duringMigration.Where(l => IsOvertakenByMigration(engine, l)).Select(l => l.Message).ToList();
        output.WriteLine($"{engine}: {overtaken.Count} staging attempts overtaken by the migration");
        foreach (var message in overtaken)
            fallbacks.Remove(message);
        fallbacks.Should().BeEmpty("no batch falls back from staging, an enum poison included");
        if (engine == ExchangeEngine.Sqlite)
            return;
        // Below the threshold every table is skipped; that says nothing about the path.
        var refusals = lines.Select(l => l.Message).Where(m => !m.Contains("below bulk-batch-threshold", StringComparison.Ordinal)).ToList();
        refusals.Should().Contain(m => m.StartsWith("Bulk batch fast path skipped for fills:", StringComparison.Ordinal),
            "control: a bulk-sized fills batch is refused the fast path (the CDC hook applies to fills)");
        refusals.Should().NotContain(m => m.StartsWith("Bulk batch fast path skipped for orders:", StringComparison.Ordinal)
            || m.StartsWith("Bulk batch fast path skipped for ledger_entries:", StringComparison.Ordinal));
    }

    /// <summary>Both hosts drained the outbox: every event once, each position's writes in order.</summary>
    private static async Task AssertCdcAsync(ExchangeDatabase db, ExchangeOracle oracle, DeliveryLog deliveries, IReadOnlyList<ExchangeHost> hosts)
    {
        deliveries.Expect(oracle.ExpectedEvents);
        await deliveries.Drained.WaitAsync(TimeSpan.FromSeconds(60));
        var all = deliveries.All;
        all.GroupBy(d => d.OutboxId).Where(g => g.Count() > 1).Select(g => g.Key).Should().BeEmpty("no event is delivered twice");
        all.Should().HaveCount((int)oracle.ExpectedEvents);
        // The dispatcher hands an event to the sink, then stamps dispatched_at in a second
        // statement, so Drained (the last delivery) can arrive before the last stamp: on a slow
        // runner (CI, MySQL) one row was still unstamped here. Wait for the stamp the delivery
        // already earned; a row that never gets one still fails at the deadline.
        var unstamped = await db.CountAsync("SELECT COUNT(*) FROM __outbox WHERE dispatched_at IS NULL");
        using (var settle = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            while (unstamped > 0 && !settle.IsCancellationRequested)
            {
                await Task.Delay(50, CancellationToken.None);
                unstamped = await db.CountAsync("SELECT COUNT(*) FROM __outbox WHERE dispatched_at IS NULL");
            }
        unstamped.Should().Be(0, "every delivered event is stamped dispatched_at");

        var fills = all.Where(d => d.Aggregate.EndsWith("fills", StringComparison.Ordinal)).ToList();
        fills.Select(d => d.Data["id"]!.GetValue<int>()).Order().Should().Equal(oracle.Fills.Keys.Order(), "every fill emitted one event");

        var positions = all.Where(d => d.Aggregate.EndsWith("positions", StringComparison.Ordinal))
            .GroupBy(d => (Account: d.Data["account_id"]!.GetValue<int>(), Instrument: d.Data["instrument_id"]!.GetValue<int>()));
        foreach (var key in positions)
        {
            key.Select(d => d.Subject).Distinct().Should().HaveCount(1, $"position {key.Key} has one subject");
            var ordered = key.OrderBy(d => d.Sequence).ToList();
            ordered.Select(d => d.OutboxId).Should().BeInAscendingOrder($"position {key.Key} events arrive in outbox order");
            ordered.Select(d => d.Data["quantity"]!.GetValue<int>()).Should().Equal(oracle.PositionWrites[key.Key],
                $"position {key.Key} events carry its writes in commit order");
        }
        positions.Select(p => p.Key).Should().BeEquivalentTo(oracle.PositionWrites.Keys);
        // Which host delivers is a race: a host that wakes to a 100-row backlog drains it pass
        // after pass while the other sleeps its 5 s poll, so the split is not asserted. That
        // neither dispatcher failed is.
        hosts.SelectMany(h => h.Logs.Lines.Where(l => l.Category.Contains("Cdc", StringComparison.Ordinal) && l.Level >= LogLevel.Error)
            .Select(l => $"{h.Name}: {l.Message}")).Should().BeEmpty("neither dispatcher failed a pass");
    }

    /// <summary>The read surfaces against oracles computed in C# and by direct SQL.</summary>
    private static async Task AssertReadsAsync(ExchangeDatabase db, ExchangeOracle oracle, ExchangeHost a, ExchangeHost b)
    {
        var ceiling = ExchangeOracle.Ceiling;
        (await a.DataAsync("{ _maxQueryRows }")).GetProperty("_maxQueryRows").GetInt32().Should().Be(ceiling);
        var orders = oracle.Orders.Values.ToList();
        var fills = oracle.Fills.Values.ToList();

        // Grouped aggregate: orders by account and instrument.
        var groups = (await a.DataAsync(
                $"{{ ordersAggregate(groupBy: [account_id, instrument_id], limit: {ceiling}) {{ account_id instrument_id _count _sum {{ quantity price }} }} }}"))
            .GetProperty("ordersAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("account_id").GetInt32()}|{g.GetProperty("instrument_id").GetInt32()}|{g.GetProperty("_count").GetInt32()}|" +
                         $"{Num(g.GetProperty("_sum").GetProperty("quantity"))}|{Num(g.GetProperty("_sum").GetProperty("price"))}")
            .ToList();
        var expectedGroups = orders.GroupBy(o => (o.AccountId, o.InstrumentId)).OrderBy(g => g.Key.AccountId).ThenBy(g => g.Key.InstrumentId)
            .Select(g => $"{g.Key.AccountId}|{g.Key.InstrumentId}|{g.Count()}|{g.Sum(o => o.Quantity)}|{ExchangeOracle.Dec(g.Sum(o => o.Price))}")
            .ToList();
        expectedGroups.Count.Should().BeLessThan(ceiling, "control: the groups fit one window");
        groups.Should().Equal(expectedGroups, "ordersAggregate by account and instrument");

        // Pivot: fill quantity by instrument and day.
        var pivot = (await a.DataAsync(
            "{ fillsPivot(rowKeys: [instrument_id], pivotColumn: trade_day, valueColumn: quantity, aggregate: sum) }")).GetProperty("fillsPivot");
        pivot.GetProperty("truncated").GetBoolean().Should().BeFalse();
        var cells = new List<string>();
        foreach (var row in pivot.GetProperty("rows").EnumerateArray())
            foreach (var cell in row.GetProperty("cells").EnumerateObject())
                if (cell.Value.ValueKind != JsonValueKind.Null && Num(cell.Value) != "0")
                    cells.Add($"{row.GetProperty("instrument_id").GetInt32()}|{ExchangeDatabase.Normalize(cell.Name)}|{Num(cell.Value)}");
        cells.Sort(StringComparer.Ordinal);
        var expectedCells = fills.GroupBy(f => (f.InstrumentId, f.Day))
            .Select(g => $"{g.Key.InstrumentId}|{ExchangeOracle.Day(g.Key.Day)}|{g.Sum(f => f.Quantity)}").Order(StringComparer.Ordinal).ToList();
        cells.Should().Equal(expectedCells, "fillsPivot instrument x day");

        // Multi-hop _agg: account -> orders -> fills -> instrument price, against oracle SQL.
        var agg = (await b.DataAsync(
                "{ accounts(sort: [id_asc]) { data { id spend: _agg(value: { orders: { fills: { instruments: { column: price } } } }, operation: Sum) " +
                "n: _agg(value: { orders: { fills: { column: id } } }, operation: Count) } } }"))
            .GetProperty("accounts").GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("id").GetInt32()}|{Num(r.GetProperty("spend"))}|{Num(r.GetProperty("n"))}").ToList();
        var aggSql = (await db.RowsAsync(
                """
                SELECT a.id,
                       (SELECT SUM(i.price) FROM orders o JOIN fills f ON f.order_id = o.id JOIN instruments i ON i.id = f.instrument_id WHERE o.account_id = a.id),
                       (SELECT COUNT(f.id) FROM orders o JOIN fills f ON f.order_id = o.id WHERE o.account_id = a.id)
                FROM accounts a ORDER BY a.id
                """))
            // A row with no related rows: Sum is null, Count is 0.
            .Select(r => $"{r[0]}|{r[1] ?? "<null>"}|{r[2] ?? "<null>"}").ToList();
        agg.Should().Equal(aggSql, "multi-hop _agg against SQL");
        aggSql.Should().Contain(s => !s.Contains("<null>") && !s.EndsWith("|0", StringComparison.Ordinal), "control: some account has fills");
        aggSql.Should().Contain(s => s.EndsWith("|<null>|0", StringComparison.Ordinal), "control: some account has no fills");

        // Link sort: orders by instrument symbol (descending) then id, paged over the ceiling.
        var symbols = ExchangeOracle.Instruments.ToDictionary(i => i.Id, i => i.Symbol);
        var expectedOrder = orders.OrderByDescending(o => symbols[o.InstrumentId], StringComparer.Ordinal).ThenBy(o => o.Id).Select(o => o.Id).ToList();
        expectedOrder.Count.Should().BeGreaterThan(ceiling * 2, "control: the orders span several windows");
        var paged = new List<int>();
        for (var offset = 0; ; offset += ceiling)
        {
            var page = (await a.DataAsync(
                    $"{{ orders(sort: [instruments__symbol_desc, id_asc], limit: {ceiling}, offset: {offset}) {{ total data {{ id }} }} }}"))
                .GetProperty("orders");
            page.GetProperty("total").GetInt32().Should().Be(orders.Count);
            var ids = page.GetProperty("data").EnumerateArray().Select(o => o.GetProperty("id").GetInt32()).ToList();
            paged.AddRange(ids);
            if (ids.Count < ceiling)
                break;
        }
        paged.Should().Equal(expectedOrder, "link-sorted pages, concatenated");

        // The row ceiling: limit -1 and a limit above it both clamp; total still counts every row.
        foreach (var limit in new[] { -1, ceiling * 10 })
        {
            var clamped = (await b.DataAsync($"{{ orders(limit: {limit}) {{ total data {{ id }} }} }}")).GetProperty("orders");
            clamped.GetProperty("total").GetInt32().Should().Be(orders.Count);
            clamped.GetProperty("data").EnumerateArray().Select(o => o.GetProperty("id").GetInt32())
                .Should().Equal(orders.Select(o => o.Id).Order().Take(ceiling), $"limit {limit} clamps to the ceiling");
        }
        var idGroups = (await b.DataAsync("{ fillsAggregate(groupBy: [id], limit: -1) { id _count } }")).GetProperty("fillsAggregate");
        idGroups.EnumerateArray().Select(g => g.GetProperty("id").GetInt32()).Should().Equal(fills.Select(f => f.Id).Order().Take(ceiling));

        // The pivot's truncation sentinel: exactly ceiling - 1 rows fit; one more truncates.
        var firstIds = fills.Select(f => f.Id).Order().ToList();
        var fit = (await a.DataAsync(
                $"{{ fillsPivot(rowKeys: [id], pivotColumn: trade_day, valueColumn: quantity, aggregate: sum, filter: {{ id: {{ _lte: {firstIds[ceiling - 2]} }} }}) }}"))
            .GetProperty("fillsPivot");
        fit.GetProperty("truncated").GetBoolean().Should().BeFalse();
        fit.GetProperty("rows").GetArrayLength().Should().Be(ceiling - 1);
        var over = (await a.DataAsync(
                $"{{ fillsPivot(rowKeys: [id], pivotColumn: trade_day, valueColumn: quantity, aggregate: sum, filter: {{ id: {{ _lte: {firstIds[ceiling - 1]} }} }}) }}"))
            .GetProperty("fillsPivot");
        over.GetProperty("truncated").GetBoolean().Should().BeTrue();
        over.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).Should().Equal(firstIds.Take(ceiling - 1));

        // Front doors agree: OData's count and GraphQL's total of fills, and each host's answer.
        var (status, body) = await b.ODataAsync("/odata/fills?$count=true&$top=1");
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("@odata.count").GetInt32().Should().Be(fills.Count);
        foreach (var host in new[] { a, b })
            (await host.DataAsync("{ fills { total } }")).GetProperty("fills").GetProperty("total").GetInt32().Should().Be(fills.Count);
    }

    private static string Num(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => ExchangeDatabase.Normalize(value.GetString()!),
        JsonValueKind.Number => ExchangeDatabase.Normalize(value.GetDecimal()),
        JsonValueKind.Null => "<null>",
        _ => value.GetRawText(),
    };
}
