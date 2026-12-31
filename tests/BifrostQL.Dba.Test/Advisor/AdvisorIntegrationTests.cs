using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace BifrostQL.Dba.Test.Advisor;

/// <summary>
/// Slice E on real engines (spec 4): level 1 from SQL Server's missing-index DMVs, level 2 from a
/// fixture workload on all four engines, preview → apply → the index exists and the engine's
/// own plan uses it, Postgres CONCURRENTLY outside a transaction and its cancel, and a
/// low-privilege login that still gets advice but cannot apply it.
/// </summary>
public sealed class AdvisorIntegrationTests(ITestOutputHelper output)
{
    /// <summary>The fixture's hot read: a day of paid orders, as the workload fixture runs it.</summary>
    private const string PaidDayQuery =
        "SELECT id, total, customer_id FROM orders WHERE status = 'paid' AND created_at >= '2025-12-31' AND created_at < '2026-01-01' ORDER BY created_at";

    [Fact]
    public async Task Level_1_on_sql_server_turns_the_missing_index_dmv_into_a_suggestion_on_that_column()
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(BifrostDbProvider.SqlServer), DbaTestDb.NotConfiguredReason(BifrostDbProvider.SqlServer));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-advisor-l1");
        // A join keeps the plan out of trivial optimization, which records no missing index.
        for (var i = 0; i < 10; i++)
            await db.ScalarAsync("SELECT c.region, SUM(o.total) FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.created_at >= '2025-12-30' AND o.created_at < '2025-12-31' GROUP BY c.region");
        var session = await db.SessionAsync();

        var section = await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(1, null, null, false, null), CancellationToken.None);

        section.Data.Should().NotBeNull(section.Unavailable?.Sentence);
        var s = section.Data!.Suggestions.Should().Contain(x => x.TableName.EndsWith("orders", StringComparison.Ordinal) && x.Basis == "engine").Subject;
        s.KeyColumns.Select(k => k.Column).Should().Contain("created_at");
        s.KeyColumns.Concat(s.IncludeColumns.Select(c => new DbaIndexKeyColumn(c, false))).Select(k => k.Column).Should().Contain("total");
        s.Level.Should().Be(1);
        // H-22: the start time is written as every other timestamp of the pane, not raw ISO.
        section.Data.Notes.Should().Contain(n => System.Text.RegularExpressions.Regex.IsMatch(n,
            @"since the server started \(\d{4}-\d{2}-\d{2} \d{2}:\d{2}\);"));
    }

    [Fact]
    public async Task Level_3_counts_a_statement_once_when_the_missing_index_dmv_records_the_same_seek()
    {
        // H-01: the statement's own read and SQL Server's missing-index entry for that read stood
        // side by side, so one statement's executions were counted twice and the covering set
        // carried a second "mi:" family for it.
        Assert.SkipUnless(DbaTestDb.IsConfigured(BifrostDbProvider.SqlServer), DbaTestDb.NotConfiguredReason(BifrostDbProvider.SqlServer));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-advisor-fold");
        const string query = "SELECT c.region, SUM(o.total) FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.created_at >= '2025-12-30' AND o.created_at < '2025-12-31' GROUP BY c.region";
        for (var i = 0; i < 10; i++)
            await db.ScalarAsync(query);
        var plain = await db.SessionAsync();
        // The control: level 1 alone lists the DMV's entry for orders under its own "mi:" family.
        var engineOnly = (await plain.Provider.AdvisorSource.SuggestAsync(plain, new DbaIndexSuggestionsRequest(1, null, null, false, null), CancellationToken.None)).Data!;
        engineOnly.Suggestions.SelectMany(s => s.Benefit.Queries).Should().Contain(q => q.StartsWith("mi:", StringComparison.Ordinal) && q.EndsWith("@orders", StringComparison.Ordinal));
        var session = WithWorkload(plain, new FixtureWorkload([new DbaWorkloadStatement("orders-region-day", query, 10, 10_000, 5_000, null)]));

        var result = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(3, null, null, true, null), CancellationToken.None)).Data!;

        var queries = result.Suggestions.SelectMany(s => s.Benefit.Queries).ToList();
        queries.Should().Contain("orders-region-day");
        queries.Should().NotContain(q => q.StartsWith("mi:", StringComparison.Ordinal) && q.EndsWith("@orders", StringComparison.Ordinal),
            "the DMV entry is that statement's own need, folded into it");
    }

    [Fact]
    public async Task Statements_of_another_database_on_the_server_do_not_steer_the_advice()
    {
        // The plan cache holds every database's statements, and a staging copy has the same table names.
        Assert.SkipUnless(DbaTestDb.IsConfigured(BifrostDbProvider.SqlServer), DbaTestDb.NotConfiguredReason(BifrostDbProvider.SqlServer));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.SqlServer, "dba-advisor-otherdb");
        var own = Convert.ToString(await db.ScalarAsync("SELECT DB_NAME()"), System.Globalization.CultureInfo.InvariantCulture)!;
        async Task<DbaIndexSuggestions> SuggestAsync(string? ranIn)
        {
            var session = WithWorkload(await db.SessionAsync(), new FixtureWorkload([new DbaWorkloadStatement("paid-day", PaidDayQuery, 1_000, 10_000, 5_000, ranIn)]));
            return (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None)).Data!;
        }

        (await SuggestAsync(own)).Suggestions.Should().NotBeEmpty("the statement ran here");
        (await SuggestAsync(null)).Suggestions.Should().NotBeEmpty("an unnamed database is taken as this one");
        var other = await SuggestAsync(own + "_staging");
        other.Suggestions.Should().BeEmpty("the statement ran in another database");
        other.Notes.Should().Contain("1 statement ran in another database on this server and was skipped.");
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Level_2_from_a_workload_keys_on_the_filter_covers_the_selected_columns_and_applies_to_an_index_the_plan_uses(BifrostDbProvider engine)
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-advisor-l2");
        var session = WithWorkload(await db.SessionAsync(), FixtureWorkload.Load("orders-read-mostly"));

        var section = await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None);

        var result = section.Data!;
        result.Summary!.ReadMostly.Should().BeTrue("inserts are 0.2% of the fixture workload");
        var paid = result.Suggestions.Should().ContainSingle(s => s.Benefit.Queries.Contains("orders-paid-day")).Subject;
        paid.KeyColumns.Select(k => k.Column).Should().StartWith(["status", "created_at"]);
        var covered = paid.KeyColumns.Select(k => k.Column).Concat(paid.IncludeColumns).ToList();
        covered.Should().Contain(["total", "customer_id"]);
        paid.KeyOnly.Should().BeFalse();
        result.Suggestions.Should().Contain(s => s.TableName.EndsWith("order_lines", StringComparison.Ordinal) && s.KeyColumns[0].Column == "sku");

        var plan = await PreviewAsync(session, paid);
        plan.CanApply.Should().BeTrue(plan.CannotApplyReason);
        plan.Statements.Should().ContainSingle().Which.Should().Contain(paid.IndexName);
        if (engine == BifrostDbProvider.PostgreSql)
            plan.RunsInTransaction.Should().BeFalse("CREATE INDEX CONCURRENTLY refuses a transaction block");

        await DbaDdlExecutor.ExecuteAsync(session, plan, CancellationToken.None);

        (await IndexExistsAsync(db, paid.IndexName)).Should().BeTrue();
        var explained = await ExplainAsync(db, PaidDayQuery);
        output.WriteLine(explained);
        explained.Should().Contain(paid.IndexName);
        if (engine == BifrostDbProvider.Sqlite)
            explained.Should().Contain("USING COVERING INDEX " + paid.IndexName);

        // Analysed again, the family is served and the advice moves on.
        var again = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None)).Data!;
        again.Suggestions.Should().NotContain(s => s.Benefit.Queries.Contains("orders-paid-day"));
        again.Summary!.StatementsAlreadyServed.Should().BeGreaterThan(0);
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Level_2_reads_a_real_recording_and_keys_on_its_filter(BifrostDbProvider engine)
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-advisor-rec");
        await using var registry = new DbaRecorderRegistry();
        var session = await new DbaSessionFactory(registry).CreateAsync(db, db.ConnectionString, db.Engine, 60, false, CancellationToken.None);
        var started = await registry.StartAsync(session, new DbaRecordingStartRequest(0, false, true, true, 100), CancellationToken.None);
        // total has no index: the filter the advisor must key on (and, on MySQL, a full scan the
        // statement history reports as no index used).
        // created_at is in no index either, so no index can cover the read: a table scan.
        const string query = "SELECT created_at FROM orders WHERE total = 500.5";

        DbaIndexSuggestion? found = null;
        DbaIndexSuggestions? last = null;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (found is null && DateTime.UtcNow < until)
        {
            for (var i = 0; i < 3; i++)
            {
                if (engine == BifrostDbProvider.Sqlite)
                    // SQLite has no server capture: bifrostui's console reports what it ran (slice D's sink).
                    registry.Report(new DbaWorkloadEvent("console", query, TimeSpan.FromMilliseconds(2), 1));
                else
                    await db.ScalarAsync(query);
            }
            registry.Poll(started.RecordingId, 0, 2000);
            last = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, started.RecordingId, false, null), CancellationToken.None)).Data;
            found = last?.Suggestions.FirstOrDefault(s => s.TableName.EndsWith("orders", StringComparison.Ordinal) && s.KeyColumns[0].Column == "total");
            if (found is null)
                await Task.Delay(500);
        }
        await registry.StopAsync(started.RecordingId);

        found.Should().NotBeNull($"the recording's statement gives a suggestion keyed on total (notes: {string.Join(" | ", last?.Notes ?? [])})");
        // One need, one suggestion: on SQL Server the plan's missing-index hint (which leaves out
        // created_at) confirms the statement's own read instead of adding a key-only twin.
        last!.Suggestions.Where(s => s.TableName.EndsWith("orders", StringComparison.Ordinal) && s.KeyColumns[0].Column == "total")
            .Should().ContainSingle("the statement has one read of orders seeking on total");
        found!.IncludeColumns.Should().Contain("created_at");
        if (engine == BifrostDbProvider.MySql)
            found.Rationale.Should().Contain(r => r.StartsWith("The engine ran it with no index", StringComparison.Ordinal),
                "MySQL's statement history says the scan used no index");
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Level_3_gives_a_small_covering_set_and_previews_dropping_what_it_supersedes(BifrostDbProvider engine)
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-advisor-l3");
        var session = WithWorkload(await db.SessionAsync(), FixtureWorkload.Load("orders-read-mostly"));

        var result = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(3, null, null, true, null), CancellationToken.None)).Data!;

        result.Suggestions.Should().HaveCountGreaterThanOrEqualTo(2).And.HaveCountLessThanOrEqualTo(3);
        result.Suggestions.Should().OnlyContain(s => s.Level == 3 && s.Cost.EstSizeBytes > 0);
        result.Summary!.TotalSizeBytes.Should().Be(result.Suggestions.Sum(s => s.Cost.EstSizeBytes));
        var byCustomer = result.Suggestions.Should().ContainSingle(s => s.KeyColumns[0].Column == "customer_id").Subject;
        // ix_orders_customer (customer_id) is a plain prefix of the covering index: it can go.
        result.DropCandidates.Should().Contain(d => d.IndexName == "ix_orders_customer" && d.SupersededBy == byCustomer.IndexName);

        var drop = result.DropCandidates.First(d => d.IndexName == "ix_orders_customer");
        var plan = (await session.Provider.Ddl.RenderAsync(session, new DbaDdlPreviewRequest("drop-index", [drop.Index], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None)).Data!;
        plan.Statements.Should().ContainSingle().Which.Should().Contain("ix_orders_customer").And.Contain("DROP INDEX");
    }

    [Fact]
    public async Task Postgres_concurrent_build_runs_outside_a_transaction_and_a_cancel_leaves_an_invalid_index_the_advisor_lists()
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(BifrostDbProvider.PostgreSql), DbaTestDb.NotConfiguredReason(BifrostDbProvider.PostgreSql));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.PostgreSql, "dba-advisor-cic");
        var session = WithWorkload(await db.SessionAsync(), FixtureWorkload.Load("orders-read-mostly"));
        var paid = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None))
            .Data!.Suggestions.Single(s => s.Benefit.Queries.Contains("orders-paid-day"));
        var plan = await PreviewAsync(session, paid);
        plan.RunsInTransaction.Should().BeFalse();
        plan.Statements.Single().Should().StartWith("CREATE INDEX CONCURRENTLY ");

        // An open writer: CONCURRENTLY commits its catalog entry, then waits for it, and the cancel lands there.
        await using var writer = (NpgsqlConnection)db.CreateConnection();
        await writer.OpenAsync();
        await using var tx = await writer.BeginTransactionAsync();
        await using (var touch = new NpgsqlCommand("UPDATE orders SET total = total WHERE id = 1", writer, tx))
            await touch.ExecuteNonQueryAsync();

        using var cts = new CancellationTokenSource();
        var apply = DbaDdlExecutor.ExecuteAsync(session, plan, cts.Token);
        var waited = await WaitUntilAsync(async () => await IndexExistsAsync(db, paid.IndexName), TimeSpan.FromSeconds(20));
        if (!waited || apply.IsCompleted)
        {
            await tx.RollbackAsync();
            await apply;
            Assert.SkipWhen(true, "The concurrent build finished before it could be cancelled.");
        }
        await cts.CancelAsync();
        // The cancel comes back as a result naming what the build left, not as a bare failure.
        var result = await apply;
        await tx.RollbackAsync();

        var valid = await db.ScalarAsync($"SELECT i.indisvalid FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname = '{paid.IndexName}'");
        valid.Should().Be(false, "a cancelled CONCURRENTLY build leaves its index INVALID");
        var after = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None)).Data!;
        var invalid = after.DropCandidates.Should().ContainSingle(d => d.IndexName == paid.IndexName && d.Reason == "invalid").Subject;
        result.LeftInvalid.Should().Be(invalid.Index, "apply names the INVALID index by the ref the drop takes");
        result.Messages.Should().Contain(m => m.Contains("was cancelled", StringComparison.Ordinal) && m.Contains(paid.IndexName + " INVALID", StringComparison.Ordinal));

        // The drop it offers previews and applies, and the index is gone.
        var drop = (await session.Provider.Ddl.RenderAsync(session, new DbaDdlPreviewRequest("drop-index", [result.LeftInvalid!], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None)).Data!;
        drop.Statements.Should().ContainSingle().Which.Should().Contain(paid.IndexName);
        await DbaDdlExecutor.ExecuteAsync(session, drop, CancellationToken.None);
        (await IndexExistsAsync(db, paid.IndexName)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_index_build_that_leaves_nothing_still_fails()
    {
        // Control for the leftover report: a concurrent build that fails before it creates anything
        // (its name is taken by an index on another table) is still the caller's failure.
        Assert.SkipUnless(DbaTestDb.IsConfigured(BifrostDbProvider.PostgreSql), DbaTestDb.NotConfiguredReason(BifrostDbProvider.PostgreSql));
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.PostgreSql, "dba-advisor-fail");
        var session = WithWorkload(await db.SessionAsync(), FixtureWorkload.Load("orders-read-mostly"));
        var paid = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None))
            .Data!.Suggestions.Single(s => s.Benefit.Queries.Contains("orders-paid-day"));
        var plan = await PreviewAsync(session, paid);
        plan.RunsInTransaction.Should().BeFalse();
        await db.ExecuteAsync($"CREATE INDEX \"{paid.IndexName}\" ON customers (name)");

        var act = async () => await DbaDdlExecutor.ExecuteAsync(session, plan, CancellationToken.None);

        await act.Should().ThrowAsync<PostgresException>();
    }

    [Theory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_read_only_login_gets_the_advice_and_a_preview_it_cannot_apply(BifrostDbProvider engine)
    {
        Assert.SkipUnless(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? "" : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-advisor-ro");
        var key = new object();
        await using var reader = await ReadOnlyLogin.CreateAsync(db, key);
        var session = WithWorkload(reader.Session, FixtureWorkload.Load("orders-read-mostly"));

        var result = (await session.Provider.AdvisorSource.SuggestAsync(session, new DbaIndexSuggestionsRequest(2, null, null, true, null), CancellationToken.None)).Data!;
        result.Summary!.ReadMostly.Should().BeTrue();
        var paid = result.Suggestions.Single(s => s.Benefit.Queries.Contains("orders-paid-day"));

        var plan = await PreviewAsync(session, paid);

        plan.CanApply.Should().BeFalse();
        plan.CannotApplyReason.Should().NotBeNullOrWhiteSpace();
        plan.Statements.Should().ContainSingle().Which.Should().Contain(paid.IndexName, "a read-only login can still read and copy the DDL");
        var act = async () => await DbaDdlExecutor.ExecuteAsync(session, plan, CancellationToken.None);
        await act.Should().ThrowAsync<Exception>();
        (await IndexExistsAsync(db, paid.IndexName)).Should().BeFalse();
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static DbaSession WithWorkload(DbaSession s, IDbaWorkloadSource workload) =>
        new(s.Provider, s.ConnectionString, s.Capabilities, s.ConnectionKey, s.CommandTimeoutSeconds, new DbaSessionServices(s.Plans, workload), s.AfterOpen);

    private static async Task<DbaDdlPlan> PreviewAsync(DbaSession session, DbaIndexSuggestion s)
    {
        var section = await session.Provider.Ddl.RenderAsync(session,
            new DbaDdlPreviewRequest("create-index", [s.Table], s.Id, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);
        return section.Data ?? throw new InvalidOperationException(section.Unavailable?.Sentence);
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan budget)
    {
        var until = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < until)
        {
            if (await condition())
                return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static async Task<bool> IndexExistsAsync(DbaTestDb db, string name)
    {
        var sql = db.Engine switch
        {
            BifrostDbProvider.SqlServer => $"SELECT COUNT(*) FROM sys.indexes WHERE name = '{name}'",
            BifrostDbProvider.PostgreSql => $"SELECT COUNT(*) FROM pg_class WHERE relname = '{name}' AND relkind = 'i'",
            BifrostDbProvider.MySql => $"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND index_name = '{name}'",
            _ => $"SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = '{name}'",
        };
        return Convert.ToInt64(await db.ScalarAsync(sql), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>The engine's own plan text for <paramref name="sql"/> (test-authored text only).</summary>
    private static async Task<string> ExplainAsync(DbaTestDb db, string sql)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        async Task<string> All(string text)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            do
            {
                while (await r.ReadAsync())
                    rows.Add(string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))));
            } while (await r.NextResultAsync());
            return string.Join("\n", rows);
        }
        switch (db.Engine)
        {
            case BifrostDbProvider.SqlServer:
                await All("SET SHOWPLAN_XML ON");
                try { return await All(sql); }
                finally { await All("SET SHOWPLAN_XML OFF"); }
            case BifrostDbProvider.PostgreSql:
                return await All("EXPLAIN " + sql);
            case BifrostDbProvider.MySql:
                return await All("EXPLAIN " + sql);
            default:
                return await All("EXPLAIN QUERY PLAN " + sql);
        }
    }

    /// <summary>A workload source that serves a JSON fixture from <c>Fixtures/workloads</c> (slice E owns them).</summary>
    private sealed class FixtureWorkload(IReadOnlyList<DbaWorkloadStatement> statements) : IDbaWorkloadSource
    {
        public static FixtureWorkload Load(string name, [CallerFilePath] string here = "")
        {
            var path = Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", "workloads", name + ".json");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var statements = doc.RootElement.GetProperty("statements").EnumerateArray()
                .Select(s => new DbaWorkloadStatement(
                    s.GetProperty("fingerprint").GetString()!,
                    s.GetProperty("text").GetString()!,
                    s.GetProperty("executions").GetInt64(),
                    s.GetProperty("totalDurationUs").GetInt64(),
                    s.GetProperty("logicalReads").GetInt64(),
                    null))
                .ToList();
            return new FixtureWorkload(statements);
        }

        public Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> GetWorkloadAsync(DbaSession session, string? recordingId, bool topQueries, CancellationToken ct) =>
            Task.FromResult(DbaSection<IReadOnlyList<DbaWorkloadStatement>>.Ok(statements));
    }
}
