using System.Text.Json;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test;

/// <summary>
/// The C# half of the wire contract (spec 3.4): one canonical response per dba-* kind,
/// serialized with the bridge's own JSON options into
/// <c>src/BifrostQL.UI/frontend/src/dba/__fixtures__/wire/&lt;kind&gt;.json</c>. The TS half,
/// <c>dba/wire.test.ts</c>, decodes every fixture with the client decoders. A C# change that
/// alters a fixture fails here until regenerated (<c>BIFROST_UPDATE_DBA_FIXTURES=1</c>), and the
/// regenerated file then fails the TS test if the client no longer reads it.
/// </summary>
public sealed class WireContractTests
{
    private const string UpdateVariable = "BIFROST_UPDATE_DBA_FIXTURES";

    private static readonly DbaNodeRef Orders = new(DbaNodeKinds.Table, "mssql:d5:o901578250");
    private static readonly DbaNodeRef OrdersIx = new(DbaNodeKinds.Index, "mssql:d5:o901578250:i2");
    private static readonly DbaNodeRef OrdersIxDup = new(DbaNodeKinds.Index, "mssql:d5:o901578250:i3");

    private static readonly DbaUnavailable Permission = new(
        DbaReasonCode.Permission,
        "Your login cannot read server-level statistics.",
        "GRANT VIEW SERVER STATE TO <your login>;",
        DbaFeatures.TopQueries);

    private static readonly DbaColumnSpec[] TreeColumns =
    [
        new("rows", "Rows", DbaUnit.Count, true),
        new("reservedBytes", "Reserved", DbaUnit.Bytes),
        new("fragmentationPct", "Fragmentation", DbaUnit.Percent),
        new("lastUsed", "Last used", DbaUnit.Time),
    ];

