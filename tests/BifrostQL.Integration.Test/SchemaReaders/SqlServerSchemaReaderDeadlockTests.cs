using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// The SQL Server schema read runs under READ COMMITTED (a dirty read loses rows, see
/// <see cref="SqlServerSchemaReaderPageSplitTests"/>), so a read overlapping a CREATE or DROP
/// TABLE can be chosen as the deadlock victim (error 1205, GitHub #80). SQL Server rolls the read
/// back whole, so the reader runs it again and the model loads. The deadlock here is a
/// deterministic two-table one, so the test pins the retry, not the catalog lock order.
/// </summary>
public sealed class SqlServerSchemaReaderDeadlockTests
{
    [SkippableFact]
    public async Task A_schema_read_chosen_as_deadlock_victim_is_run_again_and_returns_the_schema()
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

        // The "schema read" locks b, then a, then reads the catalog; the other session locks a,
        // then b. The read runs at low deadlock priority, so its first attempt is always the
        // victim; the second runs alone.
        var readSql = """
            SET DEADLOCK_PRIORITY LOW;
            BEGIN TRAN;
            UPDATE dbo.lock_b SET v = 1;
            WAITFOR DELAY '00:00:02';
            UPDATE dbo.lock_a SET v = 1;
            COMMIT;
            """ + SqlServerSchemaReader.SchemaSql;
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

        var schema = await read;
        schema.Tables.Select(t => t.DbName).Should().BeEquivalentTo("lock_a", "lock_b");
        await using var check = new SqlCommand("SELECT v FROM dbo.lock_a", otherConn);
        ((int)(await check.ExecuteScalarAsync())!).Should().Be(1, "the retried read ran after the other session committed");
    }

    [SkippableFact]
    public async Task A_grants_probe_chosen_as_deadlock_victim_is_run_again_and_returns_the_grants()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));

        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "grants deadlock");
        await using (var setup = new SqlConnection(db.ConnectionString))
        {
            await setup.OpenAsync();
            await using var cmd = new SqlCommand(
                "CREATE TABLE dbo.lock_a (v int); CREATE TABLE dbo.lock_b (v int); INSERT dbo.lock_a VALUES (0); INSERT dbo.lock_b VALUES (0);",
                setup);
            await cmd.ExecuteNonQueryAsync();
        }

        // As above, but in front of the grants probe: before the retry the victim's 1205 left
        // every table's grants unknown.
        var grantsSql = """
            SET DEADLOCK_PRIORITY LOW;
            BEGIN TRAN;
            UPDATE dbo.lock_b SET v = 1;
            WAITFOR DELAY '00:00:02';
            UPDATE dbo.lock_a SET v = 1;
            COMMIT;
            """ + SqlServerSchemaReader.TableGrantsSql;
        await using var readerConn = new SqlConnection(db.ConnectionString);
        await readerConn.OpenAsync();
        await using var otherConn = new SqlConnection(db.ConnectionString);
        await otherConn.OpenAsync();

        var probe = new SqlServerSchemaReader(SqlServerSchemaReader.SchemaSql, grantsSql)
            .ReadTableGrantsAsync(readerConn, Array.Empty<BifrostQL.Core.Model.IDbTable>());
        await Task.Delay(500);
        await using (var other = new SqlCommand(
            "BEGIN TRAN; UPDATE dbo.lock_a SET v = 2; WAITFOR DELAY '00:00:01'; UPDATE dbo.lock_b SET v = 2; COMMIT;", otherConn))
        {
            await other.ExecuteNonQueryAsync();
        }

        var grants = await probe;
        grants.Select(g => g.TableName).Should().BeEquivalentTo("lock_a", "lock_b");
        await using var check = new SqlCommand("SELECT v FROM dbo.lock_a", otherConn);
        ((int)(await check.ExecuteScalarAsync())!).Should().Be(1, "the retried probe ran after the other session committed");
    }
}
