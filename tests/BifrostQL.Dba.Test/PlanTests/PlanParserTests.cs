using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Plans;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The four plan parsers over real captures of the standard DBA fixture (spec 4, slice C): the
/// join <see cref="PlanFixtures.JoinStatement"/> estimated and actual, and the unindexed filter.
/// Each fact pins the operator count, the root operator, a named index on a leaf, that self
/// costs add up to the whole, and actual rows on actual plans. Malformed text is the caller's
/// error, never a crash.
/// </summary>
public sealed class PlanParserTests
{
    private static DbaPlanNode Leaf(DbaPlan plan, Func<DbaPlanNode, bool> match) =>
        PlanFixtures.Nodes(plan).Single(n => n.Children.Count == 0 && match(n));

    // ---- SQL Server ---------------------------------------------------------------------------

    [Fact]
    public void Showplan_estimated_join_is_seven_operators_with_a_seek_on_the_customer_index()
    {
        var plan = ShowplanXmlParser.Parse(PlanFixtures.Read("mssql", "estimated.xml"));

        PlanFixtures.Nodes(plan).Should().HaveCount(7);
        plan.Root.Operator.Should().Be("SELECT");
        // SQL Server sorts the 40 orders before the customer join: the outer loop reads the one
        // customer, the inner side sorts the seek-plus-lookup of that customer's orders.
        var join = plan.Root.Children.Single();
        join.Operator.Should().Be("Nested Loops");
        join.Children.Select(c => c.Operator).Should().Equal("Clustered Index Seek", "Sort");
        join.Children[0].Object!.Table.Should().Be("customers");
        plan.IsActual.Should().BeFalse();
        var seek = Leaf(plan, n => n.Operator == "Index Seek");
        seek.Object!.Table.Should().Be("orders");
        seek.Object.Index.Should().Be("ix_orders_customer");
        seek.Object.Schema.Should().Be("dbo");
        seek.Predicates.Should().Contain(p => p.Kind == "seek" && p.Text.Contains("customer_id", StringComparison.Ordinal));
        Leaf(plan, n => n.LogicalOperator == "Key Lookup").Object!.Table.Should().Be("orders");
        PlanFixtures.CostsSumToWhole(plan);
        PlanFixtures.Nodes(plan).Should().OnlyContain(n => n.ActualRows == null);
    }