    public static IReadOnlyDictionary<string, object> Fixtures() => new SortedDictionary<string, object>(StringComparer.Ordinal)
    {
        ["section-unavailable"] = DbaSection<DbaExactCountResponse>.NotImplemented(DbaFeatures.ExactCount),
        ["section-partial"] = DbaSection<DbaRowSet>.PartialOf(
            new DbaRowSet([new DbaRow(OrdersIx, new Dictionary<string, object?> { ["reads"] = 12L, ["writes"] = 40L })], false),
            [Permission]),
        ["dba-capabilities"] = new DbaCapabilitiesResponse(
            "sqlserver",
            "16.0.4135.4",
            "Developer Edition (64-bit)",
            new SortedDictionary<string, DbaSection<object>>(StringComparer.Ordinal)
            {
                [DbaFeatures.Tree] = DbaFlag.Ok(),
                [DbaFeatures.TopQueries] = DbaFlag.Missing(Permission),
                [DbaFeatures.Advisor] = DbaFlag.Missing(DbaUnavailable.NotImplemented(DbaFeatures.Advisor)),
            },
            DbaWriteAbility.Unknown,
            null,
            new DbaRecordingCapabilities(DbaFlag.Ok(), null)),
        ["dba-tree-children"] = DbaSection<DbaTreePage>.Ok(new DbaTreePage(
            [
                new DbaNode(Orders, "dbo.orders", true,
                    new DbaNodeMetrics(Rows: 20000, RowsEstimated: true, ReservedBytes: 2_359_296, UsedBytes: 2_228_224, DataBytes: 1_310_720,
                        IndexBytes: 917_504, LobBytes: 0, FreeBytes: 131_072, FragmentationPct: 1.5, Compression: "none", LastUsed: "2026-12-09T09:58:00Z"),
                    ["partitioned"]),
                new DbaNode(new DbaNodeRef(DbaNodeKinds.Table, "mssql:d5:o12"), "dbo.locked", false, new DbaNodeMetrics(), [], "Your login cannot see this table's size."),
            ],
            TreeColumns,
            true,
            500)),
        ["dba-node-detail"] = DbaSection<DbaNodeDetail>.Ok(new DbaNodeDetail(
            [new DbaProperty("Created", "2026-12-01T10:00:00Z", DbaUnit.Time), new DbaProperty("Compression", "none")],
            "CREATE TABLE [dbo].[orders] (...)",
            new DbaTableName("dbo", "orders"),
            TreeColumns)),
        ["dba-exact-count"] = DbaSection<DbaExactCountResponse>.Ok(new DbaExactCountResponse(20000, 41)),
        ["dba-space"] = DbaSection<DbaSpace>.Ok(new DbaSpace(new DbaSpaceNode(null, "shop", "database", 10_485_760, 8_388_608, null, 20.0,
            [new DbaSpaceNode(Orders, "dbo.orders", "table", 2_359_296, 2_228_224, 1.5, 5.6, [])]))),
        ["dba-index-health"] = new DbaIndexHealthResponse(
            DbaSection<DbaRowSet>.Ok(new DbaRowSet([new DbaRow(OrdersIx, new Dictionary<string, object?> { ["fragmentationPct"] = 31.2, ["pageCount"] = 112L })], false)),
            DbaSection<DbaRowSet>.Missing(Permission),
            DbaSection<IReadOnlyList<DbaOverlapGroup>>.Ok(
                [new DbaOverlapGroup("exact-duplicate", Orders, [OrdersIx, OrdersIxDup], ["ix_orders_customer", "ix_orders_customer_dup"], "Drop ix_orders_customer_dup.")]),
            "2026-12-08T22:00:00Z",
            [new DbaColumnSpec("fragmentationPct", "Fragmentation", DbaUnit.Percent), new DbaColumnSpec("pageCount", "Pages", DbaUnit.Count)]),
        ["dba-top-queries"] = DbaSection<DbaTopQueries>.Ok(new DbaTopQueries(
            [new DbaQueryStat("qs:0x5F3A", "SELECT * FROM orders WHERE customer_id = @p0", "shop",
                new Dictionary<string, object?> { ["executions"] = 912L, ["totalCpuUs"] = 1_250_000L, ["avgDurationUs"] = 1_800.5 })],
            [new DbaColumnSpec("executions", "Executions", DbaUnit.Count), new DbaColumnSpec("totalCpuUs", "CPU", DbaUnit.Microseconds)],
            "2026-12-08T22:00:00Z",
            false,
            "cache",
            [new DbaChoice("cache", "Plan cache"), new DbaChoice("querystore", "Query Store")],
            [new DbaChoice("cpu", "CPU"), new DbaChoice("executions", "Executions")])),
        ["dba-query-detail"] = DbaSection<DbaQueryDetail>.Ok(new DbaQueryDetail(
            "SELECT * FROM orders WHERE customer_id = @p0",
            new Dictionary<string, object?> { ["executions"] = 912L, ["lastExecution"] = "2026-12-09T09:58:00Z" },
            [new DbaColumnSpec("executions", "Executions", DbaUnit.Count), new DbaColumnSpec("lastExecution", "Last run", DbaUnit.Time)],
            [new DbaPlanListItem("qsp:41", "Plan 41", false)],
            [new DbaRuntimeSeries("qsp:41", "avgDurationUs", [new DbaSeriesPoint("2026-12-09T09:00:00Z", 1800.5)])])),
        ["dba-plan"] = DbaSection<DbaPlanResult>.Ok(new DbaPlanResult(
            new DbaPlan(
                new DbaPlanNode("0", "Nested Loops", "Inner Join", null, 4.2, null, null, 0.032, 10.0, null,
                    [], ["orders.id"], [], new Dictionary<string, string>(),
                    [
                        new DbaPlanNode("1", "Index Seek", "Index Seek", new DbaPlanObject("shop", "dbo", "orders", "ix_orders_customer"),
                            40, 38, 1, 0.003, 90.0, 0.4,
                            [new DbaPlanPredicate("seek", "customer_id = @p0")], ["orders.id", "orders.customer_id"],
                            ["Type conversion may affect cardinality estimate"],
                            new Dictionary<string, string> { ["Ordered"] = "True" }, []),
                    ]),
                true,
                true,
                [],
                [new DbaMissingIndexHint(new DbaPlanObject("shop", "dbo", "order_lines", null), ["order_id"], [], ["qty"], 81.4)]),
            "<ShowPlanXML/>",
            "xml")),
        ["dba-recording-start"] = new DbaRecordingStartResponse("rec_7f3a", DbaFlag.Ok(), "2026-12-09T10:00:00Z"),
        ["dba-recording-poll"] = new DbaRecordingPollResponse(
            [
                new DbaCapturedStatement(1, "2026-12-09T10:00:01Z", "console", 1500, "SELECT 1", false),
                new DbaCapturedStatement(2, "2026-12-09T10:00:02Z", "server", 82_000, "UPDATE orders SET status = @p0", true,
                    CpuUs: 60_000, LogicalReads: 412, PhysicalReads: 3, Writes: 2, Rows: 1, Database: "shop", User: "app", App: "web",
                    SessionId: "57", Fingerprint: "f:9c1d", GraphQlPath: null, Error: null, Sampled: false,
                    CorrelatedSeq: 1, RowsExamined: 412, NoIndexUsed: false),
            ],
            [new DbaAggregateDelta("2026-12-09T10:00:02Z", "f:9c1d", "UPDATE orders SET status = $1", 3, 120_000, Rows: 3, BlocksHit: 40, BlocksRead: 1, Database: "shop")],
            2,
            DbaRecordingState.Stopped,
            DbaStopReason.Lease,
            7,
            [new DbaUnavailable(DbaReasonCode.FeatureOff, "The server dropped some events under load.", null, DbaFeatures.Recording)]),
        ["dba-recording-stop"] = new DbaRecordingStopResponse(true, DbaCleanupOutcome.Failed, "The capture session could not be removed; it is swept at the next start."),
        ["dba-recording-list"] = new DbaRecordingListResponse([new DbaRecordingSummary("rec_7f3a", DbaRecordingState.Running, "2026-12-09T10:00:00Z", 42)]),
        ["dba-monitor-snapshot"] = new DbaMonitorSnapshot("2026-12-09T10:00:00Z", new SortedDictionary<string, DbaSection<DbaMonitorData>>(StringComparer.Ordinal)
        {
            ["sessions"] = DbaSection<DbaMonitorData>.Ok(new DbaMonitorData(
                [new DbaColumnSpec("sessionId", "Session", DbaUnit.Text), new DbaColumnSpec("elapsedMs", "Elapsed", DbaUnit.Milliseconds)],
                [new DbaRow(null, new Dictionary<string, object?> { ["sessionId"] = "57", ["elapsedMs"] = 1200L })],
                new Dictionary<string, double>())),
            ["waits"] = DbaSection<DbaMonitorData>.Ok(new DbaMonitorData([], [], new Dictionary<string, double> { ["PAGEIOLATCH_SH"] = 1234.5 })),
            ["files"] = DbaSection<DbaMonitorData>.Missing(Permission),
        }),
        ["dba-index-suggestions"] = DbaSection<DbaIndexSuggestions>.Ok(new DbaIndexSuggestions(
            [new DbaIndexSuggestion("sug_1", 2, Orders, "dbo.orders",
                [new DbaIndexKeyColumn("customer_id", false), new DbaIndexKeyColumn("created_at", true)], ["total"],
                new DbaIndexFilter("email", true), false, "workload",
                new DbaSuggestionBenefit(0.82, 1200, 4.1, 0.2, ["qs:0x5F3A"]),
                new DbaSuggestionCost(917_504, 3.5, "seconds"),
                [OrdersIx], true, "ix_orders_customer_id_created_at_cov",
                ["Covering: every column the statements read is in the index, so they never touch the table."],
                false, 5120.5, 12.25)],
            [new DbaDropCandidate(OrdersIxDup, "ix_orders_customer_dup", "exact-duplicate", "ix_orders_customer")],
            ["Counters reset at 2026-12-08T22:00:00Z; usage covers 12 hours."],
            new DbaAdvisorSummary(true, "Read-mostly is on: writes are 0.4% of the workload.", 6, 4, 1, 0.004,
                917_504, 3_276_800, 5120.5, 12.25))),
        ["dba-ddl-preview"] = DbaSection<DbaDdlPreviewResponse>.Ok(new DbaDdlPreviewResponse(
            "tok_3Jq9xR2wVb8LmN4pQ7sT1uY6zA0cE5fH",
            ["ALTER INDEX [ix_orders_customer] ON [dbo].[orders] REBUILD WITH (ONLINE = ON)"],
            false,
            ["BifrostQL could not check your permissions; the database will decide."],
            true,
            null,
            new DbaDdlEstimate(917_504, "seconds"))),
        ["dba-ddl-apply"] = new DbaDdlApplyResponse(1830, ["Index rebuilt."], null),
        ["dba-column-search"] = DbaSection<DbaColumnSearchResult>.Ok(new DbaColumnSearchResult(
            [
                new DbaColumnHit("dbo", "customers", "email", "nvarchar", "text", false, false, null, true, false, "E-mail", "customers", false),
                new DbaColumnHit("dbo", "orders", "customer_id", "int", "number", false, false, new DbaColumnRef("dbo", "customers", "id"), true, true, null, "orders", false),
            ],
            true)),
        ["dba-search"] = DbaSection<DbaSearchResult>.PartialOf(new DbaSearchResult(
            [
                new DbaSearchHit("table", null, "dbo", null, "customers", null, null, null, "name", null, null, false, "customers"),
                new DbaSearchHit("column", "key", "dbo", "customers", "customer_id", "int", "number", "int", "name", null, null, false, "customers"),
                new DbaSearchHit("procedure", null, "dbo", null, "refresh_totals", null, null, null, "definition",
                    "…UPDATE customers SET total = …", "CREATE PROCEDURE refresh_totals AS UPDATE customers SET total = 0", false, null),
            ],
            41,
            true,
            new DbaSearchFacets(
                [new DbaSearchFacet("column", 30), new DbaSearchFacet("content", 2), new DbaSearchFacet("table", 1)],
                [new DbaSearchFacet("dbo", 43)],
                [new DbaSearchFacet("dbo.customers", 12)],
                [new DbaSearchFacet("number", 20)]),
            new DbaSearchContent("searched", null, 52_428_800, DbaSearchRequest.ContentSizeLimitBytes, 7, 9, true, false,
                [new DbaContentHit("dbo", "order_lines", "note", "text", "ships to customers in Oslo", "9007199254740993, 2",
                    [new DbaContentKey("order_id", "orderId", "9007199254740993"), new DbaContentKey("line", "line", 2L)], "orderLines")],
                [new DbaContentTable("dbo", "order_lines", 1, true, null),
                 new DbaContentTable("dbo", "audit", 0, false, "This table did not answer in time; its rows were not searched.")])),
            [new DbaUnavailable(DbaReasonCode.NotApplicable, "Check constraints are not listed: the database refused to read them.", null, DbaFeatures.Search)]),
        ["dba-view-diff"] = DbaSection<DbaViewDiff>.Ok(new DbaViewDiff(
            new DbaTableName("dbo", "customers"),
            "default",
            [
                new DbaViewDiffColumn("id", "int", true, new DbaViewDiffApiColumn("id", null), null),
                new DbaViewDiffColumn("secret", "nvarchar", false, null, "hidden"),
                new DbaViewDiffColumn("deleted_at", "datetime2", false, new DbaViewDiffApiColumn("deletedAt", "Deleted"), "renamed"),
            ],
            [
                new DbaViewDiffRow("1", true, true, null, [], new Dictionary<string, object?> { ["id"] = 1L, ["deleted_at"] = null }, new Dictionary<string, object?> { ["id"] = 1L, ["deleted_at"] = null }),
                new DbaViewDiffRow("2", true, false, "soft-deleted", [], new Dictionary<string, object?> { ["id"] = 2L, ["deleted_at"] = "2026-12-01T10:00:00Z" }, null),
            ],
            new DbaViewDiffTexts("SELECT [id], [secret], [deleted_at] FROM [dbo].[customers] ORDER BY [id]", "query { customers(limit: 101, sort: [id_asc]) { data { id deletedAt } } }"),
            new DbaViewDiffTexts("SELECT [id], [secret], [deleted_at] FROM [dbo].[customers] ORDER BY [id] OFFSET 0 ROWS FETCH NEXT 101 ROWS ONLY", "SELECT [id], [deleted_at] FROM [dbo].[customers] WHERE [deleted_at] IS NULL"),
            [new DbaAppliedRule("soft-delete", "deleted_at", "Rows with a deleted_at value are left out of the API.")],
            null,
            false)),
        ["dba-find-orphans"] = DbaSection<DbaOrphans>.Ok(new DbaOrphans(
            [
                new DbaOrphanLink(new DbaTableName("dbo", "order_lines"), new DbaTableName("dbo", "products"), ["product_id"], ["id"], "inferred", false, null,
                    [new DbaOrphanValue([17L], 3)], 3, 1, false),
                new DbaOrphanLink(new DbaTableName("dbo", "orders"), new DbaTableName("dbo", "customers"), ["customer_id"], ["id"], "constraint", true,
                    "The database enforces this foreign key.", [], 0, 0, false),
            ],
            2)),
        ["dba-find-duplicates"] = DbaSection<DbaDuplicates>.Ok(new DbaDuplicates(
            new DbaTableName("dbo", "customers"),
            ["email"],
            ["id"],
            [new DbaDuplicateGroup(["dup@example.com"], 2, ["4", "9"])],
            1,
            2,
            false)),
        ["dba-profile-columns"] = DbaSection<DbaTableProfile>.PartialOf(new DbaTableProfile(
            new DbaTableName("dbo", "orders"),
            20000,
            false,
            null,
            [
                new DbaColumnProfile("total", "decimal", "number", 20000, 12, 18211, false, 0.5, 9999.0, 512.25, 120.5, 200.0, 480.0, 800.0, 31,
                    null, null, null, null, null, null, [], [10L, 40L, 7L], null),
                new DbaColumnProfile("status", "nvarchar", "text", 20000, 0, 4, false, "new", "shipped", null, null, null, null, null, null,
                    3, 5.5, 7, 0, null, null, [new DbaTopValue("new", 9000)], [], null),
            ],
            false),
            [new DbaUnavailable(DbaReasonCode.Version, "Percentiles need SQL Server 2012 or later.", null, DbaFeatures.DataFinders)]),
    };

