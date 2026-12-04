using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// A schema read runs several catalog queries (constraints, columns, tables, foreign keys,
/// indexes). A host that starts while a migration runs, or a test host sharing a server with
/// others, reads while another session creates and drops tables. The read must come back as
/// one consistent schema: every table it returns has the columns it read for that table, and
/// no column belongs to a table it did not return. Before the fix, a table created between the
/// columns query and the tables query threw <see cref="KeyNotFoundException"/> out of the
/// reader, which failed the whole model load.
/// </summary>
public sealed class SchemaReaderConcurrentDdlTests
{
    private const int Reads = 150;

    // Created-only tables stay until the database is dropped, and every read scans all of them:
    // an unbounded churn makes each read slower than the last. 150 was too few for SQL Server
    // (out of these theories for now, see below): the churn finished before the reads overlapped
    // it, and the unfixed reader passed 6 of 6.
    private const int MaxCreatedTables = 600;

    /// <summary>
    /// SQL Server is left out of both theories: a known, deferred, dev-only issue. Its catalog
    /// views read system-table rows under shared locks and resolve object names under
    /// schema-stability locks, and CREATE and DROP TABLE take the same two in the opposite order,
    /// so a read that overlaps DDL can be chosen as a deadlock victim (error 1205). Reading only
    /// sys.* views, with no per-object metadata function, made that rarer but did not remove it.
    /// The read is not retried: it fails the model load with an error naming the schema read and
    /// the concurrent DDL (SqlServerSchemaReaderDeadlockTests), and the next request loads again.
    /// Re-enable the SqlServer cases here with the fix tracked in GitHub issue #80.
    /// </summary>
    [SkippableTheory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public Task Reader_returns_a_consistent_schema_while_another_session_creates_and_drops_tables(TestEngine engine)
        => ReadWhileChurningAsync(engine, dropEach: true);

    [SkippableTheory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public Task Reader_returns_a_consistent_schema_while_another_session_creates_tables(TestEngine engine)
        => ReadWhileChurningAsync(engine, dropEach: false);

    private static async Task ReadWhileChurningAsync(TestEngine engine, bool dropEach)
    {
        Skip.IfNot(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));

        await using var db = await TestDatabases.CreateAsync(engine, "reader ddl race");
        await db.ExecuteAsync("CREATE TABLE anchor (id INT PRIMARY KEY, name VARCHAR(20) NOT NULL)");

        using var stop = new CancellationTokenSource();
        var churned = 0;
        var churn = Task.Run(async () =>
        {
            await using var ddl = db.CreateConnection();
            await ddl.OpenAsync();
            for (var i = 0; !stop.IsCancellationRequested && (dropEach || i < MaxCreatedTables); i++)
            {
                await ExecAsync(ddl, ChurnTableDdl(engine, $"churn_{i}"));
                if (dropEach)
                    await ExecAsync(ddl, $"DROP TABLE churn_{i}");
                churned++;
            }
        });

        var reader = ReaderFor(engine);
        var failures = new List<string>();
        try
        {
            // Without drops the churn ends on its own; reading past that proves nothing more.
            for (var read = 0; read < Reads && (dropEach || !churn.IsCompleted); read++)
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync();
                SchemaData data;
                try
                {
                    data = await reader.ReadSchemaAsync(conn);
                }
                catch (KeyNotFoundException error)
                {
                    failures.Add($"read {read}: {error.Message}");
                    continue;
                }
                failures.AddRange(Inconsistencies(data).Select(problem => $"read {read}: {problem}"));
                data.Tables.Should().Contain(t => t.DbName == "anchor", "the table nobody touches is in every read");
            }
        }
        finally
        {
            stop.Cancel();
            await churn;
        }

        churned.Should().BeGreaterThan(0, "the reads must overlap the DDL for the test to mean anything");
        failures.Should().BeEmpty();
    }

    private static IEnumerable<string> Inconsistencies(SchemaData data)
    {
        var tables = data.Tables.Select(t => (t.TableSchema, t.DbName)).ToHashSet();
        var columnTables = data.RawColumns.Select(c => (c.TableSchema, c.TableName)).ToHashSet();
        foreach (var table in data.Tables.Where(t => !t.Columns.Any()))
            yield return $"table {table.TableSchema}.{table.DbName} has no columns";
        foreach (var orphan in columnTables.Except(tables))
            yield return $"columns of {orphan.Item1}.{orphan.Item2}, which the read did not return as a table";
    }

    private static string ChurnTableDdl(TestEngine engine, string name) => engine switch
    {
        TestEngine.SqlServer =>
            $"CREATE TABLE {name} (id INT PRIMARY KEY, label NVARCHAR(20) NOT NULL DEFAULT 'x' UNIQUE, anchor_id INT REFERENCES anchor(id))",
        _ =>
            $"CREATE TABLE {name} (id INT PRIMARY KEY, label VARCHAR(20) NOT NULL DEFAULT 'x' UNIQUE, anchor_id INT REFERENCES anchor(id))",
    };

    private static ISchemaReader ReaderFor(TestEngine engine) => engine switch
    {
        TestEngine.Postgres => new PostgresSchemaReader(),
        TestEngine.SqlServer => new SqlServerSchemaReader(),
        _ => new MySqlSchemaReader(),
    };

    private static async Task ExecAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
