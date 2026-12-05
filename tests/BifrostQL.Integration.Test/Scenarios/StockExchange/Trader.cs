using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

/// <summary>The ways a deliberately poisoned batch fails mid-way.</summary>
internal enum PoisonKind
{
    QuantityCheck,
    PriceCheck,
    SideEnum,
    MissingOrder,
    Overdraft,
}

/// <summary>What one poisoned batch sent and how the server answered it.</summary>
internal sealed record PoisonOutcome(int Trader, int Round, PoisonKind Kind, int Size, int PoisonIndex, string Table,
    string? Code, int? ActionIndex, string? Constraint, string? Message, bool HadData, string Raw);

/// <summary>
/// One trader: a seeded generator of order, fill, ledger and position batches over its own client
/// and house accounts. A batch's effect enters the oracle only when the server committed it.
/// Every trading round also sends one poisoned batch that must fail whole.
/// </summary>
internal sealed class Trader
{
    private const int DepositAmount = 2_000_000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly int _t;
    private readonly ExchangeHost _host;
    private readonly ExchangeOracle _oracle;
    private readonly Random _rng;
    private readonly int _client;
    private readonly int _house;

    private decimal _cash;
    private readonly Dictionary<int, int> _positions = new();
    private readonly List<int> _openOrders = new();
    private readonly List<int> _filledOrders = new();
    private int _nextOrder;
    private int _nextFill;
    private int _nextLedger;
    private int _nextPoison;

    public Trader(int t, int seed, ExchangeHost host, ExchangeOracle oracle)
    {
        _t = t;
        _host = host;
        _oracle = oracle;
        _rng = new Random(seed * 7919 + t);
        _client = ExchangeOracle.ClientAccount(t);
        _house = ExchangeOracle.HouseAccount(t);
        _nextOrder = t * 1_000_000 + 1;
        _nextFill = t * 1_000_000 + 1;
        _nextLedger = t * 1_000_000 + 1;
        _nextPoison = t * 1_000_000 + 500_000;
    }

    public List<PoisonOutcome> Poisons { get; } = new();

    /// <summary>The number of good batches that took the set-based size (at least 50 actions).</summary>
    public int BulkSizedBatches { get; private set; }

    /// <summary>Completed when this trader's order batch for the current round has committed.</summary>
    public TaskCompletionSource OrdersCommitted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task DepositAsync()
    {
        var entries = new List<LedgerRow>
        {
            new(_nextLedger++, 0, _house, "D", DepositAmount),
            new(_nextLedger++, 0, _client, "C", DepositAmount),
        };
        await RunGoodAsync("ledger_entries", entries.Select(LedgerInsert).ToList());
        foreach (var e in entries)
            _oracle.Ledger[e.Id] = e;
        _cash = DepositAmount;
    }

