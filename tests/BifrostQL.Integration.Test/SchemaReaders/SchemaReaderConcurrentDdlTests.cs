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

    // On SQL Server a few create+drop reads take 1 to 11 s each, probably waiting for the server to
    // look for deadlocks: 150 reads took 20 to 50 s. The faults this case is for (a table without
    // its columns, a deadlocked read not run again) showed by read 6 in 10 of 10 runs. A release
    // tag's run still reads the full number.
    private static readonly int SqlServerDropReads = Environment.GetEnvironmentVariable("GITHUB_REF_TYPE") == "tag" ? Reads : 50;

    // Created-only tables stay until the database is dropped, and every read scans all of them:
    // an unbounded churn makes each read slower than the last. 150 was too few for SQL Server:
    // the churn finished before the reads overlapped it, and the reader that deadlocked passed
    // 6 of 6.
    private const int MaxCreatedTables = 600;

    /// <summary>
    /// On SQL Server a read that overlapped DDL was chosen as a deadlock victim (error 1205,
    /// GitHub issue #80): the catalog views read system-table rows under shared locks and
    /// resolve object names under schema-stability locks, and CREATE and DROP TABLE take the same
    /// two in the opposite order. The reader runs a deadlocked read again
    /// (SqlServerSchemaReaderDeadlockTests). It read every catalog view WITH (NOLOCK) for a
    /// while, which lost rows a page split moved behind the scan: the create-only SqlServer case
    /// failed about one run in ten with <c>anchor</c> missing (SqlServerSchemaReaderPageSplitTests).
    /// </summary>
    [SkippableTheory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    [InlineData(TestEngine.SqlServer)]
    public Task Reader_returns_a_consistent_schema_while_another_session_creates_and_drops_tables(TestEngine engine)
        => ReadWhileChurningAsync(engine, dropEach: true);

    [SkippableTheory]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    [InlineData(TestEngine.SqlServer)]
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
        var reads = dropEach && engine == TestEngine.SqlServer ? SqlServerDropReads : Reads;
        var failures = new List<string>();
        try
        {
            // Without drops the churn ends on its own; reading past that proves nothing more.
            for (var read = 0; read < reads && (dropEach || !churn.IsCompleted); read++)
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
