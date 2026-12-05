using System.Collections.Concurrent;
using System.Globalization;

namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

internal sealed record OrderRow(int Id, int AccountId, int InstrumentId, string Side, int Quantity, decimal Price, string Status, DateOnly Day, string? Tag)
{
    public string[] Key() => new[] { Id.ToString(CultureInfo.InvariantCulture), AccountId.ToString(CultureInfo.InvariantCulture),
        InstrumentId.ToString(CultureInfo.InvariantCulture), Side, Quantity.ToString(CultureInfo.InvariantCulture),
        ExchangeOracle.Dec(Price), Status, ExchangeOracle.Day(Day), Tag ?? "<null>" };
}

internal sealed record FillRow(int Id, int OrderId, int InstrumentId, int Quantity, decimal Price, DateOnly Day)
{
    public string[] Key() => new[] { Id.ToString(CultureInfo.InvariantCulture), OrderId.ToString(CultureInfo.InvariantCulture),
        InstrumentId.ToString(CultureInfo.InvariantCulture), Quantity.ToString(CultureInfo.InvariantCulture),
        ExchangeOracle.Dec(Price), ExchangeOracle.Day(Day) };
}

internal sealed record LedgerRow(int Id, int TxnId, int AccountId, string Side, decimal Amount)
{
    public string[] Key() => new[] { Id.ToString(CultureInfo.InvariantCulture), TxnId.ToString(CultureInfo.InvariantCulture),
        AccountId.ToString(CultureInfo.InvariantCulture), Side, ExchangeOracle.Dec(Amount) };
}

internal sealed record Instrument(int Id, string Symbol, decimal Price);

/// <summary>
/// The expected state of the exchange, built in C# from what each trader's committed batches
/// wrote. Each trader owns its accounts and id ranges, so the stores are written concurrently
/// without sharing a key.
/// </summary>
internal sealed class ExchangeOracle
{
    /// <summary>The model's <c>max-query-rows</c>.</summary>
    public const int Ceiling = 150;

    public const int ArchiveAccount = 999;
    public const int ArchiveFirstOrder = 9_000_001;
    public const int ArchiveOrders = 20;

    public static readonly DateOnly FirstDay = new(2026, 3, 2);

    public static readonly Instrument[] Instruments =
    {
        new(1, "ACME", 100.25m), new(2, "BOLT", 42.5m), new(3, "CRUX", 310.75m),
        new(4, "DYNE", 12.25m), new(5, "EPIC", 77m), new(6, "FLUX", 205.5m),
    };

    public ConcurrentDictionary<int, OrderRow> Orders { get; } = new();
    public ConcurrentDictionary<int, FillRow> Fills { get; } = new();
    public ConcurrentDictionary<int, LedgerRow> Ledger { get; } = new();
    public ConcurrentDictionary<(int Account, int Instrument), int> Positions { get; } = new();

    /// <summary>Every quantity written to each position, in commit order (the CDC per-key oracle).</summary>
    public ConcurrentDictionary<(int Account, int Instrument), List<int>> PositionWrites { get; } = new();

    public static string Dec(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    public static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public long ExpectedEvents => Fills.Count + PositionWrites.Values.Sum(w => w.Count);

    public static IEnumerable<OrderRow> ArchivedOrders() =>
        Enumerable.Range(0, ArchiveOrders).Select(i => new OrderRow(ArchiveFirstOrder + i, ArchiveAccount,
            Instruments[i % Instruments.Length].Id, i % 3 == 0 ? "sell" : "buy", 5 + i, 10m + 0.25m * i, "cancelled",
            FirstDay.AddDays(-1), null));

    /// <summary>The fixed rows every test starts from: instruments, accounts, archived orders.</summary>
    public static IEnumerable<string> SeedSql(int traders)
    {
        foreach (var i in Instruments)
            yield return $"INSERT INTO instruments (id, symbol, price) VALUES ({i.Id}, '{i.Symbol}', {Dec(i.Price)})";
        yield return $"INSERT INTO accounts (id, name, kind, cash) VALUES ({ArchiveAccount}, 'archive', 'client', 0)";
        for (var t = 0; t < traders; t++)
        {
            yield return $"INSERT INTO accounts (id, name, kind, cash) VALUES ({ClientAccount(t)}, 'client-{t}', 'client', 0)";
            yield return $"INSERT INTO accounts (id, name, kind, cash) VALUES ({HouseAccount(t)}, 'house-{t}', 'house', 0)";
        }
        foreach (var o in ArchivedOrders())
            yield return $"INSERT INTO orders (id, account_id, instrument_id, side, quantity, price, status, trade_day) VALUES " +
                         $"({o.Id}, {o.AccountId}, {o.InstrumentId}, '{o.Side}', {o.Quantity}, {Dec(o.Price)}, '{o.Status}', '{Day(o.Day)}')";
    }

    public static int ClientAccount(int trader) => 1000 + trader;
    public static int HouseAccount(int trader) => 2000 + trader;

    public void SeedArchive()
    {
        foreach (var o in ArchivedOrders())
            Orders[o.Id] = o;
    }

    /// <summary>A client's cash: credits minus debits.</summary>
    public decimal Cash(int account) =>
        Ledger.Values.Where(l => l.AccountId == account).Sum(l => l.Side == "C" ? l.Amount : -l.Amount);
}