    /// <summary>Resets <see cref="OrdersCommitted"/> before the round's tasks start.</summary>
    public void BeginRound() => OrdersCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RoundAsync(int round, bool tagged)
    {
        var day = ExchangeOracle.FirstDay.AddDays(round);
        var tag = tagged ? $"t{_t}r{round}" : null;

        // 1. Orders: inserts, then cancels, then deletes of earlier open orders. Even rounds send
        // more than bulk-batch-threshold actions, so the set-based path runs.
        var inserts = new List<OrderRow>();
        var fills = new List<FillRow>();
        var cash = _cash;
        var positions = new Dictionary<int, int>(_positions);
        var count = round % 2 == 0 ? 54 : 10;
        for (var i = 0; i < count; i++)
        {
            var instrument = ExchangeOracle.Instruments[_rng.Next(ExchangeOracle.Instruments.Length)];
            var price = instrument.Price + 0.25m * _rng.Next(-8, 9);
            var held = positions.GetValueOrDefault(instrument.Id);
            var sell = held >= 1 && _rng.NextDouble() < 0.4;
            var quantity = sell ? _rng.Next(1, Math.Min(held, 40) + 1) : _rng.Next(1, 41);
            var filled = _rng.NextDouble() < 0.55;
            if (filled && !sell && quantity * price > cash)
                filled = false;
            var order = new OrderRow(_nextOrder++, _client, instrument.Id, sell ? "sell" : "buy", quantity, price,
                filled ? "filled" : "open", day, tag);
            inserts.Add(order);
            if (!filled)
                continue;
            cash += sell ? quantity * price : -quantity * price;
            positions[instrument.Id] = held + (sell ? -quantity : quantity);
            if (quantity >= 2 && _rng.NextDouble() < 0.3)
            {
                var first = _rng.Next(1, quantity);
                fills.Add(new FillRow(_nextFill++, order.Id, instrument.Id, first, price, day));
                fills.Add(new FillRow(_nextFill++, order.Id, instrument.Id, quantity - first, price, day));
            }
            else
            {
                fills.Add(new FillRow(_nextFill++, order.Id, instrument.Id, quantity, price, day));
            }
        }
        var cancels = _openOrders.Take(3).ToList();
        var deletes = _openOrders.Skip(3).Take(2).ToList();

        var actions = inserts.Select(OrderInsert).ToList();
        actions.AddRange(cancels.Select(id => $"{{ update: {{ id: {id}, status: \"cancelled\" }} }}"));
        actions.AddRange(deletes.Select(id => $"{{ delete: {{ id: {id} }} }}"));
        if (actions.Count >= 50)
            BulkSizedBatches++;
        await RunGoodAsync("orders", actions);
        foreach (var o in inserts)
            _oracle.Orders[o.Id] = o;
        foreach (var id in cancels)
            _oracle.Orders[id] = _oracle.Orders[id] with { Status = "cancelled" };
        foreach (var id in deletes)
            _oracle.Orders.TryRemove(id, out _);
        _openOrders.RemoveAll(id => cancels.Contains(id) || deletes.Contains(id));
        _openOrders.AddRange(inserts.Where(o => o.Status == "open").Select(o => o.Id));
        _filledOrders.AddRange(inserts.Where(o => o.Status == "filled").Select(o => o.Id));
        OrdersCommitted.TrySetResult();

        // 2. Fills (each one a CDC event).
        if (fills.Count > 0)
        {
            await RunGoodAsync("fills", fills.Select(FillInsert).ToList());
            foreach (var f in fills)
                _oracle.Fills[f.Id] = f;
        }

        // 3. The ledger: two balancing entries per fill; the trigger moves accounts.cash.
        var ledger = new List<LedgerRow>();
        foreach (var f in fills)
        {
            var amount = f.Quantity * f.Price;
            var buy = _oracle.Orders[f.OrderId].Side == "buy";
            ledger.Add(new LedgerRow(_nextLedger++, f.Id, buy ? _client : _house, "D", amount));
            ledger.Add(new LedgerRow(_nextLedger++, f.Id, buy ? _house : _client, "C", amount));
        }
        if (ledger.Count > 0)
        {
            if (ledger.Count >= 50)
                BulkSizedBatches++;
            await RunGoodAsync("ledger_entries", ledger.Select(LedgerInsert).ToList());
            foreach (var l in ledger)
                _oracle.Ledger[l.Id] = l;
        }
        _cash = cash;

        // 4. Positions (composite key; each write a CDC event).
        var positionActions = new List<string>();
        var writes = new List<(int Instrument, int Quantity)>();
        foreach (var (instrument, quantity) in positions.OrderBy(p => p.Key))
        {
            var exists = _positions.TryGetValue(instrument, out var before);
            if (exists && before == quantity)
                continue;
            positionActions.Add(exists
                ? $"{{ update: {{ account_id: {_client}, instrument_id: {instrument}, quantity: {quantity} }} }}"
                : $"{{ insert: {{ account_id: {_client}, instrument_id: {instrument}, quantity: {quantity} }} }}");
            writes.Add((instrument, quantity));
        }
        if (positionActions.Count > 0)
        {
            await RunGoodAsync("positions", positionActions);
            foreach (var (instrument, quantity) in writes)
            {
                _oracle.Positions[(_client, instrument)] = quantity;
                _oracle.PositionWrites.GetOrAdd((_client, instrument), _ => new List<int>()).Add(quantity);
                _positions[instrument] = quantity;
            }
        }

        // 5. One poisoned batch.
        await PoisonAsync(round, day, tag);
    }

