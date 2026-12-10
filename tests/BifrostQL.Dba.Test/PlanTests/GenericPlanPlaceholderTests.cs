using BifrostQL.Dba.Plans;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.PlanTests;

/// <summary>
/// A pg_stat_statements text is explained with GENERIC_PLAN, and the extended protocol's Bind
/// must carry one value per <c>$n</c> (else "bind message supplies 0 parameters"). The count is
/// the highest placeholder in code, not one that sits in a literal, identifier or comment.
/// </summary>
public sealed class GenericPlanPlaceholderTests
{
    [Theory]
    [InlineData("SELECT 1", 0)]
    [InlineData("SELECT * FROM orders WHERE id = $1", 1)]
    [InlineData("SELECT * FROM orders WHERE id = $2 AND status = $1 LIMIT $3", 3)]
    [InlineData("SELECT $1, $12", 12)]
    [InlineData("SELECT '$5', \"col$9\" FROM t WHERE a = $1", 1)]
    [InlineData("SELECT 'it''s $4' WHERE a = $2 -- $7\n", 2)]
    [InlineData("SELECT /* $8 */ $1", 1)]
    [InlineData("SELECT $$ $6 $$, $body$ $9 $body$, $2", 2)]
    public void Counts_the_highest_placeholder_in_code(string statement, int expected) =>
        PostgresPlanner.PlaceholderCount(statement).Should().Be(expected);
}
