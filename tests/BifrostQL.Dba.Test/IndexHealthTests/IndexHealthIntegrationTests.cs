using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.IndexHealth;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Dba.Test.IndexHealthTests;

/// <summary>
/// Index health and maintenance against the standard DBA fixture on every engine (spec 4, slice
/// B): the seeded duplicate, prefix and overlap indexes are each named; the written-but-never-read
/// index is unused and the read one is not; each engine measures (or estimates, said so) what it
/// can; a maintenance preview applies; and a login that cannot write is refused at preview and at
/// apply.
/// </summary>
public sealed class IndexHealthIntegrationTests
{
    private static readonly IReadOnlySet<string> All = new HashSet<string>(DbaIndexHealthRequest.Parts);

    private static void SkipUnlessConfigured(BifrostDbProvider engine) =>
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));

    private static Task<DbaIndexHealthResponse> AnalyzeAsync(DbaSession session, DbaScanMode mode, DbaNodeRef? scope = null) =>
        session.Provider.IndexHealth.AnalyzeAsync(session, new DbaIndexHealthRequest(scope, mode, All), CancellationToken.None);

    private static DbaRow Row(DbaSection<DbaRowSet> section, string index) =>
        (section.Data ?? throw new InvalidOperationException($"section {section.Status}: {section.Unavailable?.Code} {section.Unavailable?.Sentence}")).Rows.Should().ContainSingle(r => (string?)r.Values["index"] == index, $"{index} is listed").Which;

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_seeded_duplicate_prefix_and_overlap_indexes_are_each_reported_by_name(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-index-overlap");
        var session = await db.SessionAsync();

        var health = await AnalyzeAsync(session, DbaScanMode.Quick);

        health.Overlap.Status.Should().Be(DbaStatus.Ok);
        var groups = health.Overlap.Data!;
        groups.Should().Contain(g => g.Kind == IndexOverlap.ExactDuplicate
            && g.IndexNames.Contains("ix_orders_customer") && g.IndexNames.Contains("ix_orders_customer_dup"));
        groups.Should().Contain(g => g.Kind == IndexOverlap.LeftPrefix
            && g.IndexNames[0] == "ix_orders_customer" && g.IndexNames[1] == "ix_orders_customer_status");
        groups.Should().Contain(g => g.Kind == IndexOverlap.IncludeOverlap
            && g.IndexNames.Contains("ix_lines_order_qty") && g.IndexNames.Contains("ix_lines_order_price"));
        groups.Should().NotContain(g => g.IndexNames.Contains("ix_customers_email"), "the email index overlaps nothing");
        groups.SelectMany(g => g.Indexes).Should().OnlyContain(r => r.Kind == DbaNodeKinds.Index || r.Kind == DbaNodeKinds.Table);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_written_never_read_index_is_unused_and_the_read_one_is_not(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-index-usage");
        var session = await db.SessionAsync();

        if (engine == BifrostDbProvider.Sqlite)
        {
            // SQLite keeps no counters; without a recorded workload the section says so.
            var lite = await AnalyzeAsync(session, DbaScanMode.Quick);
            lite.Usage.Status.Should().Be(DbaStatus.Unavailable);
            lite.Usage.Unavailable!.Code.Should().Be(DbaReasonCode.NotApplicable);
            lite.Usage.Unavailable.Sentence.Should().Be(SqliteIndexHealth.NoUsageSentence);
            return;
        }

        await ReadThroughStatusIndexAsync(db);

        DbaIndexHealthResponse health = null!;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            health = await AnalyzeAsync(session, DbaScanMode.Quick);
            health.Usage.Status.Should().NotBe(DbaStatus.Unavailable, health.Usage.Unavailable?.Sentence);
            var email = Row(health.Usage, "ix_customers_email");
            var status = Row(health.Usage, "ix_orders_customer_status");
            if (email.Values["unused"] is true && Convert.ToInt64(status.Values["reads"]) > 0)
                break;
            await Task.Delay(500); // Postgres flushes another backend's counters on its own clock
        }

        var emailRow = Row(health.Usage, "ix_customers_email");
        emailRow.Values["unused"].Should().Be(true, "the seed wrote customers and nothing read the email index");
        ((string)emailRow.Values["badges"]!).Should().StartWith("unused");
        Convert.ToInt64(emailRow.Values["writes"]).Should().BePositive();

        var statusRow = Row(health.Usage, "ix_orders_customer_status");
        Convert.ToInt64(statusRow.Values["reads"]).Should().BePositive();
        statusRow.Values["unused"].Should().Be(false);

        PrimaryKey(health.Usage, "customers").Values["unused"].Should().Be(false, "a primary key is never called unused");
        // PostgreSQL keeps statistics across clean restarts, so only an explicit reset dates them;
        // a database never reset has no start and the host says none rather than guess.
        if (engine == BifrostDbProvider.PostgreSql)
            health.CountersSince.Should().BeNull("pg_stat_database.stats_reset is null until the first reset");
        else
            health.CountersSince.Should().NotBeNull("the server start time is readable");
    }

    private static DbaRow PrimaryKey(DbaSection<DbaRowSet> section, string table) =>
        section.Data!.Rows.Should().ContainSingle(r => ((string)r.Values["table"]!).EndsWith("." + table, StringComparison.Ordinal)
            && ((string)r.Values["badges"]!).Contains("primary key", StringComparison.Ordinal)).Which;

    /// <summary>Reads orders through ix_orders_customer_status (a hint where the engine has one).</summary>
    private static async Task ReadThroughStatusIndexAsync(DbaTestDb db)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        async Task Run(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        switch (db.Engine)
        {
            case BifrostDbProvider.SqlServer:
                for (var i = 0; i < 3; i++)
                    await Run("SELECT COUNT(*) FROM orders WITH (INDEX(ix_orders_customer_status)) WHERE customer_id = 7 AND status = N'open'");
                break;
            case BifrostDbProvider.MySql:
                for (var i = 0; i < 3; i++)
                    await Run("SELECT COUNT(*) FROM orders FORCE INDEX (ix_orders_customer_status) WHERE customer_id = 7 AND status = 'open'");
                break;
            default:
                // Postgres has no hints: drop the alternatives for this transaction, then flush the counters.
                await Run("BEGIN; DROP INDEX ix_orders_customer; DROP INDEX ix_orders_customer_dup; SET LOCAL enable_seqscan = off; " +
                          "SELECT COUNT(*) FROM orders WHERE customer_id = 7 AND status = 'open'; ROLLBACK");
                await Run("SELECT pg_stat_force_next_flush()");
                await Run("SELECT 1");
                break;
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Each_engine_reports_size_and_what_it_can_measure_of_fragmentation_and_density(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-index-physical");
        var session = await db.SessionAsync();

        switch (engine)
        {
            case BifrostDbProvider.SqlServer:
            {
                var health = await AnalyzeAsync(session, DbaScanMode.Sampled);
                var pk = health.Physical.Data!.Rows.Single(r => (string)r.Values["table"]! == "dbo.fragmented" && r.Values["type"] is "CLUSTERED");
                Convert.ToDouble(pk.Values["fragmentationPct"]).Should().BeGreaterThan(30, "random GUIDs inserted row by row split pages");
                Convert.ToDouble(pk.Values["densityPct"]).Should().BeInRange(1, 100, "Sampled measures page density");
                pk.Values["basis"].Should().Be("measured");
                Convert.ToInt64(pk.Values["pages"]).Should().BePositive();

                var events = health.Physical.Data.Rows.Where(r => (string)r.Values["table"]! == "dbo.events").ToList();
                events.Should().HaveCount(3, "the partitioned table reports each partition");
                events.Should().OnlyContain(r => r.Ref!.Kind == DbaNodeKinds.Partition);
                break;
            }
            case BifrostDbProvider.Sqlite:
            {
                var health = await AnalyzeAsync(session, DbaScanMode.Quick);
                var orders = Row(health.Physical, "orders");
                Convert.ToDouble(orders.Values["densityPct"]).Should().BeInRange(1, 100);
                orders.Values["fragmentationPct"].Should().NotBeNull("a small file is read page by page even in Quick");
                Convert.ToDouble(Row(health.Physical, "ix_orders_customer").Values["densityPct"]).Should().BeInRange(1, 100);
                Convert.ToInt64(orders.Values["sizeBytes"]).Should().BePositive();
                break;
            }
            case BifrostDbProvider.PostgreSql:
            {
                var estimated = await AnalyzeAsync(session, DbaScanMode.Sampled);
                var row = Row(estimated.Physical, "ix_orders_customer");
                row.Values["basis"].Should().Be("estimated");
                Convert.ToDouble(row.Values["densityPct"]).Should().BeInRange(1, 100);
                estimated.Physical.Partial.Should().Contain(p => p.Code == DbaReasonCode.ExtensionMissing && p.Remedy == PostgresIndexHealth.PgStatTupleRemedy);
                estimated.Columns.Single(c => c.Key == "densityPct").Estimated.Should().BeTrue();

                await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pgstattuple");
                var measured = await AnalyzeAsync(await db.SessionAsync(), DbaScanMode.Sampled);
                var measuredRow = Row(measured.Physical, "ix_orders_customer");
                measuredRow.Values["basis"].Should().Be("measured");
                Convert.ToDouble(measuredRow.Values["densityPct"]).Should().BeInRange(1, 100);
                measuredRow.Values["fragmentationPct"].Should().NotBeNull();
                measured.Physical.Partial.Should().NotContain(p => p.Code == DbaReasonCode.ExtensionMissing);
                break;
            }
            default:
            {
                var health = await AnalyzeAsync(session, DbaScanMode.Quick);
                var row = Row(health.Physical, "ix_orders_customer");
                row.Values["basis"].Should().Be("estimated");
                row.Values["fragmentationPct"].Should().NotBeNull();
                Convert.ToInt64(PrimaryKey(health.Physical, "orders").Values["pages"]).Should().BePositive();
                health.Columns.Single(c => c.Key == "fragmentationPct").Estimated.Should().BeTrue();
                break;
            }
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_table_scope_lists_only_that_tables_indexes_and_a_stale_scope_is_a_lookup_miss(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-index-scope");
        var session = await db.SessionAsync();
        var all = await AnalyzeAsync(session, DbaScanMode.Quick);
        var lines = all.Overlap.Data!.First(g => g.IndexNames.Contains("ix_lines_order_qty")).Table;

        var scoped = await AnalyzeAsync(session, DbaScanMode.Quick, lines);
        scoped.Physical.Data!.Rows.Should().NotBeEmpty()
            .And.OnlyContain(r => ((string)r.Values["table"]!).EndsWith("order_lines", StringComparison.Ordinal));
        scoped.Overlap.Data.Should().ContainSingle(g => g.Kind == IndexOverlap.IncludeOverlap);

        await db.ExecuteAsync("DROP TABLE order_lines");
        var act = () => AnalyzeAsync(session, DbaScanMode.Quick, lines);
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Be(IndexHealthBase<IndexHealthScope>.MissingObjectMessage)
            .And.NotContain("order_lines");
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_maintenance_preview_applies(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-maintenance");
        var session = await db.SessionAsync();

        var (action, index, table) = engine switch
        {
            BifrostDbProvider.SqlServer => ("rebuild", (string?)null, "dbo.fragmented"),
            BifrostDbProvider.PostgreSql => ("reindex", "ix_orders_customer", "public.orders"),
            BifrostDbProvider.MySql => ("optimize", "ix_orders_customer", null),
            _ => ("reindex", "ix_orders_customer", null),
        };
        var health = await AnalyzeAsync(session, DbaScanMode.Sampled);
        var target = index is not null
            ? Row(health.Physical, index)
            : health.Physical.Data!.Rows.Single(r => (string)r.Values["table"]! == table && r.Values["type"] is "CLUSTERED");
        ((string)target.Values["actions"]!).Split(',').Should().Contain(action);

        var preview = await session.Provider.Ddl.RenderAsync(session,
            new DbaDdlPreviewRequest(action, [target.Ref!], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);
        preview.Status.Should().Be(DbaStatus.Ok, preview.Unavailable?.Sentence);
        var plan = preview.Data!;
        plan.CanApply.Should().BeTrue(plan.CannotApplyReason);
        plan.Statements.Should().ContainSingle();
        var expectedStart = engine switch
        {
            BifrostDbProvider.SqlServer => "ALTER INDEX [",
            BifrostDbProvider.PostgreSql => "REINDEX INDEX CONCURRENTLY \"public\".\"ix_orders_customer\"",
            BifrostDbProvider.MySql => "OPTIMIZE TABLE `",
            _ => "REINDEX \"main\".\"ix_orders_customer\"",
        };
        plan.Statements[0].Should().StartWith(expectedStart);

        var applied = await DbaDdlExecutor.ExecuteAsync(session.WithTimeout(300), plan, CancellationToken.None);
        applied.ElapsedMs.Should().BeGreaterThanOrEqualTo(0);

        if (engine == BifrostDbProvider.SqlServer)
        {
            var after = await AnalyzeAsync(session, DbaScanMode.Sampled, target.Ref);
            var pk = after.Physical.Data!.Rows.Single();
            Convert.ToDouble(pk.Values["fragmentationPct"]).Should().BeLessThan(5, "the rebuild laid the pages out in order");
        }
        if (engine == BifrostDbProvider.Sqlite)
        {
            var vacuum = await session.Provider.Ddl.RenderAsync(session,
                new DbaDdlPreviewRequest("vacuum", [new DbaNodeRef(DbaNodeKinds.Table, (string)target.Values["tableId"]!)], null,
                    new DbaDdlOptions(null, null, null, null)), CancellationToken.None);
            vacuum.Data!.Statements.Should().Equal("VACUUM \"main\"");
            vacuum.Data.RunsInTransaction.Should().BeFalse();
            await DbaDdlExecutor.ExecuteAsync(session, vacuum.Data, CancellationToken.None);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_maintenance_action_from_another_engine_is_explained_not_rendered(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-maintenance-foreign");
        var session = await db.SessionAsync();
        var health = await AnalyzeAsync(session, DbaScanMode.Quick);
        var target = Row(health.Physical, "ix_orders_customer").Ref!;
        var foreign = engine == BifrostDbProvider.SqlServer ? "vacuum" : "reorganize";

        var preview = await session.Provider.Ddl.RenderAsync(session,
            new DbaDdlPreviewRequest(foreign, [target], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);

        preview.Status.Should().Be(DbaStatus.Unavailable);
        preview.Unavailable!.Code.Should().Be(DbaReasonCode.NotApplicable);
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.Sqlite)]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    public async Task A_login_that_cannot_write_gets_can_apply_false_and_apply_is_refused(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-maintenance-lowpriv");
        var owner = await db.SessionAsync();
        var target = Row((await AnalyzeAsync(owner, DbaScanMode.Quick)).Physical, "ix_orders_customer").Ref!;
        var action = engine switch { BifrostDbProvider.SqlServer => "rebuild", _ => "reindex" };
        var role = (db.Name + "_lp").ToLowerInvariant();

        DbaSession session;
        string expectedReason;
        switch (engine)
        {
            case BifrostDbProvider.Sqlite:
            {
                var readOnly = new SqliteConnectionStringBuilder(db.ConnectionString) { Mode = SqliteOpenMode.ReadOnly }.ConnectionString;
                session = await new DbaSessionFactory(new DbaRecorderRegistry())
                    .CreateAsync(new object(), readOnly, engine, 60, false, CancellationToken.None);
                expectedReason = SqliteProbe.ReadOnlyReason;
                break;
            }
            case BifrostDbProvider.SqlServer:
            {
                await db.ExecuteAsync($"CREATE USER [{role}] WITHOUT LOGIN; GRANT VIEW DEFINITION TO [{role}]; GRANT SELECT TO [{role}]");
                var factory = new DbaSessionFactory(new DbaRecorderRegistry())
                {
                    AfterOpen = (conn, ct) => Exec(conn, $"EXECUTE AS USER = N'{role}'", ct),
                };
                // Unpooled: a pooled connection still impersonating cannot be reset (sp_reset_connection
                // puts it in the kill state), so the next open from the pool fails.
                var unpooled = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
                session = await factory.CreateAsync(new object(), unpooled, engine, 60, false, CancellationToken.None);
                expectedReason = Maintenance.SqlServerMaintenanceDdl.NoAlterReason;
                break;
            }
            default:
            {
                await db.ExecuteAsync($"DROP ROLE IF EXISTS \"{role}\"; CREATE ROLE \"{role}\" NOLOGIN; GRANT USAGE ON SCHEMA public TO \"{role}\"; GRANT SELECT ON ALL TABLES IN SCHEMA public TO \"{role}\"");
                var factory = new DbaSessionFactory(new DbaRecorderRegistry())
                {
                    AfterOpen = (conn, ct) => Exec(conn, $"SET ROLE \"{role}\"", ct),
                };
                session = await factory.CreateAsync(new object(), db.ConnectionString, engine, 60, false, CancellationToken.None);
                expectedReason = Maintenance.PostgresMaintenanceDdl.NotOwnerReason;
                break;
            }
        }

        try
        {
            var preview = await session.Provider.Ddl.RenderAsync(session,
                new DbaDdlPreviewRequest(action, [target], null, new DbaDdlOptions(null, null, null, null)), CancellationToken.None);

            preview.Data!.Statements.Should().ContainSingle("a login that cannot apply still sees the DDL to copy");
            preview.Data.CanApply.Should().BeFalse();
            preview.Data.CannotApplyReason.Should().Be(expectedReason);

            var apply = () => DbaDdlExecutor.ExecuteAsync(session, preview.Data, CancellationToken.None);
            (await apply.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Be(expectedReason);
        }
        finally
        {
            if (engine == BifrostDbProvider.PostgreSql)
                await db.ExecuteAsync($"REVOKE ALL ON ALL TABLES IN SCHEMA public FROM \"{role}\"; REVOKE USAGE ON SCHEMA public FROM \"{role}\"; DROP ROLE IF EXISTS \"{role}\"");
        }
    }

    private static async Task Exec(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
