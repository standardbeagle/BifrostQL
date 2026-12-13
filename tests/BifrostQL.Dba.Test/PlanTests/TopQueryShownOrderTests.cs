using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Queries;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// The top-queries list is shown in the order of the numbers it shows. MySQL's digest table is
/// live and its filesort re-reads each row after sorting, so a statement that ran between the
/// sort and the fetch comes back with a newer count than it was sorted on (release CI:
/// executions {..., 11, 11, 11, 12, 9, ...}). <see cref="TopQueryShape.InShownOrder"/> re-sorts
/// the capped rows by the shown value; these rows are what that race hands it.
/// </summary>
public sealed class TopQueryShownOrderTests
{
    private static DbaQueryStat Row(string id, string key, object? value) =>
        new(id, "SELECT " + id, null, new Dictionary<string, object?> { [key] = value });

    [Fact]
    public void Rows_a_live_table_returned_out_of_order_are_shown_by_their_executions_with_ties_in_server_order()
    {
        // As the server returned them: "late" was sorted at 11 and read back at 12; the 48s and
        // the 11s arrive in the server's tie-break order (not alphabetical, so a sort by id fails).
        var rows = new[]
        {
            Row("a", "executions", 88L), Row("z48", "executions", 48L), Row("b48", "executions", 48L),
            Row("y11", "executions", 11L), Row("c11", "executions", 11L), Row("late", "executions", 12L),
            Row("d", "executions", 9L),
        };

        var shown = TopQueryShape.InShownOrder(rows, "executions");

        shown.Select(r => Convert.ToDouble(r.Values["executions"])).Should().BeInDescendingOrder();
        shown.Select(r => r.QueryRef).Should().Equal("a", "z48", "b48", "late", "y11", "c11", "d");
    }

    [Fact]
    public void A_per_execution_order_sorts_by_the_shown_average_under_the_engines_own_key_with_missing_values_last()
    {
        // MySQL shows rows examined for "reads"; per-execution values are what the row carries.
        // A digest with no executions has no average (null) and the server puts it last too.
        var rows = new[]
        {
            Row("none", "rowsExamined", null), Row("low", "rowsExamined", 2.5), Row("high", "rowsExamined", 40.125),
            Row("mid", "rowsExamined", 7.0),
        };

        var shown = TopQueryShape.InShownOrder(rows, "reads", new Dictionary<string, string> { ["reads"] = "rowsExamined" });

        shown.Select(r => r.QueryRef).Should().Equal("high", "mid", "low", "none");
    }
}
