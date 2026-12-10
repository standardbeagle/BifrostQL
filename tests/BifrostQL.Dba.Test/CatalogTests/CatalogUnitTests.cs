using BifrostQL.Core.Model;
using BifrostQL.Dba.Catalog;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Dba.Test.CatalogTests;

/// <summary>Slice A's pure parts: the space tree builder, partition labels, node ids, and the index definition text.</summary>
public sealed class CatalogUnitTests
{
    private static DbaNodeRef R(string kind, string id) => new(kind, id);

    [Fact]
    public void Space_builder_sums_bottom_up_orders_largest_first_and_cuts_at_depth_after_summing()
    {
        var b = new DbaSpaceBuilder("shop", DbaSpaceKinds.Database, null);
        b.Add([new("dbo", DbaSpaceKinds.Schema, null), new("orders", DbaSpaceKinds.Table, null), new("PK_orders", DbaSpaceKinds.Data, null)], 800, 600);
        b.Add([new("dbo", DbaSpaceKinds.Schema, null), new("orders", DbaSpaceKinds.Table, null), new("ix_orders_customer", DbaSpaceKinds.Index, null)], 200, 200);
        b.Add([new("dbo", DbaSpaceKinds.Schema, null), new("customers", DbaSpaceKinds.Table, null), new("PK_customers", DbaSpaceKinds.Data, null)], 100, 50);
        b.Add([new("audit", DbaSpaceKinds.Schema, null), new("log", DbaSpaceKinds.Table, null), new("PK_log", DbaSpaceKinds.Data, null)], 2000, 1000);

        var full = b.Build(4);
        full.ReservedBytes.Should().Be(3100);
        full.UsedBytes.Should().Be(1850);
        full.UnusedPct.Should().BeApproximately(40.3, 0.1);
        full.Children.Select(c => c.Name).Should().Equal("audit", "dbo");
        var dbo = full.Children[1];
        dbo.ReservedBytes.Should().Be(1100);
        dbo.Children.Select(c => c.Name).Should().Equal("orders", "customers");
        dbo.Children[0].Children.Select(c => (c.Name, c.ReservedBytes)).Should().Equal(("PK_orders", 800L), ("ix_orders_customer", 200L));

        var shallow = b.Build(1);
        shallow.ReservedBytes.Should().Be(3100, "a cut tree still totals every byte");
        shallow.Children.Should().HaveCount(2);
        shallow.Children.Should().OnlyContain(c => c.Children.Count == 0);
        shallow.Children[1].ReservedBytes.Should().Be(1100);
    }

    [Fact]
    public void Space_builder_keeps_same_named_children_of_different_kinds_apart()
    {
        var b = new DbaSpaceBuilder("t", DbaSpaceKinds.Table, null);
        b.Add([new("x", DbaSpaceKinds.Data, null)], 10, 10);
        b.Add([new("x", DbaSpaceKinds.Index, null)], 5, 5);
        b.Build(2).Children.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(1L, true, null, "1000", "1 · key < 1000")]
    [InlineData(2L, true, "1000", "2000", "2 · 1000 ≤ key < 2000")]
    [InlineData(3L, true, "2000", null, "3 · 2000 ≤ key")]
    [InlineData(2L, false, "1000", "2000", "2 · 1000 < key ≤ 2000")]
    [InlineData(1L, true, null, null, "1")]
    public void Sql_server_partition_names_read_as_ranges(long n, bool right, string? low, string? high, string expected) =>
        SqlServerCatalog.PartitionName(n, right, low, high).Should().Be(expected);

    [Theory]
    [InlineData("p1", "RANGE", "1000", "p1 · < 1000")]
    [InlineData("p3", "RANGE COLUMNS", "MAXVALUE", "p3 · the rest")]
    [InlineData("p2", "LIST", "3,4", "p2 · in (3,4)")]
    [InlineData("p0", "HASH", null, "p0")]
    public void MySql_partition_names_read_as_ranges(string name, string method, string? description, string expected) =>
        MySqlCatalog.PartitionName(name, method, description).Should().Be(expected);

