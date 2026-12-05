using System.Globalization;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// The museum re-read by a second host whose every HTTP request and raw-wire connection runs
/// under de-DE (decimal comma, dd.MM.yyyy) or tr-TR (dotless/dotted i casing). Every door must still
/// answer exactly what the oracle sees, and a filter literal in the culture's own grammar
/// (<c>1,5</c>) must be refused rather than read as 1.5 or 15.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    [SkippableTheory]
    [InlineData("de-DE")]
    [InlineData("tr-TR")]
    public async Task UnderANonInvariantCulture_EveryDoorStillAgreesWithTheOracle(string cultureName)
    {
        SkipUnlessReady();
        var culture = CultureInfo.GetCultureInfo(cultureName);
        await using var host = await MuseumHost.StartAsync(Engine, Fixture.ConnectionString, culture);
        using var graphQl = new MuseumGraphQl(host);
        var doors = new FrontDoors(Engine, host, graphQl);
        var oracle = await OracleAsync();

        var problems = new List<string>();
        // A door a known bug breaks outright is left to that bug's KnownBug case.
        if (BrokenBy("graphql") is null)
            problems.AddRange(FrontDoors.Diff(oracle, await doors.GraphQlAsync("artifacts", Columns, IdKey), KnownBad("graphql")));
        if (BrokenBy("binary-ws") is null)
            problems.AddRange(FrontDoors.Diff(oracle, await doors.WebSocketAsync("artifacts", Columns, IdKey), KnownBad("binary-ws")));
        if (BrokenBy("odata") is null)
            problems.AddRange(FrontDoors.Diff(oracle, await doors.ODataAsync("artifacts", Columns, IdKey), KnownBad("odata")));
        if (BrokenBy("pgwire-text") is null)
            problems.AddRange(FrontDoors.Diff(oracle, await doors.PgTextAsync("artifacts", Columns, IdKey), KnownBad("pgwire-text")));
        if (BrokenBy("mcp") is null)
        {
            await using var mcp = await MuseumMcp.ConnectAsync(host);
            problems.AddRange(FrontDoors.Diff(oracle, await doors.McpAsync(mcp, "artifacts", Columns, IdKey), KnownBad("mcp")));
        }
        if (BrokenBy("resp") is null)
        {
            await using var resp = await MuseumResp.ConnectAsync(host.RespPort);
            var get = new Reading("resp-get");
            for (var row = 0; row < Exhibits.Rows; row++)
                FrontDoors.AddRespJson(get, await resp.GetAsync($"artifacts:{row}"), Columns, IdKey, row.ToString(CultureInfo.InvariantCulture));
            problems.AddRange(FrontDoors.Diff(oracle, get, KnownBad("resp")));
        }
        if (BrokenBy("grpc") is null)
        {
            using var grpc = await MuseumGrpc.ConnectAsync(host);
            var listed = await grpc.Client.ListAsync("artifacts", pageSize: 1000);
            problems.AddRange(FrontDoors.Diff(oracle, FrontDoors.FromGrpcRows("grpc-list", grpc.Row("artifacts"), listed, Columns, IdKey), KnownBad("grpc")));
        }
        problems.Should().BeEmpty($"under {cultureName}: " + FrontDoors.Report(problems));

        // A decimal written in the culture's own grammar is not a number to an invariant door.
        var decimalColumn = Engine.Columns.First(c => c.Kind == Kind.Decimal).Name;
        var (status, _) = await graphQl.GetRawAsync($"/odata/artifacts?$filter={Uri.EscapeDataString($"{decimalColumn} eq 1,5")}");
        status.Should().Be(400, "'1,5' is not an OData decimal literal in any culture");
    }
}
