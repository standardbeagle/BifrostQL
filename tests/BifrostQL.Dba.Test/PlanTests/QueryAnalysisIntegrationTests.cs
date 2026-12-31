using System.Globalization;
using System.Net;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Queries;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// Query analysis end to end on every engine (spec 4, slice C): estimated and actual plans
/// through the bridge, the one-statement guard and the execute confirmation, and each engine's
/// statement statistics (plan cache and Query Store, pg_stat_statements, the digest summary)
/// from a marker statement run five times to its detail and its plan.
/// </summary>
public sealed class QueryAnalysisIntegrationTests(StandardDbaTestDbs databases, ITestOutputHelper output) : IClassFixture<StandardDbaTestDbs>
{
    private const string OverflowCountSql =
        "SELECT COALESCE(SUM(COUNT_STAR), 0) FROM performance_schema.events_statements_summary_by_digest WHERE DIGEST IS NULL";

    private const string CustomerLookup = "SELECT id, total FROM orders WHERE customer_id = 1";

    private static void SkipUnlessConfigured(BifrostDbProvider engine) =>
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));

    private static DbaPlan PlanOf(JsonElement result)
    {
        result.GetProperty("status").GetString().Should().Be("ok", result.ToString());
        var data = result.GetProperty("data");
        return JsonSerializer.Deserialize<DbaPlan>(data.GetProperty("plan").GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Estimated_plan_of_a_customer_lookup_reads_a_customer_index(BifrostDbProvider engine)
    {
        var db = await databases.GetAsync(engine);
        await using var bridge = await BridgeHost.StartAsync(db.ConnectionString, engine);

        var (status, body) = await bridge.PostAsync("dba-plan", new { statement = CustomerLookup });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = body.GetProperty("result");
        var plan = PlanOf(result);
        plan.IsActual.Should().BeFalse();
        PlanFixtures.Nodes(plan).Should().Contain(n => n.Object != null && n.Object.Index != null
            && n.Object.Index.StartsWith("ix_orders_customer", StringComparison.Ordinal));
        result.GetProperty("data").GetProperty("rawFormat").GetString().Should().Be(engine switch
        {
            BifrostDbProvider.SqlServer => "showplan-xml",
            BifrostDbProvider.PostgreSql => "pg-json",
            BifrostDbProvider.MySql => "mysql-json",
            _ => "sqlite-eqp",
        });
        if (engine != BifrostDbProvider.Sqlite)
            PlanFixtures.CostsSumToWhole(plan);
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Explaining_two_statements_is_refused_and_runs_neither(BifrostDbProvider engine)
    {
        var db = await databases.GetAsync(engine);
        await using var bridge = await BridgeHost.StartAsync(db.ConnectionString, engine);

        foreach (var mode in new[] { "estimated", "actual" })
        {
            var (status, body) = await bridge.PostAsync("dba-plan", new { statement = "SELECT 1; DROP TABLE orders", mode, confirmExecute = true });
            status.Should().Be(HttpStatusCode.BadRequest, body.ToString());
            body.ToString().Should().Contain(DbaStatementGuard.MoreThanOneMessage);
        }

        Convert.ToInt64(await db.ScalarAsync("SELECT COUNT(*) FROM orders"), CultureInfo.InvariantCulture).Should().Be(DbaTestDb.OrderRows);
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Actual_plan_of_an_update_needs_the_confirmation_and_rolls_back(BifrostDbProvider engine)
    {
        var db = await databases.GetAsync(engine);
        await using var bridge = await BridgeHost.StartAsync(db.ConnectionString, engine);
        var before = Convert.ToDecimal(await db.ScalarAsync("SELECT total FROM orders WHERE id = 1"), CultureInfo.InvariantCulture);
        const string update = "UPDATE orders SET total = total + 1000 WHERE id = 1";

        var (refused, refusal) = await bridge.PostAsync("dba-plan", new { statement = update, mode = "actual" });
        refused.Should().Be(HttpStatusCode.BadRequest, refusal.ToString());
        refusal.ToString().Should().Contain(DbaBridgeHandlers.ConfirmExecuteMessage);

        var (status, body) = await bridge.PostAsync("dba-plan", new { statement = update, mode = "actual", confirmExecute = true });
        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = body.GetProperty("result");
        switch (engine)
        {
            case BifrostDbProvider.Sqlite:
                result.GetProperty("status").GetString().Should().Be("unavailable");
                result.GetProperty("unavailable").GetProperty("code").GetString().Should().Be("notApplicable");
                break;
            case BifrostDbProvider.MySql:
                // MySQL 8.4 answers EXPLAIN ANALYZE of a single-table UPDATE with
                // "<not executable by iterator executor>" (older servers refuse with 1235): a card,
                // never a one-node "plan" with no figures.
                result.GetProperty("status").GetString().Should().Be("unavailable", result.ToString());
                result.GetProperty("unavailable").GetProperty("sentence").GetString().Should().Be(MySqlPlanner.AnalyzeNotSupported);
                break;
            default:
                var plan = PlanOf(result);
                plan.IsActual.Should().BeTrue();
                PlanFixtures.Nodes(plan).Should().Contain(n => n.Object != null && n.Object.Table == "orders" && n.ActualRows == 1);
                break;
        }

        Convert.ToDecimal(await db.ScalarAsync("SELECT total FROM orders WHERE id = 1"), CultureInfo.InvariantCulture)
            .Should().Be(before, "the actual plan's statement ran in a transaction that was rolled back");
    }

    // T-SQL needs no ';' between statements, so "UPDATE … COMMIT" is one statement to the guard. The
    // COMMIT ended the transaction Explain (run) promises to roll back, and the update stayed.
    [Fact]
    public async Task Actual_plan_of_a_batch_with_its_own_commit_changes_nothing()
    {
        SkipUnlessConfigured(BifrostDbProvider.SqlServer);
        var db = await databases.GetAsync(BifrostDbProvider.SqlServer);
        await using var bridge = await BridgeHost.StartAsync(db.ConnectionString, BifrostDbProvider.SqlServer);
        const string read = "SELECT total FROM orders WHERE id = 2";
        var before = Convert.ToDecimal(await db.ScalarAsync(read), CultureInfo.InvariantCulture);

        var (status, body) = await bridge.PostAsync("dba-plan",
            new { statement = "UPDATE orders SET total = total + 1000 WHERE id = 2 COMMIT", mode = "actual", confirmExecute = true });

        Convert.ToDecimal(await db.ScalarAsync(read), CultureInfo.InvariantCulture).Should().Be(before, "the bridge answered {0}", body);
        status.Should().Be(HttpStatusCode.BadRequest);
        body.ToString().Should().Contain("cannot run one that contains COMMIT or ROLLBACK");
    }

    // SQLite has no actual plans; the update fact pins its card.
    [Theory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task Actual_plan_of_a_read_needs_no_confirmation_and_counts_rows(BifrostDbProvider engine)
    {
        var db = await databases.GetAsync(engine);
        await using var bridge = await BridgeHost.StartAsync(db.ConnectionString, engine);

        var (status, body) = await bridge.PostAsync("dba-plan", new { statement = CustomerLookup, mode = "actual" });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var plan = PlanOf(body.GetProperty("result"));
        plan.IsActual.Should().BeTrue();
        // Customer 1 has 40 orders (20 000 orders over 500 customers).
        PlanFixtures.Nodes(plan).Should().Contain(n => n.ActualRows == 40);
    }

    [Theory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    [InlineData(BifrostDbProvider.MySql)]
    public async Task A_statement_run_five_times_has_statistics_a_detail_and_a_plan(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-top-queries");
        var marker = "dba_marker_" + Guid.NewGuid().ToString("N")[..12];
        var markerSql = $"SELECT COUNT(*) AS {marker} FROM orders WHERE customer_id = 3";
        var session = await db.SessionAsync();

        if (engine == BifrostDbProvider.PostgreSql && !session.Capabilities.Has(DbaCapabilityFlags.PgStatStatementsPreloaded))
        {
            // The probe decides: without the preloaded library the view is an extension card.
            var missing = await session.Provider.QueryStats.TopQueriesAsync(session, Request("statements", "executions"), CancellationToken.None);
            missing.Status.Should().Be(DbaStatus.Unavailable);
            missing.Unavailable!.Code.Should().Be(DbaReasonCode.ExtensionMissing);
            return;
        }

        for (var i = 0; i < 5; i++)
            await db.ScalarAsync(markerSql);

        var top = await session.Provider.QueryStats.TopQueriesAsync(session, Request("cache", "executions"), CancellationToken.None);
        top.Data.Should().NotBeNull(top.Unavailable?.Sentence);
        var data = top.Data!;
        data.Source.Should().Be(engine switch { BifrostDbProvider.SqlServer => "cache", BifrostDbProvider.PostgreSql => "statements", _ => "digest" });
        data.Rows.Should().NotBeEmpty();
        data.Rows.Select(r => Convert.ToDouble(r.Values["executions"], CultureInfo.InvariantCulture)).Should().BeInDescendingOrder();
        data.Sources.Select(s => s.Key).Should().Contain([data.Source, "recording"]);
        if (engine == BifrostDbProvider.PostgreSql)
        {
            // The pane's own reads lead with the tag, pg_stat_statements keeps it, and the list
            // leaves them out.
            Convert.ToInt64(await db.ScalarAsync(
                "SELECT COUNT(*) FROM pg_stat_statements WHERE query LIKE '/* bifrostui-dba */%'"), CultureInfo.InvariantCulture)
                .Should().BePositive("pg_stat_statements keeps the pane's leading tag");
            // The pane's few calls rarely rank inside the returned window on a shared server, so
            // run the production statement over the whole view.
            await using var conn = db.CreateConnection();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM ("
                + PostgresQueryStats.Shape(session, PostgresQueryStats.TopSql).Replace(PostgresQueryStats.OrderToken, "s.calls", StringComparison.Ordinal)
                + ") AS t WHERE t.query LIKE '/* bifrostui-dba */%'";
            DbaSession.Param(cmd, "@take", 1_000_000);
            DbaSession.Param(cmd, "@own_tag", PostgresQueryStats.OwnQueryPattern);
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture)
                .Should().Be(0, "the top-queries statement leaves out every row that starts with the pane's tag");
            data.Rows.Should().NotContain(r => r.TextPreview.StartsWith(PostgresQueryStats.OwnQueryTag, StringComparison.Ordinal));
        }

        // The keys the advisor's workload source reads (TopQueryWorkloadJoinTests pins the reader).
        data.Columns.Select(c => c.Key).Should().Contain([TopQueryShape.ExecutionsKey, TopQueryShape.DurationMsKey]);
        if (engine != BifrostDbProvider.MySql)
            data.Columns.Select(c => c.Key).Should().Contain(TopQueryShape.LogicalReadsKey);

        if (engine == BifrostDbProvider.MySql && await DigestTableFullAsync(db))
        {
            // A long-lived shared server fills performance_schema_digests_size: new statements
            // go to the overflow row, and the list carries the note and the remedy the pane
            // shows. The test never applies it: the digest table is server-wide and other test
            // classes read it in parallel. A statement is found in the overflow row instead, and
            // only the per-digest detail and plan checks, which need its own digest, are left out.
            // It has to be a new one: the table may have filled after the marker ran, and then the
            // marker has a digest of its own that goes on counting its runs. The list is read again
            // for the same reason: the first one may be from before the table filled.
            var whenFull = await session.Provider.QueryStats.TopQueriesAsync(session, Request("cache", "executions"), CancellationToken.None);
            whenFull.Partial.Should().Contain(p => p.Sentence.StartsWith(MySqlQueryStats.TableFullSentence, StringComparison.Ordinal)
                && p.Remedy == MySqlQueryStats.TableFullRemedy);
            var newSql = $"SELECT COUNT(*) AS {marker}_when_full FROM orders WHERE customer_id = 3";
            var overflowBefore = Convert.ToInt64(await db.ScalarAsync(OverflowCountSql), CultureInfo.InvariantCulture);
            for (var i = 0; i < 5; i++)
                await db.ScalarAsync(newSql);
            (Convert.ToInt64(await db.ScalarAsync(OverflowCountSql), CultureInfo.InvariantCulture) - overflowBefore)
                .Should().BeGreaterThanOrEqualTo(5, "a new statement's runs are counted in the overflow row");
            output.WriteLine("MySQL digest table full: the marker's detail and plan checks need its own digest and were not run.");
            return;
        }

        // The server's statistics are shared by every database on the test server, so the marker
        // is found by its own identity rather than by rank, then read back through the ref.
        var queryRef = await MarkerRefAsync(db, engine, marker);
        var detail = await session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest(queryRef), CancellationToken.None);
        detail.Data.Should().NotBeNull(detail.Unavailable?.Sentence);
        detail.Data!.Text.Should().Contain(marker);
        Convert.ToInt64(detail.Data.Stats["executions"], CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(5);
        detail.Data.StatColumns.Select(c => c.Key).Should().BeEquivalentTo(detail.Data.Stats.Keys);
        if (engine == BifrostDbProvider.SqlServer)
        {
            // H-11: an ad hoc batch has no text dbid, so the detail named no database while the
            // list, which falls back to the plan's dbid, did.
            detail.Data.Stats["database"].Should().Be(await db.ScalarAsync("SELECT DB_NAME()"));
        }

        var planRef = detail.Data.Plans.Should().NotBeEmpty().And.Subject.First().PlanRef;
        var plan = await session.Provider.QueryStats.StoredPlanAsync(session, planRef, CancellationToken.None);
        plan.Status.Should().Be(DbaStatus.Ok, plan.Unavailable?.Sentence);
        PlanFixtures.Nodes(plan.Data!.Plan).Should().Contain(n => n.Object != null && (n.Object.Table == "orders" || (n.Object.Index ?? "").StartsWith("ix_orders_customer", StringComparison.Ordinal)),
            "the plan reads orders: {0}", Outline(plan.Data.Plan));
    }

    [Fact]
    public async Task Query_Store_ranks_this_databases_queries_and_lists_each_plan_with_a_runtime_series()
    {
        SkipUnlessConfigured(BifrostDbProvider.SqlServer);
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-query-store");
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET QUERY_STORE = ON");
        await db.ExecuteAsync("ALTER DATABASE CURRENT SET QUERY_STORE (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL)");
        var marker = "dba_qs_" + Guid.NewGuid().ToString("N")[..12];
        for (var i = 0; i < 40; i++)
            await db.ScalarAsync($"SELECT COUNT(*) AS {marker} FROM orders WHERE customer_id = 5");
        var session = await db.SessionAsync();
        session.Capabilities.Has(DbaCapabilityFlags.QueryStoreOn).Should().BeTrue();

        var top = await session.Provider.QueryStats.TopQueriesAsync(session, Request("querystore", "executions"), CancellationToken.None);

        top.Data.Should().NotBeNull(top.Unavailable?.Sentence);
        top.Data!.Source.Should().Be("querystore");
        var row = top.Data.Rows.Should().Contain(r => r.TextPreview.Contains(marker)).Subject;
        Convert.ToInt64(row.Values["executions"], CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(40);
        top.Data.Rows.Select(r => Convert.ToDouble(r.Values["executions"], CultureInfo.InvariantCulture)).Should().BeInDescendingOrder();

        var detail = await session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest(row.QueryRef), CancellationToken.None);
        detail.Data!.Plans.Should().NotBeEmpty();
        detail.Data.RuntimeSeries.Should().NotBeNull().And.Contain(s => s.Points.Count > 0 && s.Metric == "avgDurationMs");
        var plan = await session.Provider.QueryStats.StoredPlanAsync(session, detail.Data.Plans[0].PlanRef, CancellationToken.None);
        plan.Data!.Plan.Root.Operator.Should().Be("SELECT");
    }

    [Fact]
    public async Task A_query_ref_from_another_kind_or_tampered_is_refused()
    {
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.Sqlite, "dba-query-ref");
        var session = await db.SessionAsync();
        var detail = () => session.Provider.QueryStats.QueryDetailAsync(session, new DbaQueryDetailRequest("mq:" + new string('A', 2000)), CancellationToken.None);
        await detail.Should().ThrowAsync<ArgumentException>().WithMessage(QueryRef.InvalidMessage);
        var plan = () => session.Provider.QueryStats.StoredPlanAsync(session, QueryRef.Make(QueryRef.MsCachePlan, "00", "0", "0"), CancellationToken.None);
        await plan.Should().ThrowAsync<ArgumentException>().WithMessage(QueryRef.InvalidMessage);
    }

    private static string Outline(DbaPlan plan) =>
        string.Join(" | ", PlanFixtures.Nodes(plan).Select(n => $"{n.Operator}[{n.Object?.Schema}.{n.Object?.Table}/{n.Object?.Index}]"));

    private static DbaTopQueriesRequest Request(string source, string order) =>
        new(source, order, PerExecution: false, Window: null, Limit: DbaTopQueriesRequest.MaxLimit, RecordingId: null);

    private static async Task<bool> DigestTableFullAsync(DbaTestDb db) =>
        Convert.ToInt64(await db.ScalarAsync(
            "SELECT COUNT(*) FROM performance_schema.events_statements_summary_by_digest WHERE DIGEST IS NULL"),
            CultureInfo.InvariantCulture) > 0;

    /// <summary>The marker's server-side identity, read by the test itself, as the view's opaque ref.</summary>
    private static async Task<string> MarkerRefAsync(DbaTestDb db, BifrostDbProvider engine, string marker)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        var like = "%" + marker + "%";
        cmd.CommandText = engine switch
        {
            BifrostDbProvider.SqlServer => """
                SELECT TOP (1) CONVERT(varchar(200), qs.plan_handle, 2), qs.statement_start_offset, qs.statement_end_offset
                FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
                WHERE st.text LIKE @m AND st.text NOT LIKE '%dm_exec_query_stats%'
                ORDER BY qs.execution_count DESC
                """,
            BifrostDbProvider.PostgreSql => """
                SELECT queryid::text, dbid::bigint::text, userid::bigint::text FROM pg_stat_statements
                WHERE query LIKE @m AND query NOT LIKE '%pg_stat_statements%' ORDER BY calls DESC LIMIT 1
                """,
            _ => """
                SELECT COALESCE(SCHEMA_NAME, ''), DIGEST, '' FROM performance_schema.events_statements_summary_by_digest
                WHERE DIGEST_TEXT LIKE @m AND DIGEST_TEXT NOT LIKE '%events_statements_summary_by_digest%' ORDER BY COUNT_STAR DESC LIMIT 1
                """,
        };
        var p = cmd.CreateParameter();
        p.ParameterName = "@m";
        p.Value = like;
        cmd.Parameters.Add(p);
        await using var r = await cmd.ExecuteReaderAsync();
        (await r.ReadAsync()).Should().BeTrue($"the {engine} statistics hold the marker statement");
        string Part(int i) => Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;
        return engine switch
        {
            BifrostDbProvider.SqlServer => QueryRef.Make(QueryRef.MsCache, Part(0), Part(1), Part(2)),
            BifrostDbProvider.PostgreSql => QueryRef.Make(QueryRef.PgStatement, Part(0), Part(1), Part(2)),
            _ => QueryRef.Make(QueryRef.MyDigest, Part(0), Part(1)),
        };
    }
}
