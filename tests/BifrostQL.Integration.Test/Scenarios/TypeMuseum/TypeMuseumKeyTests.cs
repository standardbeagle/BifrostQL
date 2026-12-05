using System.Globalization;
using System.Text.Json;
using BifrostQL.Server.Grpc;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// Every key type as a primary key (and the composite keys uuid + timestamp and decimal + string):
/// each row is addressed by its key through GraphQL (<c>_eq</c> on every part), RESP (GET by the
/// canonical key, MGET, SCAN then GET what SCAN emitted), gRPC Get (key 0 and "" included) and
/// OData <c>$filter</c>, and each must find exactly that row's label.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private IReadOnlyList<(string Name, Kind Kind)> KeyColumns(KeyTable table) =>
        table.Parts.Select(p => (p.Column, p.Kind)).Append(("label", Kind.Text)).ToList();

    private static string[] KeyNames(KeyTable table) => table.Parts.Select(p => p.Column).ToArray();

    private static string ExpectedRowKey(KeyTable table, int index) =>
        FrontDoors.RowKey(table.Parts.Select((p, n) => Canon.FromClr(table.Keys[index][n], p.Kind)));

    public static string GraphQlLiteral(object? value, Kind kind)
    {
        MuseumValues.TryToGraphQl(value, kind, out var wire);
        return wire switch
        {
            null => "null",
            string s => JsonSerializer.Serialize(s),
            bool b => b ? "true" : "false",
            JsonElement e => e.GetRawText(),
            IFormattable f => f.ToString(null, Inv),
            _ => wire.ToString()!,
        };
    }

    /// <summary>An OData v4 literal for a key or filter value.</summary>
    public static string ODataLiteral(object? value) => value switch
    {
        null => "null",
        string s => "'" + s.Replace("'", "''") + "'",
        bool b => b ? "true" : "false",
        // BifrostQL's OData subset takes every non-numeric literal as a quoted string
        // (no bare guid/date/binary literals); the column's EDM type decides how it is read.
        Guid g => "'" + g.ToString("D") + "'",
        DateTime dt => "'" + dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", Inv) + "'",
        DateTimeOffset dto => "'" + dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", Inv) + "'",
        DateOnly d => "'" + d.ToString("yyyy-MM-dd", Inv) + "'",
        TimeSpan t => "'" + t.ToString(@"hh\:mm\:ss\.FFFFFFF", Inv).TrimEnd('.') + "'",
        byte[] b => "'" + Convert.ToBase64String(b) + "'",
        double d => d.ToString("R", Inv),
        float f => f.ToString("R", Inv),
        IFormattable f => f.ToString(null, Inv),
        _ => value.ToString()!,
    };

    /// <summary>A gRPC request value for <paramref name="field"/>: a Timestamp takes a UTC DateTime, a string field the canonical text.</summary>
    internal static object? GrpcValue(object? value, GrpcField field) => (field.Scalar, value) switch
    {
        (_, null) => null,
        (GrpcScalarKind.Timestamp, DateTime dt) => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
        (GrpcScalarKind.Timestamp, DateTimeOffset dto) => dto.UtcDateTime,
        (GrpcScalarKind.Timestamp, DateOnly d) => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        (GrpcScalarKind.String, DateTime dt) => dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", Inv),
        (GrpcScalarKind.String, DateTimeOffset dto) => dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", Inv),
        (GrpcScalarKind.String, DateOnly d) => d.ToString("yyyy-MM-dd", Inv),
        (GrpcScalarKind.String, Guid g) => g.ToString("D"),
        (GrpcScalarKind.String, byte[] b) => Convert.ToBase64String(b),
        (GrpcScalarKind.String, IFormattable f) => f.ToString(null, Inv),
        _ => value,
    };

    private async Task<Reading> KeyOracleAsync(KeyTable table) =>
        await Doors.OracleAsync(Fixture, table.Name, KeyColumns(table), KeyNames(table));

    [SkippableFact]
    public async Task EveryKeyType_ReadsBackThroughGraphQl_AndEachKeyFindsItsRow()
    {
        SkipUnlessReady();
        var problems = new List<string>();
        foreach (var table in Engine.KeyTables)
        {
            var oracle = await KeyOracleAsync(table);
            if (!KnownBad("graphql-table").Contains((table.Name, "*")))
                problems.AddRange(FrontDoors.Diff(oracle, await Doors.GraphQlAsync(table.Name, KeyColumns(table), KeyNames(table)), KnownBad("graphql")));
            for (var i = 0; i < table.Keys.Length; i++)
            {
                var filter = string.Join(", ", table.Parts.Select((p, n) => $"{p.Column}: {{ _eq: {GraphQlLiteral(table.Keys[i][n], p.Kind)} }}"));
                var reply = await Fixture.GraphQl.PostAsync($"{{ {table.Name}(filter: {{ {filter} }}) {{ data {{ label }} }} }}");
                var labels = MuseumFixture<TEngine>.HasErrors(reply, out var error)
                    ? [$"!error {error}"]
                    : reply.GetProperty("data").GetProperty(table.Name).GetProperty("data").EnumerateArray().Select(r => r.GetProperty("label").GetString()).ToList();
                if (KnownBad("graphql-key").Contains((table.Name, i.ToString(Inv)))) continue;
                if (labels.Count != 1 || labels[0] != $"{table.Name}#{i}")
                    problems.Add($"graphql {table.Name} key #{i} ({ExpectedRowKey(table, i)}): found [{string.Join(", ", labels)}]");
            }
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    [SkippableFact]
    public async Task EveryKeyType_ResolvesThroughRespGetMgetAndScan()
    {
        SkipUnlessReady();
        await using var resp = await MuseumResp.ConnectAsync(Fixture.Host.RespPort);
        var problems = new List<string>();
        foreach (var table in Engine.KeyTables)
        {
            if (KnownBad("resp-table").Contains((table.Name, "*"))) continue;
            var oracle = await KeyOracleAsync(table);
            var keys = Enumerable.Range(0, table.Keys.Length)
                .Select(i => FrontDoors.RespKey(table.Name, table.Parts.Select((p, n) => (table.Keys[i][n], p.Kind)))).ToList();

            var get = new Reading("resp-get");
            for (var i = 0; i < keys.Count; i++)
            {
                if (KnownBad("resp-key").Contains((table.Name, i.ToString(Inv)))) { AddOracleRow(get, oracle, ExpectedRowKey(table, i)); continue; }
                try { FrontDoors.AddRespJson(get, await resp.GetAsync(keys[i]), KeyColumns(table), KeyNames(table), ExpectedRowKey(table, i)); }
                catch (InvalidOperationException ex) { problems.Add($"resp GET {keys[i]}: {ex.Message}"); AddOracleRow(get, oracle, ExpectedRowKey(table, i)); }
            }
            problems.AddRange(FrontDoors.Diff(oracle, get, KnownBad("resp-get")));

            var addressable = keys.Where((_, i) => !KnownBad("resp-key").Contains((table.Name, i.ToString(Inv)))).ToList();
            try
            {
                var mget = await resp.MGetAsync(addressable);
                problems.AddRange(addressable.Where((_, i) => mget[i] is null).Select(k => $"resp MGET {k}: nil"));
            }
            catch (InvalidOperationException ex) { problems.Add($"resp MGET {table.Name}: {ex.Message}"); }

            try
            {
                var scanned = await resp.ScanAllAsync(table.Name, 2);
                var scan = new Reading("resp-scan");
                foreach (var key in scanned)
                {
                    try { FrontDoors.AddRespJson(scan, await resp.GetAsync(key), KeyColumns(table), KeyNames(table), "?" + key); }
                    catch (InvalidOperationException ex) { problems.Add($"resp GET of SCAN key {key}: {ex.Message}"); }
                }
                if (scanned.Count != table.Keys.Length)
                    problems.Add($"resp SCAN {table.Name}: {scanned.Count} keys for {table.Keys.Length} rows: [{string.Join(", ", scanned)}]");
                problems.AddRange(FrontDoors.Diff(oracle, scan, KnownBad("resp-scan")));
            }
            catch (InvalidOperationException ex) { problems.Add($"resp SCAN {table.Name}: {ex.Message}"); }
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    private static void AddOracleRow(Reading reading, Reading oracle, string rowKey)
    {
        foreach (var ((row, column), value) in oracle.Where(o => o.Key.Row == rowKey))
            reading[(row, column)] = value;
    }

    [SkippableFact]
    public async Task EveryKeyType_ResolvesThroughGrpcGet_IncludingZeroAndEmpty()
    {
        SkipUnlessReady();
        SkipIfBroken("grpc");
        using var grpc = await MuseumGrpc.ConnectAsync(Fixture.Host);
        var problems = new List<string>();
        foreach (var table in Engine.KeyTables)
        {
            var oracle = await KeyOracleAsync(table);
            var request = grpc.Contract.Messages.Single(m => m.Name == $"Get{table.Name}Request");
            var rowMessage = grpc.Row(table.Name);
            var listed = await grpc.Client.ListAsync(table.Name, pageSize: 1000);
            if (!KnownBad("grpc-table").Contains((table.Name, "*")))
                problems.AddRange(FrontDoors.Diff(oracle, FrontDoors.FromGrpcRows("grpc-list", rowMessage, listed, KeyColumns(table), KeyNames(table)), KnownBad("grpc")));

            for (var i = 0; i < table.Keys.Length; i++)
            {
                if (KnownBad("grpc-key").Contains((table.Name, i.ToString(Inv)))) continue;
                var key = table.Parts.Select((p, n) => (p.Column, GrpcValue(table.Keys[i][n], request.Fields.Single(f => f.Name == p.Column))))
                    .ToDictionary(x => x.Column, x => x.Item2);
                try
                {
                    var row = await grpc.Client.GetAsync(table.Name, key);
                    var label = row is not null && row.TryGetValue("label", out var l) ? l as string : null;
                    if (label != $"{table.Name}#{i}")
                        problems.Add($"grpc Get {table.Name} key #{i} ({ExpectedRowKey(table, i)}): {(row is null ? "NOT_FOUND" : $"label {label}")}");
                }
                catch (global::Grpc.Core.RpcException ex)
                {
                    problems.Add($"grpc Get {table.Name} key #{i} ({ExpectedRowKey(table, i)}): {ex.StatusCode} {ex.Status.Detail}");
                }
            }
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    [SkippableFact]
    public async Task EveryKeyType_ResolvesThroughODataFilter()
    {
        SkipUnlessReady();
        var problems = new List<string>();
        foreach (var table in Engine.KeyTables)
        {
            var oracle = await KeyOracleAsync(table);
            if (!KnownBad("odata-table").Contains((table.Name, "*")))
                problems.AddRange(FrontDoors.Diff(oracle, await Doors.ODataAsync(table.Name, KeyColumns(table), KeyNames(table)), KnownBad("odata")));
            for (var i = 0; i < table.Keys.Length; i++)
            {
                if (KnownBad("odata-key").Contains((table.Name, i.ToString(Inv)))) continue;
                var filter = string.Join(" and ", table.Parts.Select((p, n) => $"{p.Column} eq {ODataLiteral(table.Keys[i][n])}"));
                var (status, body) = await Fixture.GraphQl.GetRawAsync($"/odata/{table.Name}?$filter={Uri.EscapeDataString(filter)}");
                if (status != 200)
                {
                    problems.Add($"odata {table.Name} key #{i} `{filter}`: {status} {MuseumGraphQl.Shorten(body)}");
                    continue;
                }
                using var doc = JsonDocument.Parse(body);
                var labels = doc.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("label").GetString()).ToList();
                if (labels.Count != 1 || labels[0] != $"{table.Name}#{i}")
                    problems.Add($"odata {table.Name} key #{i} `{filter}`: found [{string.Join(", ", labels)}]");
            }
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }
}
