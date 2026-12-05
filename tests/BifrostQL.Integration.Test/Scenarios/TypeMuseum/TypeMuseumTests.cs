using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// TypeMuseum: a catalogue whose exhibits are every column type an engine offers, written through
/// GraphQL and read back through every front door — GraphQL, the binary WebSocket, OData, MCP,
/// RESP (GET by each key type, MGET, SCAN then GET what SCAN emitted), pgwire (text format; the
/// documented binary-format refusal) and gRPC (List and Get, including key 0 and ""). Each door's
/// answer is reduced to canonical values and compared with the oracle: a direct SQL read of the
/// same database. Any precision loss, timezone shift or culture-dependent formatting is a mismatch.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>(MuseumFixture<TEngine> fixture) where TEngine : MuseumEngine, new()
{
    protected MuseumFixture<TEngine> Fixture { get; } = fixture;
    protected TEngine Engine => Fixture.Engine;
    protected FrontDoors Doors => new(Engine, Fixture.Host, Fixture.GraphQl);

    private static readonly string[] IdKey = ["id"];

    /// <summary>The one bug whose exclusions are lifted while the <c>KnownBug</c> theory re-runs its facts.</summary>
    private string? _onlyBug;

    private IEnumerable<KnownBug> ActiveBugs => Engine.KnownBugs.Where(b => b.Id != _onlyBug);

    /// <summary>
    /// Cells a door is known to get wrong because of a <see cref="KnownBug"/> ("*" row: every row).
    /// The <c>KnownBug</c> theory asserts them.
    /// </summary>
    protected ISet<(string Row, string Column)> KnownBad(string door) =>
        ActiveBugs.SelectMany(b => b.Cells).Where(c => c.Door == door).Select(c => (c.Row, c.Column)).ToHashSet();

    /// <summary>True when (row, column) is a known-bad cell of <paramref name="door"/>, by row or by "*".</summary>
    protected bool IsKnownBad(string door, string row, string column)
    {
        var bad = KnownBad(door);
        return bad.Contains((row, column)) || bad.Contains(("*", column));
    }

    /// <summary>The bug that makes <paramref name="door"/> fault outright, if any.</summary>
    protected KnownBug? BrokenBy(string door) => ActiveBugs.FirstOrDefault(b => b.BrokenDoors?.Contains(door) == true);

    /// <summary>Skips a fact whose whole door faults because of a known bug (asserted by the KnownBug theory).</summary>
    protected void SkipIfBroken(string door)
    {
        var bug = BrokenBy(door);
        Skip.If(bug is not null, $"BUG: {bug?.Description}");
    }

    /// <summary>The theory's one row for an engine with no known bug: xUnit fails a theory with no data.</summary>
    private const string NoKnownBug = "none";

    public static IEnumerable<object[]> KnownBugIds =>
        new TEngine().KnownBugs.Select(b => new object[] { b.Id }).DefaultIfEmpty(new object[] { NoKnownBug });

    /// <summary>
    /// Each known bug, asserted: the facts it names re-run with its own exclusions lifted, so they
    /// fail while it reproduces. Skipped as "BUG: ..." unless TYPEMUSEUM_RUN_BUGS=1.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(KnownBugIds))]
    public async Task KnownBug(string id)
    {
        Skip.If(id == NoKnownBug, $"{Engine.Name} has no known bug");
        var bug =Engine.KnownBugs.Single(b => b.Id == id);
        Skip.IfNot(Environment.GetEnvironmentVariable("TYPEMUSEUM_RUN_BUGS") == "1", $"BUG: {bug.Description}");
        SkipUnlessReady();
        _onlyBug = id;
        try
        {
            var failures = new List<string>();
            foreach (var fact in bug.Facts)
            {
                try { await RunFactAsync(fact); }
                catch (Exception ex) when (ex is not SkipException) { failures.Add($"{fact}: {MuseumGraphQl.Shorten(ex.Message)}"); }
            }
            failures.Should().BeEmpty($"{bug.Description} must be fixed:\n" + string.Join("\n", failures));
        }
        finally
        {
            _onlyBug = null;
        }
    }

    private Task RunFactAsync(string fact) => fact switch
    {
        "write" => GraphQlInsert_StoresEveryExhibitExactly(),
        "graphql" => GraphQl_ReadsEveryExhibitBack(),
        "ws" => BinaryWebSocket_ReadsEveryExhibitBack(),
        "odata" => OData_ReadsEveryExhibitBack(),
        "mcp" => Mcp_ReadsEveryExhibitBack(),
        "pgtext" => PgwireText_ReadsEveryExhibitBack(),
        "resp" => Resp_GetMgetAndScanAgreeWithTheOracle(),
        "grpc" => Grpc_ListAndGetAgreeWithTheOracle(),
        "keys-graphql" => EveryKeyType_ReadsBackThroughGraphQl_AndEachKeyFindsItsRow(),
        "keys-resp" => EveryKeyType_ResolvesThroughRespGetMgetAndScan(),
        "keys-grpc" => EveryKeyType_ResolvesThroughGrpcGet_IncludingZeroAndEmpty(),
        "keys-odata" => EveryKeyType_ResolvesThroughODataFilter(),
        "filters" => EveryType_FiltersLikeTheOracle_ThroughGraphQlAndOData(),
        "undo" => DeferrableUndo_RestoresEveryTrickyTypeExactly(),
        "undo-resumed" => DeferrableUndo_ResumedAfterAnInterruption_FinishesWithoutFalseConflicts(),
        "culture" => UnderANonInvariantCulture_EveryDoorStillAgreesWithTheOracle("de-DE"),
        "nonfinite" => NonFiniteFloats_ReadThroughEveryJsonDoor(),
        _ => throw new ArgumentOutOfRangeException(nameof(fact), fact, "no such museum fact"),
    };

    protected void SkipUnlessReady()
    {
        Skip.IfNot(Engine.Available, Engine.SkipReason);
        Fixture.Ready.Should().BeTrue("the museum fixture must have built the database and host");
    }

    protected IReadOnlyList<(string Name, Kind Kind)> Columns => Doors.ArtifactColumns;

    protected Task<Reading> OracleAsync() => Doors.OracleAsync(Fixture, "artifacts", Columns, IdKey);

    protected static void AssertAgrees(Reading oracle, Reading door, ISet<(string, string)>? excluded = null)
    {
        var problems = FrontDoors.Diff(oracle, door, excluded);
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    // ---- the write path ------------------------------------------------------------------------

    [SkippableFact]
    public async Task GraphQlInsert_StoresEveryExhibitExactly()
    {
        SkipUnlessReady();
        var refused = Fixture.WriteFailures.Where(f => !IsKnownBad("write", f.Key.Row.ToString(CultureInfo.InvariantCulture), f.Key.Column))
            .Select(f => $"row {f.Key.Row} {f.Key.Column}: {MuseumGraphQl.Shorten(f.Value)}")
            .ToList();
        refused.Should().BeEmpty("GraphQL must accept every value the column type holds; refused:\n" + string.Join("\n", refused));

        var oracle = await OracleAsync();
        var expected = new Reading("seed");
        foreach (var column in Engine.Columns.Where(c => c.Writable && c.ExactWriteCheck))
            for (var row = 0; row < Exhibits.Rows; row++)
            {
                var rowKey = Canon.FromClr(row, Kind.Int)!;
                expected[(rowKey, column.Name)] = Canon.FromClr(column.Values![row], column.Kind);
            }
        var problems = expected.Where(e => !string.Equals(oracle[e.Key], e.Value, StringComparison.Ordinal)
                                           && !IsKnownBad("write", e.Key.Row, e.Key.Column))
            .Select(e => $"row {e.Key.Row} {e.Key.Column}: stored {Canon.Show(oracle[e.Key])}, sent {Canon.Show(e.Value)}")
            .ToList();
        problems.Should().BeEmpty(FrontDoors.Report(problems));
    }

    // ---- each front door reads back what the oracle sees --------------------------------------

    [SkippableFact]
    public async Task GraphQl_ReadsEveryExhibitBack()
    {
        SkipUnlessReady();
        SkipIfBroken("graphql");
        AssertAgrees(await OracleAsync(), await Doors.GraphQlAsync("artifacts", Columns, IdKey), KnownBad("graphql"));
    }

    [SkippableFact]
    public async Task BinaryWebSocket_ReadsEveryExhibitBack()
    {
        SkipUnlessReady();
        SkipIfBroken("binary-ws");
        AssertAgrees(await OracleAsync(), await Doors.WebSocketAsync("artifacts", Columns, IdKey), KnownBad("binary-ws"));
    }

    [SkippableFact]
    public async Task OData_ReadsEveryExhibitBack()
    {
        SkipUnlessReady();
        SkipIfBroken("odata");
        AssertAgrees(await OracleAsync(), await Doors.ODataAsync("artifacts", Columns, IdKey), KnownBad("odata"));
    }

    [SkippableFact]
    public async Task Mcp_ReadsEveryExhibitBack()
    {
        SkipUnlessReady();
        SkipIfBroken("mcp");
        await using var mcp = await MuseumMcp.ConnectAsync(Fixture.Host);
        AssertAgrees(await OracleAsync(), await Doors.McpAsync(mcp, "artifacts", Columns, IdKey), KnownBad("mcp"));
    }

    [SkippableFact]
    public async Task PgwireText_ReadsEveryExhibitBack()
    {
        SkipUnlessReady();
        SkipIfBroken("pgwire-text");
        AssertAgrees(await OracleAsync(), await Doors.PgTextAsync("artifacts", Columns, IdKey), KnownBad("pgwire-text"));
    }

    [SkippableFact]
    public async Task PgwireBinaryFormat_IsRefusedWithFeatureNotSupported()
    {
        SkipUnlessReady();
        // Npgsql asks for binary results for every type it knows; the door documents text only.
        var read = () => MuseumPg.QueryAsync(Fixture.Host, "SELECT id, c_int FROM artifacts WHERE id = 1", text: false);

        var refusal = (await read.Should().ThrowAsync<PostgresException>()).Which;
        refusal.SqlState.Should().Be("0A000");

        // The session's text path still serves the same row (the refusal is not a broken door).
        var rows = await MuseumPg.QueryAsync(Fixture.Host, "SELECT id, c_int FROM artifacts WHERE id = 1", text: true);
        rows.Should().ContainSingle().Which["c_int"].Should().Be(int.MaxValue.ToString(CultureInfo.InvariantCulture));
    }

    [SkippableFact]
    public async Task Resp_GetMgetAndScanAgreeWithTheOracle()
    {
        SkipUnlessReady();
        SkipIfBroken("resp");
        var oracle = await OracleAsync();
        await using var resp = await MuseumResp.ConnectAsync(Fixture.Host.RespPort);

        var get = new Reading("resp-get");
        for (var row = 0; row < Exhibits.Rows; row++)
            FrontDoors.AddRespJson(get, await resp.GetAsync($"artifacts:{row}"), Columns, IdKey, row.ToString(CultureInfo.InvariantCulture));
        AssertAgrees(oracle, get, KnownBad("resp"));

        var mget = new Reading("resp-mget");
        var keys = Enumerable.Range(0, Exhibits.Rows).Select(r => $"artifacts:{r}").ToList();
        var replies = await resp.MGetAsync(keys);
        for (var i = 0; i < keys.Count; i++)
            FrontDoors.AddRespJson(mget, replies[i], Columns, IdKey, i.ToString(CultureInfo.InvariantCulture));
        AssertAgrees(oracle, mget, KnownBad("resp"));

        // COUNT 2 forces three pages; each emitted key must read back with GET.
        var scanned = await resp.ScanAllAsync("artifacts", 2);
        scanned.Should().BeEquivalentTo(keys);
        var scan = new Reading("resp-scan");
        foreach (var key in scanned)
            FrontDoors.AddRespJson(scan, await resp.GetAsync(key), Columns, IdKey, key.Split(':')[1]);
        AssertAgrees(oracle, scan, KnownBad("resp"));
    }

    [SkippableFact]
    public async Task Grpc_ListAndGetAgreeWithTheOracle()
    {
        SkipUnlessReady();
        SkipIfBroken("grpc");
        var oracle = await OracleAsync();
        using var grpc = await MuseumGrpc.ConnectAsync(Fixture.Host);
        var rowMessage = grpc.Row("artifacts");

        var listed = await grpc.Client.ListAsync("artifacts", pageSize: 1000);
        AssertAgrees(oracle, FrontDoors.FromGrpcRows("grpc-list", rowMessage, listed, Columns, IdKey), KnownBad("grpc"));

        var got = new List<IReadOnlyDictionary<string, object?>>();
        for (var row = 0; row < Exhibits.Rows; row++)
            got.Add((await grpc.Client.GetAsync("artifacts", new Dictionary<string, object?> { ["id"] = row }))
                    ?? throw new InvalidOperationException($"gRPC Get artifacts {row} found nothing"));
        AssertAgrees(oracle, FrontDoors.FromGrpcRows("grpc-get", rowMessage, got, Columns, IdKey), KnownBad("grpc"));
    }
}

[Trait("Category", "Scenario")]
public sealed class SqlServerTypeMuseumTests(SqlServerMuseumFixture fixture) : TypeMuseumTests<SqlServerMuseum>(fixture), IClassFixture<SqlServerMuseumFixture>;

[Trait("Category", "Scenario")]
public sealed class PostgresTypeMuseumTests(PostgresMuseumFixture fixture) : TypeMuseumTests<PostgresMuseum>(fixture), IClassFixture<PostgresMuseumFixture>;

[Trait("Category", "Scenario")]
public sealed class MySqlTypeMuseumTests(MySqlMuseumFixture fixture) : TypeMuseumTests<MySqlMuseum>(fixture), IClassFixture<MySqlMuseumFixture>;

[Trait("Category", "Scenario")]
public sealed class SqliteTypeMuseumTests(SqliteMuseumFixture fixture) : TypeMuseumTests<SqliteMuseum>(fixture), IClassFixture<SqliteMuseumFixture>;
