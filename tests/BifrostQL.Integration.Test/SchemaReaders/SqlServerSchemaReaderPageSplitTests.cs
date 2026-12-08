using System.Text;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// A schema read must return every table that existed, untouched, for the whole read, whatever
/// other sessions create meanwhile. Read <c>WITH (NOLOCK)</c>, SQL Server scans a large system
/// table in allocation order, and a row that a page split moves behind the scan is never read:
/// a table nobody touched vanished from the model (SchemaReaderConcurrentDdlTests saw
/// <c>anchor</c> missing about one run in ten). Here the catalog is large (many tables with
/// several columns, so the system tables span many pages) and several sessions create tables
/// with random object ids, which split pages throughout, while the reader reads again and
/// again. Every read must hold every stable table with all its columns.
/// </summary>
public sealed class SqlServerSchemaReaderPageSplitTests
{
    private const int StableTables = 1200;
    private const int ColumnsPerTable = 8;
    private const int Creators = 3;
    private const int TablesPerRead = 25;
    private const int Reads = 40;

    private readonly ITestOutputHelper _output;

    public SqlServerSchemaReaderPageSplitTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Every_read_returns_every_table_nobody_touched_while_other_sessions_create_tables()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));

        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "reader page splits");
        await using (var setup = new SqlConnection(db.ConnectionString))
        {
            await setup.OpenAsync();
            var sql = new StringBuilder();
            for (var start = 0; start < StableTables; start += 100)
            {
                sql.Clear();
                for (var t = start; t < Math.Min(StableTables, start + 100); t++)
                    sql.Append(CreateTableSql($"stable_{t}"));
                await using var create = new SqlCommand(sql.ToString(), setup) { CommandTimeout = 120 };
                await create.ExecuteNonQueryAsync();
            }
        }

        // Each read releases one round of creates and starts at once, so every read overlaps
        // Creators x TablesPerRead CREATE TABLEs. Ungated, the creators ran far ahead: a locking
        // read waits for their row locks, and one read saw all 9000 creates finish.
        using var stop = new CancellationTokenSource();
        using var rounds = new SemaphoreSlim(0);
        var created = 0;
        var creators = Enumerable.Range(0, Creators).Select(creator => Task.Run(async () =>
        {
            await using var ddl = new SqlConnection(db.ConnectionString);
            await ddl.OpenAsync();
            for (var round = 0; ; round++)
            {
                try { await rounds.WaitAsync(stop.Token); }
                catch (OperationCanceledException) { return; }
                for (var i = 0; i < TablesPerRead; i++)
                {
                    await using var create = new SqlCommand(CreateTableSql($"added_{creator}_{round}_{i}"), ddl);
                    await create.ExecuteNonQueryAsync();
                    Interlocked.Increment(ref created);
                }
            }
        })).ToArray();
        var creating = Task.WhenAll(creators);

        var reader = new SqlServerSchemaReader();
        var reads = 0;
        var torn = new List<string>();
        try
        {
            while (reads < Reads && !creating.IsCompleted)
            {
                rounds.Release(Creators);
                await using var conn = new SqlConnection(db.ConnectionString);
                await conn.OpenAsync();
                var data = await reader.ReadSchemaAsync(conn);
                reads++;
                var columnsByTable = data.Tables.ToDictionary(t => t.DbName, t => t.Columns.Count());
                var missing = Enumerable.Range(0, StableTables).Select(t => $"stable_{t}")
                    .Where(t => !columnsByTable.TryGetValue(t, out var n) || n != ColumnsPerTable)
                    .ToList();
                if (missing.Count > 0)
                    torn.Add($"read {reads}: {missing.Count} stable tables missing or short, e.g. {string.Join(", ", missing.Take(3))}");
            }
        }
        finally
        {
            stop.Cancel();
            await creating;
        }

        _output.WriteLine($"reads {reads}, tables created during the reads {created}, torn reads {torn.Count}");
        reads.Should().Be(Reads, "a creator that failed ends the reads early");
        created.Should().BeGreaterThan(0, "the reads must overlap the DDL for the test to mean anything");
        torn.Should().BeEmpty();
    }

    private static string CreateTableSql(string name) =>
        $"CREATE TABLE {name} ({string.Join(", ", Enumerable.Range(0, ColumnsPerTable).Select(c => $"c{c} INT{(c == 0 ? " PRIMARY KEY" : "")}"))});\n";
}