    public static IEnumerable<object[]> NodeIds() =>
    [
        [BifrostDbProvider.SqlServer, DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', 5).Number('g', 1).Number('f', 3).Build()],
        [BifrostDbProvider.SqlServer, DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', 5).Number('s', 1).Number('o', 901578250).Build()],
        [BifrostDbProvider.SqlServer, DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', 5).Number('o', 901578250).Number('i', 1).Number('p', 3).Build()],
        [BifrostDbProvider.PostgreSql, DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', 16384).Number('t', 1663).Number('r', 24576).Build()],
        [BifrostDbProvider.PostgreSql, DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', 16384).Number('n', 2200).Build()],
        [BifrostDbProvider.PostgreSql, DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', 16384).Number('i', 4294967295).Build()],
        [BifrostDbProvider.MySql, DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', "shop").Name('t', "orders").Name('p', "p1").Build()],
        [BifrostDbProvider.MySql, DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('f', "innodb_system").Build()],
        [BifrostDbProvider.Sqlite, DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', "main").Name('t', "a\"b]`;--").Name('i', "ix").Build()],
    ];

    [Theory]
    [MemberData(nameof(NodeIds))]
    public void Every_node_id_shape_the_catalogs_issue_round_trips(BifrostDbProvider engine, string id) =>
        DbaNodeRefCodec.Parse(id, engine).ToString().Should().Be(id);

    [Fact]
    public void Sql_server_index_definition_with_hostile_names_parses_as_one_create_index_with_its_include_list()
    {
        var session = SqlServerSession();
        var ddl = SqlServerCatalog.IndexDdl(session, "s]; DROP TABLE x;--", "t\"[", "ix]evil", "NONCLUSTERED", true, false, false,
            [("a]b", false), ("c", true)], ["d--e", "f;g"], null);

        var parser = new TSql160Parser(false);
        var fragment = (TSqlScript)parser.Parse(new StringReader(ddl), out var errors);
        errors.Should().BeEmpty();
        var statement = fragment.Batches.SelectMany(b => b.Statements).Should().ContainSingle().Which.Should().BeOfType<CreateIndexStatement>().Subject;
        statement.Name.Value.Should().Be("ix]evil");
        statement.Unique.Should().BeTrue();
        statement.Columns.Select(c => c.Column.MultiPartIdentifier.Identifiers.Last().Value).Should().Equal("a]b", "c");
        statement.IncludeColumns.Select(c => c.MultiPartIdentifier.Identifiers.Last().Value).Should().Equal("d--e", "f;g");
        statement.OnName.SchemaIdentifier.Value.Should().Be("s]; DROP TABLE x;--");
    }

    [Fact]
    public void Sql_server_primary_key_definition_is_one_alter_table()
    {
        var ddl = SqlServerCatalog.IndexDdl(SqlServerSession(), "dbo", "orders", "PK_orders", "CLUSTERED", true, true, false, [("id", false)], [], null);
        var fragment = (TSqlScript)new TSql160Parser(false).Parse(new StringReader(ddl), out var errors);
        errors.Should().BeEmpty();
        fragment.Batches.SelectMany(b => b.Statements).Should().ContainSingle().Which.Should().BeOfType<AlterTableAddTableElementStatement>();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public async Task Sqlite_sizes_account_for_every_page_including_those_still_in_the_wal(string journal)
    {
        var file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-walk-{Guid.NewGuid():N}.db");
        try
        {
            await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False");
            await conn.OpenAsync();
            async Task Exec(string sql)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
            async Task<long> Scalar(string sql)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            }
            await Exec($"PRAGMA journal_mode = {journal}; PRAGMA wal_autocheckpoint = 0;");
            await Exec("CREATE TABLE small (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE blobs (id INTEGER PRIMARY KEY, b BLOB); CREATE INDEX ix_small_v ON small (v);");
            await Exec("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 3000) INSERT INTO small (v) SELECT 'value ' || i FROM n;");
            await Exec("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40) INSERT INTO blobs (b) SELECT randomblob(20000) FROM n;");
            await Exec("DELETE FROM small WHERE id % 3 = 0;");

            var roots = new Dictionary<string, long> { ["sqlite_master"] = 1 };
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name, rootpage FROM sqlite_master WHERE rootpage > 0";
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    roots[r.GetString(0)] = r.GetInt64(1);
            }
            var pageSize = await Scalar("PRAGMA page_size");
            var pages = await Scalar("PRAGMA page_count");
            var freelist = await Scalar("PRAGMA freelist_count");
            if (journal == "wal")
                File.Exists(file + "-wal").Should().BeTrue("the rows are still in the WAL, not the main file");

            var sizes = await SqliteBtreeSizes.MeasureAsync(file, roots.Values.ToList(), CancellationToken.None);

            sizes.Should().NotBeNull();
            (sizes!.Values.Sum(s => s.Reserved) + freelist * pageSize).Should().Be(pages * pageSize, "every page is a btree page, an overflow page or free");
            var blobs = sizes[roots["blobs"]];
            blobs.Reserved.Should().BeGreaterThanOrEqualTo(40 * 20000, "the blobs live on overflow pages");
            blobs.Used.Should().BeInRange(40 * 20000, blobs.Reserved);
            var small = sizes[roots["small"]];
            small.Used.Should().BeLessThan(small.Reserved, "a third of the rows were deleted, leaving free space");
            sizes[roots["ix_small_v"]].Reserved.Should().BeGreaterThan(pageSize);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { file, file + "-wal", file + "-shm" })
                File.Delete(f);
        }
    }

    [Fact]
    public async Task Sqlite_file_walk_declines_what_is_not_a_database_file()
    {
        var file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-walk-{Guid.NewGuid():N}.db");
        await File.WriteAllTextAsync(file, new string('x', 4096));
        try
        {
            (await SqliteBtreeSizes.MeasureAsync(file, [1], CancellationToken.None)).Should().BeNull();
            (await SqliteBtreeSizes.MeasureAsync(file + ".missing", [1], CancellationToken.None)).Should().BeNull();
            (await SqliteBtreeSizes.MeasureAsync(null, [1], CancellationToken.None)).Should().BeNull();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Sqlite_probe_without_dbstat_says_sizes_come_from_the_file_up_to_the_walk_limit()
    {
        var file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-probe-{Guid.NewGuid():N}.db");
        try
        {
            var session = await new DbaSessionFactory(new BifrostQL.Dba.Recording.DbaRecorderRegistry())
                .CreateAsync(new object(), $"Data Source={file};Pooling=False", BifrostDbProvider.Sqlite, 30, false, CancellationToken.None);

            // The bundled e_sqlite3 has no dbstat, so the Explorer sizes come from SqliteBtreeSizes.
            session.Capabilities.Has(DbaCapabilityFlags.DbStat).Should().BeFalse();
            var space = session.Capabilities.Features[DbaFeatures.Space];
            space.Partial.Should().ContainSingle().Which.Sentence.Should().Be(BifrostQL.Dba.Probe.SqliteProbe.NoDbStatSentence);
            // The sentence names the walk's limit; it must move with the constant.
            SqliteBtreeSizes.MaxFileBytes.Should().Be(1L << 30);
            BifrostQL.Dba.Probe.SqliteProbe.NoDbStatSentence.Should().Contain("1 GB").And.NotContain("page_count");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    private static DbaSession SqlServerSession() =>
        new(DbaProviders.For(BifrostDbProvider.SqlServer), "Server=unused", DbaCapabilities.Unprobed(BifrostDbProvider.SqlServer), new object(), 30,
            new DbaSessionServices(null!, null!), null);
}