    private static string FixtureDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException("BifrostQL.sln not found above the test output.");
        return Path.Combine(dir.FullName, "src", "BifrostQL.UI", "frontend", "src", "dba", "__fixtures__", "wire");
    }

    private static string Serialize(object value) =>
        JsonSerializer.Serialize(value, value.GetType(), new JsonSerializerOptions(BridgeDispatcher.JsonOptions) { WriteIndented = true })
            .ReplaceLineEndings("\n") + "\n";

    [Fact]
    public void Every_bridge_kind_has_a_fixture()
    {
        Fixtures().Keys.Should().Contain(DbaBridgeHandlers.Kinds);
        Fixtures().Keys.Should().Contain(DataToolsBridgeHandlers.Kinds);
    }

    [Fact]
    public void Fixtures_match_the_serialized_contracts()
    {
        var dir = FixtureDirectory();
        var update = Environment.GetEnvironmentVariable(UpdateVariable) == "1";
        if (update)
            Directory.CreateDirectory(dir);

        var stale = new List<string>();
        foreach (var (name, value) in Fixtures())
        {
            var path = Path.Combine(dir, name + ".json");
            var json = Serialize(value);
            if (update)
            {
                File.WriteAllText(path, json);
                continue;
            }
            if (!File.Exists(path) || File.ReadAllText(path).ReplaceLineEndings("\n") != json)
                stale.Add(name);
        }

        var extra = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Select(Path.GetFileNameWithoutExtension).Where(n => !Fixtures().ContainsKey(n!)).ToList()
            : [];
        if (update)
        {
            foreach (var name in extra)
                File.Delete(Path.Combine(dir, name + ".json"));
            return;
        }

        stale.Should().BeEmpty($"the C# contract changed; regenerate with {UpdateVariable}=1 and run the frontend wire test");
        extra.Should().BeEmpty("a fixture without a C# source is stale");
    }

    [Fact]
    public void The_wire_names_are_camel_case_strings()
    {
        var json = Serialize(Fixtures()["section-unavailable"]);
        json.Should().Contain("\"status\": \"unavailable\"").And.Contain("\"code\": \"notImplemented\"").And.Contain("\"partial\": []");
        Serialize(Fixtures()["dba-recording-poll"]).Should().Contain("\"stopReason\": \"lease\"");
    }
}
