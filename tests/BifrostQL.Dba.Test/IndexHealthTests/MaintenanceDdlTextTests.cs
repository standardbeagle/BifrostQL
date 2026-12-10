using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Maintenance;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Dba.Test.IndexHealthTests;

/// <summary>
/// The maintenance renderers' text (spec 3.3, DdlTextAudit): golden statements per engine, and
/// hostile catalog names (<c>]</c>, <c>"</c>, <c>`</c>, <c>;</c>, a newline, <c>--</c>) that still
/// give one statement of the expected kind (ScriptDom for SQL Server) with every quote doubled.
/// </summary>
public sealed class MaintenanceDdlTextTests
{
    public static readonly TheoryData<string> HostileNames = new()
    {
        "plain",
        "a]b",
        "a\"b",
        "a`b",
        "x]; DROP TABLE t; --",
        "x\"; DROP TABLE t; --",
        "x`; DROP TABLE t; --",
        "line\nbreak -- comment",
        "/* c */ ]]",
    };

    private static readonly DbaDdlOptions NoOptions = new(null, null, null, null);

    private static TSqlStatement SingleStatement(string sql)
    {
        var parser = new TSql160Parser(true);
        var fragment = (TSqlScript)parser.Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty(sql);
        fragment.Batches.Should().ContainSingle(sql);
        fragment.Batches[0].Statements.Should().ContainSingle(sql);
        return fragment.Batches[0].Statements[0];
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void Sql_server_rebuild_reorganize_and_statistics_are_one_statement_of_their_kind_for_any_name(string name)
    {
        var index = new SqlServerMaintenanceDdl.Target(name, name, name, name, false, 3, false, true, null);
        var table = index with { Index = null, Partition = null, Database = null };
        var heap = index with { Heap = true };
        var options = new DbaDdlOptions(true, 80, "page", null);

        foreach (var (target, opts) in new[] { (index, options), (table, options), (index, NoOptions) })
        {
            SingleStatement(SqlServerMaintenanceDdl.Render(SqlServerDialect.Instance, "rebuild", target, opts, true).Sql!)
                .Should().BeOfType<AlterIndexStatement>().Which.AlterIndexType.Should().Be(AlterIndexType.Rebuild);
            SingleStatement(SqlServerMaintenanceDdl.Render(SqlServerDialect.Instance, "reorganize", target, opts, true).Sql!)
                .Should().BeOfType<AlterIndexStatement>().Which.AlterIndexType.Should().Be(AlterIndexType.Reorganize);
            SingleStatement(SqlServerMaintenanceDdl.Render(SqlServerDialect.Instance, "update-statistics", target, opts, true).Sql!)
                .Should().BeOfType<UpdateStatisticsStatement>();
        }
        SingleStatement(SqlServerMaintenanceDdl.Render(SqlServerDialect.Instance, "rebuild", heap, options, true).Sql!)
            .Should().BeOfType<AlterTableRebuildStatement>();
    }

    [Fact]
    public void Sql_server_golden_text()
    {
        var d = SqlServerDialect.Instance;
        var ix = new SqlServerMaintenanceDdl.Target(null, "dbo", "OrderLine", "IX_OrderLine_Order", false, null, false, true, 4096);

        SqlServerMaintenanceDdl.Render(d, "rebuild", ix, new DbaDdlOptions(null, 90, "page", null), true).Sql
            .Should().Be("ALTER INDEX [IX_OrderLine_Order] ON [dbo].[OrderLine] REBUILD WITH (ONLINE = ON, FILLFACTOR = 90, DATA_COMPRESSION = PAGE)");
        var offline = SqlServerMaintenanceDdl.Render(d, "rebuild", ix, NoOptions, false);
        offline.Sql.Should().Be("ALTER INDEX [IX_OrderLine_Order] ON [dbo].[OrderLine] REBUILD");
        offline.Warnings.Should().Equal([SqlServerMaintenanceDdl.OfflineWarning], "an edition without online rebuilds runs offline, said so");
        SqlServerMaintenanceDdl.Render(d, "rebuild", ix with { Partition = 3, Database = "Sales" }, new DbaDdlOptions(false, 90, null, null), true).Sql
            .Should().Be("ALTER INDEX [IX_OrderLine_Order] ON [Sales].[dbo].[OrderLine] REBUILD PARTITION = 3", "fill factor is refused on one partition");
        SqlServerMaintenanceDdl.Render(d, "reorganize", ix with { Partition = 2 }, NoOptions, true).Sql
            .Should().Be("ALTER INDEX [IX_OrderLine_Order] ON [dbo].[OrderLine] REORGANIZE PARTITION = 2");
        SqlServerMaintenanceDdl.Render(d, "update-statistics", ix, NoOptions, true).Sql
            .Should().Be("UPDATE STATISTICS [dbo].[OrderLine] [IX_OrderLine_Order]");
        var heap = SqlServerMaintenanceDdl.Render(d, "reorganize", ix with { Heap = true }, NoOptions, true);
        heap.Sql.Should().BeNull();
        heap.Refusal.Should().Be(SqlServerMaintenanceDdl.HeapReorganize);
        SqlServerMaintenanceDdl.Render(d, "reorganize", ix with { Disabled = true }, NoOptions, true).Refusal
            .Should().Be(SqlServerMaintenanceDdl.DisabledReorganize);
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void Postgres_text_quotes_every_name_with_doubled_quotes(string name)
    {
        var t = new PostgresMaintenanceDdl.Target(name, name, name, false, true, null, false);
        var q = "\"" + name.Replace("\"", "\"\"") + "\"";

        PostgresMaintenanceDdl.Render(PostgresDialect.Instance, "reindex", t, true).Sql.Should().Be($"REINDEX INDEX CONCURRENTLY {q}.{q}");
        PostgresMaintenanceDdl.Render(PostgresDialect.Instance, "reindex", t with { Index = null }, false).Sql.Should().Be($"REINDEX TABLE {q}.{q}");
        PostgresMaintenanceDdl.Render(PostgresDialect.Instance, "vacuum", t, true).Sql.Should().Be($"VACUUM (ANALYZE) {q}.{q}");
        PostgresMaintenanceDdl.Render(PostgresDialect.Instance, "analyze", t, true).Sql.Should().Be($"ANALYZE {q}.{q}");
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void MySql_text_quotes_every_name_with_doubled_backticks(string name)
    {
        var t = new MySqlMaintenanceDdl.Target(name, name, null);
        var q = "`" + name.Replace("`", "``") + "`";

        MySqlMaintenanceDdl.Render(MySqlDialect.Instance, "optimize", t).Should().Be($"OPTIMIZE TABLE {q}.{q}");
        MySqlMaintenanceDdl.Render(MySqlDialect.Instance, "analyze", t).Should().Be($"ANALYZE TABLE {q}.{q}");
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void Sqlite_text_quotes_every_name_with_doubled_quotes(string name)
    {
        var t = new SqliteMaintenanceDdl.Target(name, name, name);
        var q = "\"" + name.Replace("\"", "\"\"") + "\"";

        SqliteMaintenanceDdl.Render(SqliteDialect.Instance, "reindex", t).Should().Be($"REINDEX {q}.{q}");
        SqliteMaintenanceDdl.Render(SqliteDialect.Instance, "analyze", t).Should().Be($"ANALYZE {q}.{q}");
        SqliteMaintenanceDdl.Render(SqliteDialect.Instance, "vacuum", t).Should().Be($"VACUUM {q}");
    }
}
