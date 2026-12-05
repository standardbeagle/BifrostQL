using System.Globalization;
using System.Text.Json;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// The IEEE specials an engine stores in a float column (PostgreSQL: ±Infinity and NaN; SQLite:
/// ±Infinity), seeded in SQL into their own <c>nonfinite</c> table so they cannot hide the rest
/// of the museum. JSON has no number for them, so each JSON door must still answer:
/// <list type="bullet">
/// <item>GraphQL nulls the cell with a field error, as the spec requires for a non-finite Float, and
/// keeps every other cell.</item>
/// <item>OData uses its JSON spellings (INF, -INF, NaN).</item>
/// <item>MCP, RESP and the binary WebSocket return the rows, finite values exact.</item>
/// </list>
/// Engines that store no specials (SQL Server, MySQL refuse them) skip.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    private static readonly IReadOnlyList<(string Name, Kind Kind)> NonFiniteColumns = [("v", Kind.Double), ("label", Kind.Text)];

    [SkippableFact]
    public async Task NonFiniteFloats_ReadThroughEveryJsonDoor()
    {
        SkipUnlessReady();
        Skip.If(Engine.NonFiniteRows.Count == 0, $"{Engine.Name} stores no IEEE specials");
        SkipIfBroken("nonfinite");
        var rows = Engine.NonFiniteRows;
        var problems = new List<string>();

        // GraphQL: a field error on each non-finite v, every other cell intact.
        var reply = await Fixture.GraphQl.PostAsync("{ nonfinite(sort: [id_asc]) { data { id v label } } }");
        var data = reply.GetProperty("data").GetProperty("nonfinite").GetProperty("data").EnumerateArray().ToList();
        var errorPaths = reply.TryGetProperty("errors", out var errors)
            ? errors.EnumerateArray().Select(e => string.Join("/", e.GetProperty("path").EnumerateArray().Select(p => p.ToString()))).ToHashSet()
            : [];
        data.Select(r => r.GetProperty("label").GetString()).Should().Equal(rows.Select(r => r.Label), "GraphQL keeps every row's other cells");
        for (var i = 0; i < rows.Count; i++)
        {
            var v = data[i].GetProperty("v");
            if (rows[i].V is { } d && double.IsFinite(d))
            {
                if (v.ValueKind != JsonValueKind.Number || v.GetDouble() != d) problems.Add($"graphql row {rows[i].Id} v: {v}");
            }
            else if (v.ValueKind != JsonValueKind.Null || !errorPaths.Contains($"nonfinite/data/{i}/v"))
                problems.Add($"graphql row {rows[i].Id} v: {v}, no field error at nonfinite/data/{i}/v");
        }

        // The other JSON doors: exact values, the specials in their own spelling.
        var oracle = new Reading("oracle");
        foreach (var row in rows)
        {
            var key = row.Id.ToString(CultureInfo.InvariantCulture);
            oracle[(key, "v")] = row.V is { } v ? Canon.Dbl(v) : null;
            oracle[(key, "label")] = row.Label;
        }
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
}
