using System.Globalization;
using System.Text.Json;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// The IEEE specials an engine stores in a float column (PostgreSQL: ±Infinity and NaN; SQLite:
/// ±Infinity), seeded in SQL into their own <c>nonfinite</c> table so they cannot hide the rest
/// of the museum. JSON has no number for them, so every JSON door (GraphQL, the binary WebSocket,
/// OData, MCP and RESP) spells them as the strings <c>"NaN"</c>, <c>"Infinity"</c> and
/// <c>"-Infinity"</c>, keeps every other cell exact, and a GraphQL write accepts the same strings.
/// Engines that store no specials (SQL Server, MySQL refuse them) skip.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    private static readonly IReadOnlyList<(string Name, Kind Kind)> NonFiniteColumns = [("id", Kind.Int), ("v", Kind.Double), ("label", Kind.Text)];

    [SkippableFact]
    public async Task NonFiniteFloats_ReadThroughEveryJsonDoor()
    {
        SkipUnlessReady();
        Skip.If(Engine.NonFiniteRows.Count == 0, $"{Engine.Name} stores no IEEE specials");
        SkipIfBroken("nonfinite");
        var rows = Engine.NonFiniteRows;
        var problems = new List<string>();

        // Every JSON door: exact values, the specials as their strings.
        var oracle = new Reading("oracle");
        foreach (var row in rows)
        {
            var key = row.Id.ToString(CultureInfo.InvariantCulture);
            oracle[(key, "id")] = key;
            oracle[(key, "v")] = row.V is { } v ? Canon.Dbl(v) : null;
            oracle[(key, "label")] = row.Label;
        }
        problems.AddRange(FrontDoors.Diff(oracle, await Doors.GraphQlAsync("nonfinite", NonFiniteColumns, IdKey)));
        problems.AddRange(SpelledAsStrings("graphql", await Fixture.GraphQl.PostAsync("{ nonfinite(sort: [id_asc]) { data { id v } } }"), rows));
        problems.AddRange(FrontDoors.Diff(oracle, await Doors.ODataAsync("nonfinite", NonFiniteColumns, IdKey)));
        problems.AddRange(FrontDoors.Diff(oracle, await Doors.WebSocketAsync("nonfinite", NonFiniteColumns, IdKey)));
        await using (var mcp = await MuseumMcp.ConnectAsync(Fixture.Host))
            problems.AddRange(FrontDoors.Diff(oracle, await Doors.McpAsync(mcp, "nonfinite", NonFiniteColumns, IdKey)));
        await using (var resp = await MuseumResp.ConnectAsync(Fixture.Host.RespPort))
        {
            var get = new Reading("resp-get");
            foreach (var row in rows)
            {
                var key = row.Id.ToString(CultureInfo.InvariantCulture);
                FrontDoors.AddRespJson(get, await resp.GetAsync($"nonfinite:{key}"), NonFiniteColumns, IdKey, key);
            }
            problems.AddRange(FrontDoors.Diff(oracle, get));
        }
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    /// <summary>The GraphQL wire form itself: each special is exactly its string, with no field error.</summary>
    private static IEnumerable<string> SpelledAsStrings(string door, JsonElement reply, IReadOnlyList<(int Id, double? V, string Label)> rows)
    {
        if (reply.TryGetProperty("errors", out var errors))
            yield return $"{door}: errors {errors}";
        var data = reply.GetProperty("data").GetProperty("nonfinite").GetProperty("data").EnumerateArray().ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].V is not { } d || double.IsFinite(d)) continue;
            var expected = double.IsNaN(d) ? "NaN" : d > 0 ? "Infinity" : "-Infinity";
            var v = data[i].GetProperty("v");
            if (v.ValueKind != JsonValueKind.String || v.GetString() != expected)
                yield return $"{door} row {rows[i].Id} v: {v.GetRawText()}, expected \"{expected}\"";
        }
    }

    [SkippableFact]
    public async Task NonFiniteFloats_WriteThroughGraphQlAsTheirStrings()
    {
        SkipUnlessReady();
        Skip.If(Engine.NonFiniteRows.Count == 0, $"{Engine.Name} stores no IEEE specials");
        SkipIfBroken("nonfinite");
        var specials = Engine.NonFiniteRows.Where(r => r.V is { } d && !double.IsFinite(d)).ToList();
        var problems = new List<string>();
        try
        {
            foreach (var row in specials)
            {
                MuseumValues.TryToGraphQl(row.V, Kind.Double, out var wire);
                var reply = await Fixture.GraphQl.PostAsync("mutation ($v: Insert_nonfinite!) { nonfinite(insert: $v) }",
                    new { v = new Dictionary<string, object?> { ["id"] = 100 + row.Id, ["v"] = wire, ["label"] = row.Label } });
                if (MuseumFixture<TEngine>.HasErrors(reply, out var message))
                    problems.Add($"insert {wire}: {message}");
            }
            var stored = await Fixture.QueryAsync($"SELECT {Engine.Q("id")}, {Engine.Q("v")} FROM {Engine.Q("nonfinite")} WHERE {Engine.Q("id")} >= 100 ORDER BY {Engine.Q("id")}");
            stored.Select(r => $"{Convert.ToInt32(r[0], CultureInfo.InvariantCulture) - 100}={Canon.FromClr(r[1], Kind.Double)}")
                .Should().Equal(specials.Select(r => $"{r.Id}={Canon.Dbl(r.V!.Value)}"), "each string stores the special it names; " + string.Join("; ", problems));
        }
        finally
        {
            await Fixture.ExecAsync($"DELETE FROM {Engine.Q("nonfinite")} WHERE {Engine.Q("id")} >= 100");
        }
    }
}
