using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Advisor;

public sealed class SqlAccessAnalyzerTests
{
    private static readonly AdvisorTable Orders = AdvisorTables.Orders();
    private static readonly AdvisorTable Lines = AdvisorTables.Lines();
    private static readonly AdvisorTable[] Tables = [Orders, Lines];

    private static SqlAccessAnalyzer.TableAccess One(string sql, BifrostDbProvider engine = BifrostDbProvider.SqlServer, string table = "orders")
    {
        var accesses = SqlAccessAnalyzer.Analyze(sql, Tables, engine);
        return accesses.Should().ContainSingle(a => a.Table.Name == table).Subject;
    }

    [Fact]
    public void Equality_filter_sort_and_selected_columns_are_told_apart()
    {
        var a = One("SELECT id, total FROM dbo.orders WHERE customer_id = @p0 ORDER BY created_at DESC");

        a.Equality.Should().Equal("customer_id");
        a.Range.Should().BeEmpty();
        a.Order.Should().Equal(new DbaIndexKeyColumn("created_at", true));
        a.Referenced.Should().BeEquivalentTo(["id", "total", "customer_id", "created_at"]);
        a.SelectsAll.Should().BeFalse();
        a.IsWriteTarget.Should().BeFalse();
    }

    [Fact]
    public void Bifrost_generated_bracketed_sql_with_offset_fetch_is_read()
    {
        var a = One("SELECT [o].[total] AS [total], [o].[status] AS [status] FROM [dbo].[orders] AS [o] WHERE ([o].[customer_id] = @p0) AND [o].[created_at] >= @p1 ORDER BY [o].[id] OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY");

        a.Equality.Should().Equal("customer_id");
        a.Range.Should().Equal("created_at");
        a.Referenced.Should().Contain(["total", "status", "id"]);
    }

    [Fact]
    public void The_inner_side_of_a_join_is_sought_by_its_join_column_the_filtered_side_by_its_filter()
    {
        var accesses = SqlAccessAnalyzer.Analyze(
            "SELECT o.id, l.qty FROM orders o JOIN order_lines l ON l.order_id = o.id WHERE o.customer_id = 5",
            Tables, BifrostDbProvider.SqlServer);

        accesses.Single(a => a.Table.Name == "orders").Equality.Should().Equal("customer_id");
        accesses.Single(a => a.Table.Name == "order_lines").Equality.Should().Equal("order_id");
        accesses.Single(a => a.Table.Name == "order_lines").Referenced.Should().BeEquivalentTo(["order_id", "qty"]);
    }

    [Fact]
    public void Predicates_under_or_or_not_are_not_seek_keys_but_are_still_referenced()
    {
        var a = One("SELECT total FROM orders WHERE status = 'paid' OR total > 5");
        a.Equality.Should().BeEmpty();
        a.Range.Should().BeEmpty();
        a.Referenced.Should().Contain(["status", "total"]);

        var b = One("SELECT total FROM orders WHERE customer_id = 3 AND (status = 'paid' OR status = 'open')");
        b.Equality.Should().Equal("customer_id");

        var c = One("SELECT total FROM orders WHERE customer_id = 3 AND NOT (status = 'paid')");
        c.Equality.Should().Equal("customer_id");
    }

    [Fact]
    public void Postgres_statement_text_with_numbered_parameters_and_casts_is_read()
    {
        var a = One("""SELECT "total" FROM "dbo"."orders" WHERE "customer_id" = $1::int AND created_at >= $2::timestamp without time zone""",
            BifrostDbProvider.PostgreSql);
        a.Equality.Should().Equal("customer_id");
        a.Range.Should().Equal("created_at");
        a.Referenced.Should().NotContain("int").And.NotContain("timestamp");
    }

    [Fact]
    public void MySql_digest_text_with_backticks_and_question_marks_is_read()
    {
        var a = One("SELECT `id` , `total` FROM `orders` WHERE `status` = ? AND `customer_id` IN (...) LIMIT ?", BifrostDbProvider.MySql);
        a.Equality.Should().BeEquivalentTo(["status", "customer_id"]);
    }

    [Fact]
    public void A_write_marks_its_target_and_keeps_the_rows_it_locates()
    {
        var a = One("UPDATE orders SET status = @p WHERE id = @q");
        a.IsWriteTarget.Should().BeTrue();
        a.Equality.Should().Equal("id");

        var insert = One("INSERT INTO orders (customer_id, status, total, created_at) VALUES (1, 'open', 2, '2026-01-01')");
        insert.IsWriteTarget.Should().BeTrue();

        var delete = One("DELETE FROM orders WHERE created_at < '2020-01-01'");
        delete.IsWriteTarget.Should().BeTrue();
        delete.Range.Should().Equal("created_at");
    }

    [Fact]
    public void Select_star_reads_every_column_and_unknown_tables_are_skipped()
    {
        One("SELECT * FROM orders WHERE customer_id = 1").SelectsAll.Should().BeTrue();
        SqlAccessAnalyzer.Analyze("SELECT a FROM somewhere_else WHERE b = 1", Tables, BifrostDbProvider.SqlServer).Should().BeEmpty();
        SqlAccessAnalyzer.Analyze("SELECT name FROM sys.tables", Tables, BifrostDbProvider.SqlServer).Should().BeEmpty();
        // Same table name in another schema is another table.
        SqlAccessAnalyzer.Analyze("SELECT total FROM sales.orders WHERE customer_id = 1", Tables, BifrostDbProvider.SqlServer).Should().BeEmpty();
    }

    [Fact]
    public void An_unqualified_column_two_tables_have_is_not_guessed()
    {
        var accesses = SqlAccessAnalyzer.Analyze("SELECT o.total FROM orders o, order_lines l WHERE id = 7", Tables, BifrostDbProvider.SqlServer);
        accesses.Single(a => a.Table.Name == "orders").Equality.Should().BeEmpty();
    }

    [Fact]
    public void Text_inside_strings_and_comments_is_not_a_column()
    {
        var a = One("SELECT total /* customer_id = 1 */ FROM orders -- WHERE status = 2\n WHERE customer_id = 'status = 3'");
        a.Equality.Should().Equal("customer_id");
        a.Referenced.Should().NotContain("status");
    }

    [Fact]
    public void A_window_order_is_not_the_result_order()
    {
        var a = One("SELECT total, ROW_NUMBER() OVER (ORDER BY created_at) FROM orders WHERE customer_id = 2");
        a.Order.Should().BeEmpty();
        a.Referenced.Should().Contain("created_at");
    }
}
