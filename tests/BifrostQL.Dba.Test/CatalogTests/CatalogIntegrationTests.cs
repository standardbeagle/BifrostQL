using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Catalog;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Xunit;

namespace BifrostQL.Dba.Test.CatalogTests;

/// <summary>
/// Slice A against the standard DBA fixture on every engine (spec 4, A): the tree reaches
/// <c>orders</c> with its row count and size, the partitioned <c>events</c> shows three
/// partitions, paging carries the sentinel, a dropped table's ref is a lookup miss that names
/// nothing, the space map totals what the tree shows, and a low-privilege principal gets
/// partial or unavailable sections instead of exceptions.
/// </summary>
public sealed class CatalogIntegrationTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static void SkipUnlessConfigured(BifrostDbProvider engine) =>
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));

    private static async Task<DbaTreePage> ChildrenAsync(DbaSession session, DbaNodeRef? parent, int offset = 0, int limit = DbaTreeChildrenRequest.DefaultLimit)
    {
        var section = await session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(parent, offset, limit), Ct);
        section.Data.Should().NotBeNull($"the level under {parent?.Kind ?? "the root"} answers: {section.Unavailable?.Sentence}");
        return section.Data!;
    }

    private static DbaNode Named(DbaTreePage page, string name) =>
        page.Nodes.Should().ContainSingle(n => n.Name == name || n.Name.StartsWith(name + " ·", StringComparison.Ordinal), $"'{name}' is listed among {string.Join(", ", page.Nodes.Select(n => n.Name))}").Subject;

    /// <summary>Root → server → the current database → (the schema) : the level that lists the fixture's tables.</summary>
    private static async Task<(DbaNode Database, DbaNode TablesParent)> TablesLevelAsync(DbaSession session)
    {
        var root = await ChildrenAsync(session, null);
        var server = root.Nodes.Should().ContainSingle().Subject;
        server.Ref.Kind.Should().Be(DbaNodeKinds.Server);
        var dbs = await ChildrenAsync(session, server.Ref);
        var db = session.Engine == BifrostDbProvider.Sqlite
            ? Named(dbs, "main")
            : dbs.Nodes.Should().ContainSingle(n => n.Badges.Contains("current")).Subject;
        db.Ref.Kind.Should().Be(DbaNodeKinds.Database);
        if (session.Engine is BifrostDbProvider.Sqlite or BifrostDbProvider.MySql)
            return (db, db);
        var schema = Named(await ChildrenAsync(session, db.Ref), session.Engine == BifrostDbProvider.SqlServer ? "dbo" : "public");
        schema.Ref.Kind.Should().Be(DbaNodeKinds.Schema);
        return (db, schema);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_tree_reaches_orders_with_rows_and_size_and_its_indexes(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-tree");
        var session = await db.SessionAsync();

        var (_, parent) = await TablesLevelAsync(session);
        var tables = await ChildrenAsync(session, parent.Ref);
        var orders = Named(tables, "orders");
        orders.Ref.Kind.Should().Be(DbaNodeKinds.Table);
        orders.Metrics.Rows.Should().NotBeNull();
        if (engine == BifrostDbProvider.SqlServer)
            orders.Metrics.Rows.Should().Be(DbaTestDb.OrderRows, "partition_stats is exact");
        else
            orders.Metrics.Rows!.Value.Should().BeInRange((long)(DbaTestDb.OrderRows * 0.9), (long)(DbaTestDb.OrderRows * 1.1), "an estimate after ANALYZE");
        orders.Metrics.RowsEstimated.Should().Be(engine != BifrostDbProvider.SqlServer);
        orders.Metrics.ReservedBytes.Should().BeGreaterThan(0);
        orders.HasChildren.Should().BeTrue();
        tables.Columns.Select(c => c.Key).Should().Contain(["rows", "reservedBytes"]);

        var indexes = await ChildrenAsync(session, orders.Ref);
        var ix = Named(indexes, "ix_orders_customer");
        ix.Ref.Kind.Should().Be(DbaNodeKinds.Index);
        Named(indexes, "ix_orders_customer_dup");
        ix.Metrics.ReservedBytes.Should().BeGreaterThan(0);

        var count = await session.Provider.Catalog.ExactCountAsync(session, new DbaNodeRequest(orders.Ref), Ct);
        count.Data!.Rows.Should().Be(DbaTestDb.OrderRows);

        var detail = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(orders.Ref), Ct)).Data!;
        detail.OpenTable.Should().NotBeNull();
        detail.OpenTable!.Name.Should().Be("orders");
        detail.Properties.Should().NotBeEmpty();
        var ixDetail = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(ix.Ref), Ct)).Data!;
        ixDetail.Ddl.Should().Contain("ix_orders_customer").And.Contain("customer_id");
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_tree_and_the_advisor_issue_the_same_refs_for_a_table_and_its_indexes(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-refs");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);
        var orders = Named(await ChildrenAsync(session, parent.Ref), "orders");
        var treeIndexes = (await ChildrenAsync(session, orders.Ref)).Nodes.Where(n => n.Ref.Kind == DbaNodeKinds.Index).ToList();

        IAdvisorCatalog advisor = engine switch
        {
            BifrostDbProvider.SqlServer => new SqlServerAdvisorCatalog(),
            BifrostDbProvider.PostgreSql => new PostgresAdvisorCatalog(),
            BifrostDbProvider.MySql => new MySqlAdvisorCatalog(),
            _ => new SqliteAdvisorCatalog(),
        };
        await using var conn = await session.OpenAsync(null, Ct);
        // The tree's ref is a scope the advisor resolves, and it hands back the same ref.
        var scoped = await advisor.TablesAsync(session, conn, orders.Ref, Ct);
        var table = scoped.Should().ContainSingle().Subject;
        table.Ref.Should().Be(orders.Ref);
        // SQLite's advisor also lists the rowid of an INTEGER PRIMARY KEY table, under the table's own ref.
        table.Indexes.Where(i => i.Ref.Kind == DbaNodeKinds.Index).Select(i => i.Ref).Should().BeEquivalentTo(treeIndexes.Select(n => n.Ref));
        treeIndexes.Should().NotBeEmpty();
    }

    /// <summary>The engines with table partitioning; SQLite has none, and its fixture has no <c>events</c>.</summary>
    public static TheoryData<BifrostDbProvider> PartitioningEngines =>
        [BifrostDbProvider.SqlServer, BifrostDbProvider.PostgreSql, BifrostDbProvider.MySql];

    [SkippableTheory]
    [MemberData(nameof(PartitioningEngines))]
    public async Task The_partitioned_events_table_shows_three_partitions(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-parts");
        var session = await db.SessionAsync();

        var (_, parent) = await TablesLevelAsync(session);
        var events = Named(await ChildrenAsync(session, parent.Ref), "events");
        events.Badges.Should().Contain("partitioned");
        var children = await ChildrenAsync(session, events.Ref);
        var partitions = engine == BifrostDbProvider.SqlServer
            ? (await ChildrenAsync(session, Named(children, "pk_events").Ref)).Nodes
            : children.Nodes.Where(n => n.Ref.Kind == DbaNodeKinds.Partition).ToList();
        partitions.Should().HaveCount(3);
        partitions.Should().OnlyContain(p => p.Ref.Kind == DbaNodeKinds.Partition);
        partitions.Sum(p => p.Metrics.Rows ?? 0).Should().BeInRange(2700, 3300);

        var first = partitions[0];
        var count = await session.Provider.Catalog.ExactCountAsync(session, new DbaNodeRequest(first.Ref), Ct);
        count.Data!.Rows.Should().Be(999, "the first range holds ids 1..999");
    }

    [SkippableFact]
    public async Task A_partitioned_tables_detail_sums_its_partitions_as_the_tree_does()
    {
        // The detail of a Postgres partitioned table read the parent's own size and tuples: 0 B and
        // 0 rows beside the tree's sums.
        const BifrostDbProvider engine = BifrostDbProvider.PostgreSql;
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-partdetail");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);
        var events = Named(await ChildrenAsync(session, parent.Ref), "events");
        events.Metrics.ReservedBytes.Should().BeGreaterThan(0, "the tree sums the partitions");

        var detail = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(events.Ref), Ct)).Data!;

        string? Value(string label) => detail.Properties.Single(p => p.Label == label).Value;
        long.Parse(Value("Total size")!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(events.Metrics.ReservedBytes);
        long.Parse(Value("Rows (estimate)")!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(events.Metrics.Rows);
        long.Parse(Value("Live rows")!, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThan(0);
        detail.Properties.Should().Contain(p => p.Label == "Partition key" && p.Value == "RANGE (id)");
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_tables_definition_comes_from_the_catalog_with_its_key_foreign_key_and_indexes(BifrostDbProvider engine)
    {
        // H-04: the definition held only columns, NULL/NOT NULL and an unnamed key.
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-ddl");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);
        var orders = Named(await ChildrenAsync(session, parent.Ref), "orders");

        var ddl = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(orders.Ref), Ct)).Data!.Ddl;

        ddl.Should().NotBeNull();
        // The editor's "Copy DDL" (get-table-ddl) reads the same text by name.
        var schema = engine switch
        {
            BifrostDbProvider.SqlServer => "dbo",
            BifrostDbProvider.PostgreSql => "public",
            BifrostDbProvider.MySql => (string)(await db.ScalarAsync("SELECT DATABASE()"))!,
            _ => "main",
        };
        (await BifrostQL.Dba.Catalog.DbaTableDefinition.ReadAsync(session, schema, "orders", Ct)).Should().Be(ddl);
        (await BifrostQL.Dba.Catalog.DbaTableDefinition.ReadAsync(session, schema, "no_such_table", Ct)).Should().BeNull();
        ddl.Should().Contain("CREATE TABLE");
        foreach (var index in new[] { "ix_orders_customer", "ix_orders_customer_dup", "ix_orders_customer_status" })
            ddl.Should().Contain(index, "every index on the table is part of its definition");
        ddl.Should().Contain("REFERENCES");
        if (engine != BifrostDbProvider.Sqlite)
            ddl.Should().Contain("FOREIGN KEY");
        ddl.Should().Contain("PRIMARY KEY");
        switch (engine)
        {
            case BifrostDbProvider.SqlServer:
                ddl.Should().Contain("IDENTITY(1, 1)").And.Contain("CONSTRAINT [PK__orders").And.Contain("PRIMARY KEY CLUSTERED")
                    .And.Contain("[total] decimal(12, 2) NOT NULL").And.Contain("[status] nvarchar(20) NOT NULL");
                break;
            case BifrostDbProvider.PostgreSql:
                ddl.Should().Contain("DEFAULT nextval(").And.Contain("CONSTRAINT \"orders_pkey\" PRIMARY KEY (id)")
                    .And.Contain("CREATE INDEX ix_orders_customer ON public.orders USING btree (customer_id);");
                break;
            case BifrostDbProvider.MySql:
                ddl.Should().Contain("AUTO_INCREMENT").And.Contain("CONSTRAINT `fk_orders_customer`");
                break;
        }
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.PostgreSql)]
    public async Task A_tables_definition_keeps_defaults_and_the_partition_key(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-ddl2");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);
        var tables = await ChildrenAsync(session, parent.Ref);

        if (engine == BifrostDbProvider.SqlServer)
        {
            var fragmented = Named(tables, "fragmented");
            var ddl = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(fragmented.Ref), Ct)).Data!.Ddl;
            ddl.Should().Contain("DEFAULT (newid())").And.Contain("[payload] char(200) NOT NULL");
        }
        else
        {
            var events = Named(tables, "events");
            var ddl = (await session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(events.Ref), Ct)).Data!.Ddl;
            ddl.Should().Contain("PARTITION BY RANGE (id)");
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Paging_a_level_carries_the_sentinel_and_the_next_offset(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-paging");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);

        var first = await ChildrenAsync(session, parent.Ref, 0, 2);
        first.Nodes.Should().HaveCount(2);
        first.Truncated.Should().BeTrue();
        first.NextOffset.Should().Be(2);
        var second = await ChildrenAsync(session, parent.Ref, 2, 2);
        second.Nodes.Select(n => n.Ref.Id).Should().NotIntersectWith(first.Nodes.Select(n => n.Ref.Id));
        var all = await ChildrenAsync(session, parent.Ref);
        all.Truncated.Should().BeFalse();
        all.Nodes.Select(n => n.Name).Should().Contain(DbaTestDb.Tables);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_dropped_tables_ref_is_a_lookup_miss_that_names_nothing(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-gone");
        await db.ExecuteAsync("CREATE TABLE secret_gone_table (id int PRIMARY KEY)");
        var session = await db.SessionAsync();
        var (_, parent) = await TablesLevelAsync(session);
        var gone = Named(await ChildrenAsync(session, parent.Ref), "secret_gone_table");
        await db.ExecuteAsync("DROP TABLE secret_gone_table");

        foreach (var call in new Func<Task>[]
        {
            () => session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(gone.Ref, 0, 10), Ct),
            () => session.Provider.Catalog.NodeDetailAsync(session, new DbaNodeRequest(gone.Ref), Ct),
            () => session.Provider.Catalog.ExactCountAsync(session, new DbaNodeRequest(gone.Ref), Ct),
        })
        {
            var thrown = await call.Should().ThrowAsync<BifrostExecutionError>();
            thrown.Which.Message.Should().Be(DbaCatalogKit.GoneMessage);
            thrown.Which.Message.Should().NotContain("secret_gone_table");
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_space_map_totals_the_database_and_drills_to_indexes(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-space");
        var session = await db.SessionAsync();

        var space = await session.Provider.Catalog.SpaceAsync(session, new DbaSpaceRequest(null, 4), Ct);
        space.Status.Should().NotBe(DbaStatus.Unavailable, space.Unavailable?.Sentence);
        var root = space.Data!.Tree;
        root.Kind.Should().Be("database");
        root.ReservedBytes.Should().Be(root.Children.Sum(c => c.ReservedBytes));
        var tableLevel = engine is BifrostDbProvider.SqlServer or BifrostDbProvider.PostgreSql
            ? root.Children.Should().ContainSingle(c => c.Kind == "schema").Subject.Children
            : root.Children;
        var orders = tableLevel.Should().ContainSingle(c => c.Name == "orders").Subject;
        orders.Kind.Should().Be("table");
        orders.ReservedBytes.Should().BeGreaterThan(0);
        orders.Ref.Should().NotBeNull();
        if (engine != BifrostDbProvider.MySql || orders.Children.Any(c => c.Name == "ix_orders_customer"))
            orders.Children.Should().Contain(c => c.Name == "ix_orders_customer" && c.Kind == "index");
        orders.Children.Should().Contain(c => c.Kind == "data");

        // Rooted at the table: the same bytes, one level up.
        var rooted = await session.Provider.Catalog.SpaceAsync(session, new DbaSpaceRequest(orders.Ref, 2), Ct);
        rooted.Data!.Tree.ReservedBytes.Should().Be(orders.ReservedBytes);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_low_privilege_principal_gets_partial_or_unavailable_sections_not_exceptions(BifrostDbProvider engine)
    {
        SkipUnlessConfigured(engine);
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-catalog-lowpriv");
        var principal = "lp_" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            var session = await LowPrivilegeSessionAsync(db, principal);
            switch (engine)
            {
                case BifrostDbProvider.Sqlite:
                {
                    // SQLite has no principals; the lowest privilege is a read-only open, which the
                    // whole tree serves: sizes come from reading the file, counts from a SELECT.
                    var (_, main) = await TablesLevelAsync(session);
                    var section = await session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(main.Ref, 0, 100), Ct);
                    section.Status.Should().Be(DbaStatus.Ok);
                    var orders = Named(section.Data!, "orders");
                    orders.Metrics.ReservedBytes.Should().BeGreaterThan(0);
                    var count = await session.Provider.Catalog.ExactCountAsync(session, new DbaNodeRequest(orders.Ref), Ct);
                    count.Data!.Rows.Should().Be(DbaTestDb.OrderRows);
                    session.Capabilities.CanWriteDdl.Should().Be(DbaWriteAbility.No);
                    break;
                }
                case BifrostDbProvider.SqlServer:
                {
                    var (_, schema) = await TablesLevelAsync(session);
                    var section = await session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(schema.Ref, 0, 100), Ct);
                    section.Status.Should().Be(DbaStatus.Partial);
                    section.Partial.Should().Contain(p => p.Code == DbaReasonCode.Permission && p.Sentence == SqlServerCatalog.SizesNeedStateSentence);
                    var orders = Named(section.Data!, "orders");
                    orders.Metrics.Rows.Should().Be(DbaTestDb.OrderRows, "rows still come from sys.partitions");
                    orders.Metrics.ReservedBytes.Should().BeNull();
                    var space = await session.Provider.Catalog.SpaceAsync(session, new DbaSpaceRequest(null, 4), Ct);
                    space.Status.Should().Be(DbaStatus.Unavailable);
                    space.Unavailable!.Code.Should().Be(DbaReasonCode.Permission);
                    break;
                }
                case BifrostDbProvider.PostgreSql:
                {
                    var (_, schema) = await TablesLevelAsync(session);
                    var orders = Named(await ChildrenAsync(session, schema.Ref), "orders");
                    var act = () => session.Provider.Catalog.ExactCountAsync(session, new DbaNodeRequest(orders.Ref), Ct);
                    var classified = await Classify(engine, act);
                    classified.Should().NotBeNull("a refused count is a permission section, not a fault");
                    classified!.Code.Should().Be(DbaReasonCode.Permission);
                    break;
                }
                case BifrostDbProvider.MySql:
                {
                    var server = (await ChildrenAsync(session, null)).Nodes.Single();
                    var top = await session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(server.Ref, 0, 100), Ct);
                    top.Status.Should().Be(DbaStatus.Partial);
                    top.Partial.Should().Contain(p => p.Code == DbaReasonCode.Permission && p.Sentence == MySqlCatalog.TablespacesSentence);
                    var (_, dbNode) = await TablesLevelAsync(session);
                    var orders = Named(await ChildrenAsync(session, dbNode.Ref), "orders");
                    var indexes = await session.Provider.Catalog.TreeChildrenAsync(session, new DbaTreeChildrenRequest(orders.Ref, 0, 100), Ct);
                    indexes.Status.Should().Be(DbaStatus.Partial);
                    indexes.Partial.Should().Contain(p => p.Sentence == MySqlCatalog.IndexSizesSentence);
                    Named(indexes.Data!, "ix_orders_customer").Metrics.ReservedBytes.Should().BeNull();
                    break;
                }
            }
        }
        finally
        {
            await DropPrincipalAsync(db, principal);
        }
    }

    /// <summary>What the bridge's classification makes of a call: null when it succeeded.</summary>
    private static async Task<DbaUnavailable?> Classify(BifrostDbProvider engine, Func<Task> act)
    {
        try
        {
            await act();
            return null;
        }
        catch (Exception ex) when (Safety.DbaErrorClassifier.TryUnavailable(ex, engine, DbaFeatures.ExactCount, out var why))
        {
            return why;
        }
    }

    private static async Task<DbaSession> LowPrivilegeSessionAsync(DbaTestDb db, string principal)
    {
        var factory = new DbaSessionFactory(new DbaRecorderRegistry());
        var connectionString = db.ConnectionString;
        switch (db.Engine)
        {
            case BifrostDbProvider.Sqlite:
                connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(db.ConnectionString) { Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ConnectionString;
                break;
            case BifrostDbProvider.SqlServer:
                await db.ExecuteAsync($"CREATE USER [{principal}] WITHOUT LOGIN; GRANT SELECT TO [{principal}];");
                factory.AfterOpen = (conn, ct) => RunAsync(conn, $"EXECUTE AS USER = '{principal}'", ct);
                // A pooled connection left impersonating cannot be reset, and the server kills it.
                connectionString = new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
                break;
            case BifrostDbProvider.PostgreSql:
                await db.ExecuteAsync($"CREATE ROLE {principal} NOLOGIN");
                factory.AfterOpen = (conn, ct) => RunAsync(conn, $"SET ROLE {principal}", ct);
                connectionString = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
                break;
            case BifrostDbProvider.MySql:
            {
                const string password = "Lp-Passw0rd!x";
                var schema = new MySqlConnectionStringBuilder(db.ConnectionString).Database;
                await db.ExecuteAsync($"CREATE USER '{principal}'@'%' IDENTIFIED BY '{password}'");
                await db.ExecuteAsync($"GRANT SELECT ON `{schema}`.* TO '{principal}'@'%'");
                connectionString = new MySqlConnectionStringBuilder(db.ConnectionString) { UserID = principal, Password = password, Pooling = false }.ConnectionString;
                break;
            }
        }
        return await factory.CreateAsync(new object(), connectionString, db.Engine, 60, false, Ct);
    }

    private static async Task RunAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task DropPrincipalAsync(DbaTestDb db, string principal)
    {
        switch (db.Engine)
        {
            case BifrostDbProvider.SqlServer:
                SqlConnection.ClearAllPools();
                await db.ExecuteAsync($"IF USER_ID('{principal}') IS NOT NULL DROP USER [{principal}]");
                break;
            case BifrostDbProvider.PostgreSql:
                Npgsql.NpgsqlConnection.ClearAllPools();
                await db.ExecuteAsync($"DROP ROLE IF EXISTS {principal}");
                break;
            case BifrostDbProvider.MySql:
                await db.ExecuteAsync($"DROP USER IF EXISTS '{principal}'@'%'");
                break;
        }
    }
}
