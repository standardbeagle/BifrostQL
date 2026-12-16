using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.QueryModel;

/// <summary>
/// The lock each dialect takes on a parent row a write references (the tenant foreign-key
/// check): the weakest that keeps the parent from being deleted or moved before the write
/// commits, so writes that reference one parent do not queue on it.
/// </summary>
public sealed class ReferenceLockClauseTests
{
    [Fact]
    public void Each_dialect_locks_a_referenced_parent_with_the_weakest_sound_lock()
    {
        PostgresDialect.Instance.ReferenceLockClause(keyColumnsOnly: true).Should().Be(" FOR KEY SHARE");
        PostgresDialect.Instance.ReferenceLockClause(keyColumnsOnly: false).Should().Be(" FOR SHARE");
        MySqlDialect.Instance.ReferenceLockClause(keyColumnsOnly: true).Should().Be(" FOR SHARE");
        SqlServerDialect.Instance.ReferenceLockTableHint.Should().Be(" WITH (UPDLOCK)", "SQL Server keeps its update lock");
        SqlServerDialect.Instance.ReferenceLockClause(keyColumnsOnly: true).Should().BeEmpty();
        SqliteDialect.Instance.ReferenceLockClause(keyColumnsOnly: false).Should().BeEmpty();
    }
}