    [Fact]
    public void Showplan_actual_join_carries_actual_rows_per_operator()
    {
        var plan = ShowplanXmlParser.Parse(PlanFixtures.Read("mssql", "actual.xml"));

        plan.IsActual.Should().BeTrue();
        PlanFixtures.Nodes(plan).Should().HaveCount(7);
        var seek = Leaf(plan, n => n.Operator == "Index Seek");
        seek.Object!.Index.Should().Be("ix_orders_customer");
        seek.ActualRows.Should().Be(40);
        seek.ActualExecutions.Should().Be(1);
        PlanFixtures.Nodes(plan).Skip(1).Should().OnlyContain(n => n.ActualRows != null);
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void Showplan_of_an_unindexed_filter_scans_and_hints_the_missing_index()
    {
        var plan = ShowplanXmlParser.Parse(PlanFixtures.Read("mssql", "unindexed.xml"));

        PlanFixtures.Nodes(plan).Should().HaveCount(2);
        plan.Root.Children.Single().Operator.Should().Be("Clustered Index Scan");
        var hint = plan.MissingIndexes.Should().ContainSingle().Subject;
        hint.Table.Table.Should().Be("orders");
        hint.EqualityColumns.Should().Equal("status");
        hint.InequalityColumns.Should().Equal("total");
        hint.Impact.Should().BeGreaterThan(10);
        PlanFixtures.CostsSumToWhole(plan);
    }

    // ---- PostgreSQL ---------------------------------------------------------------------------

    [Fact]
    public void Postgres_estimated_join_sorts_a_nested_loop_over_a_bitmap_scan_of_a_customer_index()
    {
        var plan = PostgresPlanParser.Parse(PlanFixtures.Read("pg", "estimated.json"));

        PlanFixtures.Nodes(plan).Should().HaveCount(5);
        plan.Root.Operator.Should().Be("Sort");
        plan.IsActual.Should().BeFalse();
        var bitmap = Leaf(plan, n => n.Operator == "Bitmap Index Scan");
        bitmap.Object!.Index.Should().StartWith("ix_orders_customer");
        bitmap.Predicates.Should().Contain(p => p.Kind == "index-cond" && p.Text.Contains("customer_id", StringComparison.Ordinal));
        Leaf(plan, n => n.Operator == "Index Scan").Object!.Table.Should().Be("customers");
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void Postgres_actual_join_multiplies_rows_by_loops_and_keeps_buffers()
    {
        var plan = PostgresPlanParser.Parse(PlanFixtures.Read("pg", "actual.json"));

        plan.IsActual.Should().BeTrue();
        PlanFixtures.Nodes(plan).Should().HaveCount(5);
        PlanFixtures.Nodes(plan).Should().OnlyContain(n => n.ActualRows != null && n.ActualExecutions != null);
        plan.Root.ActualRows.Should().Be(40);
        plan.Root.Properties.Should().ContainKey("Execution time (ms)");
        Leaf(plan, n => n.Operator == "Bitmap Index Scan").Properties.Should().ContainKey("Shared Hit Blocks");
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void Postgres_unindexed_filter_is_a_seq_scan_of_orders()
    {
        var plan = PostgresPlanParser.Parse(PlanFixtures.Read("pg", "unindexed.json"));

        PlanFixtures.Nodes(plan).Should().ContainSingle();
        plan.Root.Operator.Should().Be("Seq Scan");
        plan.Root.Object!.Table.Should().Be("orders");
        plan.Root.SelfCostPct.Should().Be(100);
    }

    // ---- MySQL --------------------------------------------------------------------------------

    [Fact]
    public void MySql_json_join_is_a_query_block_sorting_a_nested_loop_with_an_index_lookup()
    {
        var plan = MySqlPlanParser.ParseJson(PlanFixtures.Read("mysql", "estimated.json"));

        PlanFixtures.Nodes(plan).Should().HaveCount(5);
        plan.Root.Operator.Should().Be("Query block #1");
        plan.Root.Children.Single().Operator.Should().Be("Sort (filesort)");
        var lookup = Leaf(plan, n => n.Object?.Table == "o");
        lookup.Operator.Should().Be("Index lookup");
        lookup.Object!.Index.Should().Be("ix_orders_customer");
        lookup.EstimatedRows.Should().Be(40);
        Leaf(plan, n => n.Object?.Table == "c").Operator.Should().Be("Constant row lookup");
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void MySql_analyze_tree_keeps_actual_rows_and_the_index_of_the_lookup()
    {
        var plan = MySqlPlanParser.ParseTree(PlanFixtures.Read("mysql", "actual.txt"));

        plan.IsActual.Should().BeTrue();
        PlanFixtures.Nodes(plan).Should().HaveCount(2);
        plan.Root.Operator.Should().Be("Sort");
        plan.Root.Predicates.Should().ContainSingle().Which.Text.Should().Be("o.total DESC");
        var lookup = plan.Root.Children.Single();
        lookup.Operator.Should().Be("Index lookup");
        lookup.Object!.Table.Should().Be("o");
        lookup.Object.Index.Should().Be("ix_orders_customer");
        lookup.ActualRows.Should().Be(40);
        lookup.ActualExecutions.Should().Be(1);
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void MySql_unindexed_filter_is_a_full_table_scan_with_its_condition()
    {
        var plan = MySqlPlanParser.ParseJson(PlanFixtures.Read("mysql", "unindexed.json"));

        PlanFixtures.Nodes(plan).Should().HaveCount(2);
        var scan = plan.Root.Children.Single();
        scan.Operator.Should().Be("Full table scan");
        scan.Object!.Table.Should().Be("orders");
        scan.Warnings.Should().Contain("Full table scan");
        scan.Predicates.Should().Contain(p => p.Kind == "filter" && p.Text.Contains("shipped", StringComparison.Ordinal));
        PlanFixtures.CostsSumToWhole(plan);
    }

    [Fact]
    public void MySql_tree_nests_by_indent_and_reads_loops_and_never_executed()
    {
        const string tree = """
            -> Nested loop inner join  (cost=45.5 rows=40) (actual time=0.1..0.9 rows=40 loops=1)
                -> Filter: (o.`status` = 'paid')  (cost=14 rows=13) (actual time=0.05..0.2 rows=13 loops=1)
                    -> Index lookup on o using ix_orders_customer (customer_id=7)  (cost=14 rows=40) (actual time=0.04..0.1 rows=40 loops=1)
                -> Single-row index lookup on c using PRIMARY (id=o.customer_id)  (cost=0.25 rows=1) (actual time=0.01..0.01 rows=1 loops=13)
                -> Table scan on t  (never executed)
            """;
        var plan = MySqlPlanParser.ParseTree(tree);

        plan.Root.Operator.Should().Be("Nested loop inner join");
        plan.Root.Children.Select(c => c.Operator).Should().Equal("Filter", "Single-row index lookup", "Table scan");
        plan.Root.Children[0].Children.Single().Object!.Index.Should().Be("ix_orders_customer");
        var single = plan.Root.Children[1];
        single.ActualRows.Should().Be(13);
        single.ActualExecutions.Should().Be(13);
        plan.Root.Children[2].ActualExecutions.Should().Be(0);
        plan.Root.Children[2].Warnings.Should().Contain("Never executed");
    }

    // ---- SQLite -------------------------------------------------------------------------------

    [Fact]
    public void Sqlite_eqp_join_searches_the_customer_index_with_no_cost_model()
    {
        var plan = SqlitePlanParser.Parse(SqlitePlanParser.ReadRaw(PlanFixtures.Read("sqlite", "estimated.eqp")));

        PlanFixtures.Nodes(plan).Should().HaveCount(4);
        plan.Root.Operator.Should().Be("QUERY PLAN");
        plan.HasCostModel.Should().BeFalse();
        PlanFixtures.Nodes(plan).Should().OnlyContain(n => n.SelfCostPct == null && n.EstimatedSubtreeCost == null);
        var search = Leaf(plan, n => n.Object?.Index?.StartsWith("ix_orders_customer", StringComparison.Ordinal) == true);
        search.Operator.Should().Be("SEARCH (index)");
        search.Object!.Table.Should().Be("o");
        search.Predicates.Should().ContainSingle(p => p.Kind == "seek" && p.Text == "customer_id=?");
        Leaf(plan, n => n.Object?.Table == "c").Object!.Index.Should().Be("PRIMARY KEY");
        Leaf(plan, n => n.Operator == "USE TEMP B-TREE").Warnings.Should().Contain("Sorts in a temporary B-tree");
    }

    [Fact]
    public void Sqlite_eqp_nests_by_parent_id_and_reads_covering_indexes()
    {
        var plan = SqlitePlanParser.Parse(
        [
            new SqliteEqpRow(2, 0, "CO-ROUTINE sub"),
            new SqliteEqpRow(5, 2, "SEARCH orders USING COVERING INDEX ix_orders_customer_status (customer_id=? AND status>?)"),
            new SqliteEqpRow(9, 0, "SCAN sub"),
        ]);

        plan.Root.Children.Select(c => c.Operator).Should().Equal("CO-ROUTINE sub", "SCAN");
        var covering = plan.Root.Children[0].Children.Single();
        covering.Operator.Should().Be("SEARCH (covering index)");
        covering.Object!.Index.Should().Be("ix_orders_customer_status");
        covering.Predicates.Single().Text.Should().Be("customer_id=? AND status>?");
    }

    // ---- malformed input ----------------------------------------------------------------------

    [Theory]
    [InlineData("showplan", "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"><Batch")]
    [InlineData("showplan", "<other/>")]
    [InlineData("showplan", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\">&e;</ShowPlanXML>")]
    [InlineData("pg", "[{\"Plan\": {\"Node Type\": ")]
    [InlineData("pg", "[]")]
    [InlineData("pg", "{\"NotAPlan\": 1}")]
    [InlineData("mysql-json", "{\"query_block\": [")]
    [InlineData("mysql-json", "{}")]
    [InlineData("mysql-tree", "no arrows here")]
    [InlineData("sqlite", "1|x|SCAN t")]
    public void Malformed_plan_text_is_a_client_caused_refusal_not_a_crash(string format, string text)
    {
        Action parse = format switch
        {
            "showplan" => () => ShowplanXmlParser.Parse(text),
            "pg" => () => PostgresPlanParser.Parse(text),
            "mysql-json" => () => MySqlPlanParser.ParseJson(text),
            "mysql-tree" => () => MySqlPlanParser.ParseTree(text),
            _ => () => SqlitePlanParser.ReadRaw(text),
        };

        parse.Should().Throw<DbaPlanParseException>().Which.Should().BeAssignableTo<ArgumentException>();
    }
}