    private async Task PoisonAsync(int round, DateOnly day, string? tag)
    {
        var kind = (PoisonKind)((_t + round) % 5);
        var big = (_t + round) % 2 == 0;
        string table;
        var actions = new List<string>();
        int index;
        switch (kind)
        {
            case PoisonKind.QuantityCheck or PoisonKind.PriceCheck or PoisonKind.SideEnum:
            {
                table = "orders";
                var size = big ? 55 : 6;
                index = _rng.Next(size);
                // Two cancels of still-open orders lead, so the batch mixes verbs; a leak shows
                // as a cancelled order the oracle has open.
                var cancels = _openOrders.Take(2).ToList();
                for (var i = 0; i < size; i++)
                {
                    var poisoned = i == index;
                    var quantity = poisoned && kind == PoisonKind.QuantityCheck ? 0 : 3;
                    var price = poisoned && kind == PoisonKind.PriceCheck ? -0.5m : 50.25m;
                    var side = poisoned && kind == PoisonKind.SideEnum ? "hold" : "buy";
                    if (i < cancels.Count)
                    {
                        var extra = !poisoned ? "" : kind switch
                        {
                            PoisonKind.QuantityCheck => ", quantity: 0",
                            PoisonKind.PriceCheck => ", price: -0.5",
                            _ => ", side: \"hold\"",
                        };
                        actions.Add($"{{ update: {{ id: {cancels[i]}, status: \"cancelled\"{extra} }} }}");
                    }
                    else
                    {
                        actions.Add(OrderInsert(new OrderRow(_nextPoison++, _client, 1, side, quantity, price, "open", day, tag)));
                    }
                }
                break;
            }
            case PoisonKind.MissingOrder:
            {
                table = "fills";
                var size = big ? 52 : 5;
                index = _rng.Next(size);
                for (var i = 0; i < size; i++)
                {
                    var orderId = i == index ? 99_999_999
                        : _filledOrders.Count == 0 ? ExchangeOracle.ArchiveFirstOrder : _filledOrders[_rng.Next(_filledOrders.Count)];
                    var instrument = i == index ? 1 : _oracle.Orders[orderId].InstrumentId;
                    actions.Add(FillInsert(new FillRow(_nextPoison++, orderId, instrument, 1, 10m, day)));
                }
                break;
            }
            default:
            {
                table = "ledger_entries";
                var size = big ? 51 : 5;
                index = _rng.Next(size);
                var rows = new List<LedgerRow>();
                var credits = 0m;
                for (var i = 0; i < size - 1; i += 2)
                {
                    var amount = 0.25m * _rng.Next(1, 400);
                    credits += amount;
                    rows.Add(new LedgerRow(_nextPoison++, -1, _house, "D", amount));
                    rows.Add(new LedgerRow(_nextPoison++, -1, _client, "C", amount));
                }
                rows = rows.Take(size - 1).ToList();
                rows.Insert(index, new LedgerRow(_nextPoison++, -1, _client, "D", _cash + credits + 1000m));
                actions.AddRange(rows.Select(LedgerInsert));
                break;
            }
        }

        var reply = await _host.GraphQlAsync($"mutation {{ {table}_batch(actions: [{string.Join(", ", actions)}]) }}");
        var root = reply.RootElement;
        string? code = null, constraint = null, message = null;
        int? actionIndex = null;
        if (root.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            var error = errors[0];
            message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
            if (error.TryGetProperty("extensions", out var ext))
            {
                code = ext.TryGetProperty("code", out var c) ? c.GetString() : null;
                constraint = ext.TryGetProperty("constraint", out var k) ? k.GetString() : null;
                actionIndex = ext.TryGetProperty("actionIndex", out var a) ? a.GetInt32() : null;
            }
        }
        var hadData = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty($"{table}_batch", out var value) && value.ValueKind != JsonValueKind.Null;
        Poisons.Add(new PoisonOutcome(_t, round, kind, actions.Count, index, table, code, actionIndex, constraint, message,
            hadData, root.GetRawText()));
    }

    private async Task RunGoodAsync(string table, IReadOnlyList<string> actions)
    {
        var mutation = $"mutation {{ {table}_batch(actions: [{string.Join(", ", actions)}]) }}";
        var reply = await _host.GraphQlAsync(mutation);
        if (reply.RootElement.TryGetProperty("errors", out var errors))
            throw new Xunit.Sdk.XunitException(
                $"trader {_t} on {_host.Name}: a valid {table}_batch of {actions.Count} actions failed: {errors.GetRawText()}\nlog: {string.Join("\n", _host.Logs.Lines.Where(l => l.Message.Contains(" | ", StringComparison.Ordinal)).TakeLast(5).Select(l => l.Message))}");
        var affected = reply.RootElement.GetProperty("data").GetProperty($"{table}_batch").GetInt32();
        if (affected != actions.Count)
            throw new Xunit.Sdk.XunitException(
                $"trader {_t}: {table}_batch of {actions.Count} single-row actions reported {affected} rows affected");
    }

    private static string Str(string? value) => value is null ? "null" : JsonSerializer.Serialize(value);

    private static string OrderInsert(OrderRow o)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"{{ insert: {{ id: {o.Id}, account_id: {o.AccountId}, instrument_id: {o.InstrumentId}, side: {Str(o.Side)}, quantity: {o.Quantity}, price: {ExchangeOracle.Dec(o.Price)}, status: {Str(o.Status)}, trade_day: \"{ExchangeOracle.Day(o.Day)}\"");
        if (o.Tag is not null)
            sb.Append(", client_tag: ").Append(Str(o.Tag));
        sb.Append(" } }");
        return sb.ToString();
    }

    private static string FillInsert(FillRow f) =>
        string.Create(Inv, $"{{ insert: {{ id: {f.Id}, order_id: {f.OrderId}, instrument_id: {f.InstrumentId}, quantity: {f.Quantity}, price: {ExchangeOracle.Dec(f.Price)}, trade_day: \"{ExchangeOracle.Day(f.Day)}\" }} }}");

    private static string LedgerInsert(LedgerRow l) =>
        string.Create(Inv, $"{{ insert: {{ id: {l.Id}, txn_id: {l.TxnId}, account_id: {l.AccountId}, side: {Str(l.Side)}, amount: {ExchangeOracle.Dec(l.Amount)} }} }}");
}
