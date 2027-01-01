using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Schema;

/// <summary>
/// No catalog view in <see cref="SqlServerSchemaReader.SchemaSql"/> is read <c>WITH (NOLOCK)</c>.
/// A dirty read scans a large system table in allocation order, and a row another session's
/// CREATE TABLE moves behind the scan is never read: a table nobody touched went missing from the
/// model (SqlServerSchemaReaderPageSplitTests is the live proof). The deadlock a locking read can
/// meet with DDL (GitHub #80) is retried instead. The batch is parsed, not grepped, so comments,
/// line breaks and aliases cannot hide a reference.
/// </summary>
public sealed class SqlServerSchemaSqlLockHintTests
{
    private sealed class CatalogReferences : TSqlFragmentVisitor
    {
        public List<(string Name, bool NoLock)> Found { get; } = new();

        public override void ExplicitVisit(NamedTableReference node)
        {
            var name = node.SchemaObject;
            if (string.Equals(name.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase))
                Found.Add((name.BaseIdentifier.Value, node.TableHints.Any(h => h.HintKind == TableHintKind.NoLock)));
            base.ExplicitVisit(node);
        }
    }

    private static List<(string Name, bool NoLock)> CatalogReadsOf(string sql)
    {
        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty();
        var visitor = new CatalogReferences();
        fragment.Accept(visitor);
        return visitor.Found;
    }

    [Fact]
    public void No_catalog_view_the_schema_read_queries_is_read_dirty()
    {
        var reads = CatalogReadsOf(SqlServerSchemaReader.SchemaSql);

        reads.Should().HaveCountGreaterThan(40, "the batch joins the catalog views in five statements");
        reads.Where(r => r.NoLock).Select(r => r.Name).Should().BeEmpty();
    }

    [Fact]
    public void The_login_grants_probe_reads_no_catalog_view_dirty_and_keeps_its_plan()
    {
        // Runs on the same connection right after the schema read, against the same churn.
        var reads = CatalogReadsOf(SqlServerSchemaReader.TableGrantsSql);

        reads.Select(r => r.Name).Distinct().Should().BeEquivalentTo("objects", "schemas", "triggers", "trigger_events");
        reads.Where(r => r.NoLock).Select(r => r.Name).Should().BeEmpty();
        KeepsPlanFixed(SqlServerSchemaReader.TableGrantsSql).Should().Equal(true);
    }

    [Fact]
    public void A_catalog_view_read_with_the_hint_is_found()
    {
        // Control for the scan: a reference on its own line, after a comment, with no alias.
        var reads = CatalogReadsOf("SELECT 1\n-- sys.objects WITH (NOLOCK)\nFROM sys.tables WITH (NOLOCK)\nINNER JOIN\n  sys.columns ON 1 = 1;");

        reads.Should().Equal(("tables", true), ("columns", false));
    }

    private static List<bool> KeepsPlanFixed(string sql)
    {
        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty();
        return ((TSqlScript)fragment).Batches.SelectMany(b => b.Statements).OfType<SelectStatement>()
            .Select(s => s.OptimizerHints.Any(h => h.HintKind == OptimizerHintKind.KeepFixedPlan))
            .ToList();
    }

    [Fact]
    public void Every_schema_read_statement_keeps_its_plan_when_the_catalog_statistics_change()
    {
        // Concurrent DDL rewrites the system tables, so their statistics go stale on every read:
        // without the hint each read recompiled and refreshed them synchronously, and reads that
        // overlapped a create-and-drop churn ran past the 30 s command timeout.
        var statements = KeepsPlanFixed(SqlServerSchemaReader.SchemaSql);

        statements.Should().HaveCount(5, "the batch is five SELECT statements");
        statements.Should().OnlyContain(kept => kept);
    }

    [Fact]
    public void A_statement_without_the_plan_hint_is_found()
    {
        KeepsPlanFixed("SELECT 1 OPTION (KEEPFIXED PLAN);\n-- OPTION (KEEPFIXED PLAN)\nSELECT 2;")
            .Should().Equal(true, false);
    }

    [Fact]
    public async Task A_read_chosen_as_deadlock_victim_is_run_again_while_the_backoff_allows()
    {
        var attempts = 0;
        var waits = new List<int>();

        var result = await SqlServerSchemaReader.RetryAsync(
            () => ++attempts < 8
                ? Task.FromException<string>(new TimeoutException("victim"))
                : Task.FromResult("read"),
            ex => ex is TimeoutException,
            n => { waits.Add(n); return Task.FromResult(true); });

        result.Should().Be("read");
        attempts.Should().Be(8);
        waits.Should().Equal(1, 2, 3, 4, 5, 6, 7);
    }

    [Fact]
    public async Task A_read_that_keeps_deadlocking_fails_with_the_last_error_once_the_backoff_gives_up()
    {
        var attempts = 0;

        var read = () => SqlServerSchemaReader.RetryAsync<string>(
            () => Task.FromException<string>(new TimeoutException($"victim {++attempts}")),
            ex => ex is TimeoutException,
            n => Task.FromResult(n < 3));

        await read.Should().ThrowAsync<TimeoutException>().WithMessage("victim 3");
        attempts.Should().Be(3);
    }

    [Theory]
    [InlineData(1, 0.0, 12.5)]
    [InlineData(1, 0.5, 25)]
    [InlineData(2, 0.5, 50)]
    [InlineData(6, 0.5, 800)]
    [InlineData(40, 0.999, 1199.2)]
    public void The_deadlock_backoff_doubles_to_a_ceiling_and_is_jittered(int failures, double jitter, double expectedMs)
    {
        SqlServerSchemaReader.DeadlockBackoff(failures, jitter).TotalMilliseconds.Should().BeApproximately(expectedMs, 0.01);
    }

    [Fact]
    public void A_deadlock_retry_budget_covers_many_attempts()
    {
        // Under nonstop create-and-drop churn a third to a half of the reads are victims; five
        // attempts ran out (SchemaReaderConcurrentDdlTests failed 6 of 6).
        var waits = Enumerable.Range(1, 20).Sum(n => SqlServerSchemaReader.DeadlockBackoff(n, 0.999).TotalMilliseconds);
        TimeSpan.FromMilliseconds(waits).Should().BeLessThan(SqlServerSchemaReader.DeadlockRetryBudget);
    }

    [Fact]
    public async Task Any_other_failure_is_not_retried()
    {
        var attempts = 0;

        var read = () => SqlServerSchemaReader.RetryAsync<string>(
            () => { attempts++; return Task.FromException<string>(new InvalidOperationException("syntax")); },
            ex => ex is TimeoutException,
            _ => Task.FromResult(true));

        await read.Should().ThrowAsync<InvalidOperationException>();
        attempts.Should().Be(1);
    }
}
