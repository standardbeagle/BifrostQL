using BifrostQL.Dba.IndexHealth;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Dba.Test.IndexHealthTests;

/// <summary>
/// The file reader that stands in for dbstat. Its page accounting must close exactly: every page
/// of the file is either a b-tree page reached from a root in sqlite_master (page 1 included),
/// an overflow page counted from a cell, or on the freelist.
/// </summary>
public sealed class SqliteBTreeReaderTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"dba-btree-{Guid.NewGuid():N}.db");

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ConnectionString);
        conn.Open();
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static List<(string Name, long Root)> Roots(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, rootpage FROM sqlite_master WHERE rootpage > 0";
        using var r = cmd.ExecuteReader();
        var roots = new List<(string, long)> { ("sqlite_master", 1) };
        while (r.Read())
            roots.Add((r.GetString(0), r.GetInt64(1)));
        return roots;
    }

    private void Seed(bool scrambled)
    {
        using var conn = Open();
        Exec(conn, "CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT NOT NULL, body BLOB); CREATE INDEX ix_items_code ON items (code);");
        Exec(conn, "BEGIN");
        // Keys arrive in scrambled order, so index leaves split and land out of key order.
        for (var i = 0; i < 4000; i++)
        {
            var key = scrambled ? (i * 7919L) % 4000 : i;
            Exec(conn, $"INSERT INTO items (code, body) VALUES ('code-{key:D6}-{new string('x', 40)}', {(i % 500 == 0 ? "zeroblob(20000)" : "NULL")})");
        }
        Exec(conn, "COMMIT");
        Exec(conn, "DELETE FROM items WHERE id % 9 = 0");
    }

    private static async Task<Dictionary<string, SqliteIndexHealth.PageMeasure>> MeasureAsync(SqliteBTreeReader reader, IEnumerable<(string Name, long Root)> roots)
    {
        var measures = new Dictionary<string, SqliteIndexHealth.PageMeasure>();
        foreach (var (name, root) in roots)
        {
            var m = new SqliteIndexHealth.PageMeasure();
            await reader.WalkAsync(root, m, CancellationToken.None);
            measures[name] = m;
        }
        return measures;
    }

    [Fact]
    public async Task Every_page_is_a_tree_page_an_overflow_page_or_free()
    {
        Seed(scrambled: true);
        using var conn = Open();
        var pageCount = Scalar(conn, "PRAGMA page_count");
        var free = Scalar(conn, "PRAGMA freelist_count");

        using var reader = (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None))!;
        reader.PageCount.Should().Be(pageCount);
        var measures = await MeasureAsync(reader, Roots(conn));

        measures.Values.Sum(m => m.Pages).Should().Be(pageCount - free);
        measures["items"].Pages.Should().BeGreaterThan(measures["ix_items_code"].Pages, "the table holds the 20 kB blobs as overflow pages");
        measures.Values.Should().OnlyContain(m => m.Used > 0 && m.Used <= m.Measured);
    }

    [Fact]
    public async Task Scrambled_inserts_fragment_the_index_and_vacuum_puts_its_leaves_back_in_order()
    {
        Seed(scrambled: true);
        using (var reader = (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None))!)
        using (var conn = Open())
        {
            var before = (await MeasureAsync(reader, Roots(conn).Where(r => r.Name == "ix_items_code")))["ix_items_code"];
            before.FragmentationPct.Should().BeGreaterThan(30);
            (100.0 * before.Used / before.Measured).Should().BeLessThan(90, "split pages are left part empty");
        }

        using (var conn = Open())
            Exec(conn, "VACUUM");
        using (var reader = (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None))!)
        using (var conn = Open())
        {
            var after = (await MeasureAsync(reader, Roots(conn).Where(r => r.Name == "ix_items_code")))["ix_items_code"];
            after.FragmentationPct.Should().BeLessThan(5);
        }
    }

    [Fact]
    public async Task A_root_outside_the_file_or_not_a_btree_is_refused_not_followed()
    {
        Seed(scrambled: false);
        using var reader = (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None))!;
        await FluentActions.Awaiting(() => reader.WalkAsync(reader.PageCount + 5, new SqliteIndexHealth.PageMeasure(), CancellationToken.None))
            .Should().ThrowAsync<InvalidDataException>();
        await FluentActions.Awaiting(() => reader.WalkAsync(0, new SqliteIndexHealth.PageMeasure(), CancellationToken.None))
            .Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task A_file_that_is_not_sqlite_is_not_opened()
    {
        await File.WriteAllTextAsync(_file, new string('z', 4096));
        (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None)).Should().BeNull();
        (await SqliteBTreeReader.TryOpenAsync("", CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(4061, true, 0)]
    [InlineData(4062, true, 1)]
    [InlineData(20000, true, 4)]
    [InlineData(1002, false, 0)]
    [InlineData(1003, false, 1)]
    public async Task Overflow_pages_follow_the_file_format_payload_rule(long payload, bool tableLeaf, long expected)
    {
        Seed(scrambled: false);
        using var reader = (await SqliteBTreeReader.TryOpenAsync(_file, CancellationToken.None))!;
        reader.Usable.Should().Be(4096);
        reader.OverflowPages(payload, tableLeaf).Should().Be(expected);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-journal", _file + "-wal", _file + "-shm" })
            if (File.Exists(f))
                File.Delete(f);
    }
}
