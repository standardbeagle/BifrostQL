using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Schema;

/// <summary>
/// GitHub #80: the SQL Server schema read deadlocked with concurrent DDL because the catalog
/// views read system-table rows under shared locks, which CREATE and DROP TABLE take in the
/// opposite order. Every catalog view in <see cref="SqlServerSchemaReader.SchemaSql"/> is read
/// <c>WITH (NOLOCK)</c>; one added without it brings the deadlock back. The batch is parsed,
/// not grepped, so comments, line breaks and aliases cannot hide a reference.
/// SchemaReaderConcurrentDdlTests is the live proof against a server.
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
    public void Every_catalog_view_the_schema_read_queries_is_read_without_shared_locks()
    {
        var reads = CatalogReadsOf(SqlServerSchemaReader.SchemaSql);

        reads.Should().HaveCountGreaterThan(40, "the batch joins the catalog views in five statements");
        reads.Where(r => !r.NoLock).Select(r => r.Name).Should().BeEmpty();
    }

    [Fact]
    public void A_catalog_view_read_without_the_hint_is_found()
    {
        // Control for the scan: a reference on its own line, after a comment, with no alias.
        var reads = CatalogReadsOf("SELECT 1\n-- sys.objects WITH (NOLOCK)\nFROM sys.tables WITH (NOLOCK)\nINNER JOIN\n  sys.columns ON 1 = 1;");

        reads.Should().Equal(("tables", true), ("columns", false));
    }

    [Fact]
    public async Task A_read_aborted_by_a_dirty_scan_is_run_again_up_to_the_attempt_limit()
    {
        var attempts = 0;
        var waits = new List<int>();

        var result = await SqlServerSchemaReader.RetryAsync(
            () => ++attempts < SqlServerSchemaReader.MaxReadAttempts
                ? Task.FromException<string>(new TimeoutException("moved"))
                : Task.FromResult("read"),
            ex => ex is TimeoutException,
            n => { waits.Add(n); return Task.CompletedTask; });

        result.Should().Be("read");
        attempts.Should().Be(SqlServerSchemaReader.MaxReadAttempts);
        waits.Should().Equal(1, 2);
    }

    [Fact]
    public async Task A_read_that_keeps_aborting_fails_with_the_last_error_after_the_attempt_limit()
    {
        var attempts = 0;

        var read = () => SqlServerSchemaReader.RetryAsync<string>(
            () => Task.FromException<string>(new TimeoutException($"moved {++attempts}")),
            ex => ex is TimeoutException,
            _ => Task.CompletedTask);

        await read.Should().ThrowAsync<TimeoutException>().WithMessage($"moved {SqlServerSchemaReader.MaxReadAttempts}");
        attempts.Should().Be(SqlServerSchemaReader.MaxReadAttempts);
    }

    [Fact]
    public async Task Any_other_failure_is_not_retried()
    {
        var attempts = 0;

        var read = () => SqlServerSchemaReader.RetryAsync<string>(
            () => { attempts++; return Task.FromException<string>(new InvalidOperationException("deadlocked")); },
            ex => ex is TimeoutException,
            _ => Task.CompletedTask);

        await read.Should().ThrowAsync<InvalidOperationException>();
        attempts.Should().Be(1);
    }
}
