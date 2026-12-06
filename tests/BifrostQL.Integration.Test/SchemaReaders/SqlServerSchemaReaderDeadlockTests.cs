using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// The SQL Server schema read takes no shared catalog locks, so concurrent DDL no longer makes it
/// a deadlock victim (see <see cref="SchemaReaderConcurrentDdlTests"/>). Should a deadlock still
/// happen, it is not retried: the model load fails with an error an operator can act on, naming
/// the schema read and the concurrent DDL, with the driver's 1205 inside. The deadlock here is a
/// deterministic two-table one, so the test pins the error shape, not the catalog lock order.
/// </summary>
public sealed class SqlServerSchemaReaderDeadlockTests
{
    [SkippableFact]
    public async Task A_schema_read_chosen_as_deadlock_victim_fails_the_load_naming_the_read_and_the_DDL()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));

        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "reader deadlock");
        await using (var setup = new SqlConnection(db.ConnectionString))
        {
            await setup.OpenAsync();
            await using var cmd = new SqlCommand(
                "CREATE TABLE dbo.lock_a (v int); CREATE TABLE dbo.lock_b (v int); INSERT dbo.lock_a VALUES (0); INSERT dbo.lock_b VALUES (0);",
                setup);
            await cmd.ExecuteNonQueryAsync();
        }

        // The "schema read" locks b, then a; the other session locks a, then b. The read runs at
        // low deadlock priority, so it is always the victim.
        const string readSql = """
            SET DEADLOCK_PRIORITY LOW;
            BEGIN TRAN;
            UPDATE dbo.lock_b SET v = 1;
            WAITFOR DELAY '00:00:02';
            UPDATE dbo.lock_a SET v = 1;
            COMMIT;
            """;
        await using var readerConn = new SqlConnection(db.ConnectionString);
        await readerConn.OpenAsync();
        await using var otherConn = new SqlConnection(db.ConnectionString);
        await otherConn.OpenAsync();

        var read = new SqlServerSchemaReader(readSql).ReadSchemaAsync(readerConn);
        await Task.Delay(500);
        await using (var other = new SqlCommand(
            "BEGIN TRAN; UPDATE dbo.lock_a SET v = 2; WAITFOR DELAY '00:00:01'; UPDATE dbo.lock_b SET v = 2; COMMIT;", otherConn))
        {
            await other.ExecuteNonQueryAsync();
        }

        var thrown = await read.Invoking(t => t).Should().ThrowExactlyAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Be(SqlServerSchemaReader.DeadlockedReadMessage);
        thrown.Which.Message.Should().Contain("schema read").And.Contain("concurrent DDL");
        thrown.Which.InnerException.Should().BeOfType<SqlException>()
            .Which.Number.Should().Be(SqlServerSchemaReader.DeadlockVictimError);
    }
}
