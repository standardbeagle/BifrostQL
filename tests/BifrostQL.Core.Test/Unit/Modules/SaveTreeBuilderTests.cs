using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Modules;

/// <summary>
/// The explicit-ops graph save builder: every node states its own operation (or gets the
/// generous default — key-present updates, key-absent inserts), NOTHING is inferred from
/// database state, and unlisted children are untouched — proven non-vacuously against the
/// sync engine, which for the same shape WOULD emit orphan deletes.
/// </summary>
public sealed class SaveTreeBuilderTests
{
    private static IDbModel BuildModel()
        => DbModelTestFixture.Create()
            .WithTable("Blogs", t => t.WithPrimaryKey("Id").WithColumn("Name", "nvarchar"))
            .WithTable("Posts", t => t.WithPrimaryKey("Id").WithColumn("BlogId", "int").WithColumn("Title", "nvarchar"))
            .WithMultiLink("Blogs", "Id", "Posts", "BlogId")
            .Build();

    private static Dictionary<string, object?> Node(params (string Key, object? Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void DefaultOps_KeyPresentUpdates_KeyAbsentInserts()
    {
        var model = BuildModel();
        var ops = new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Blogs"),
            Node(("Id", 1), ("Name", "renamed"),
                ("Posts", new List<object?>
                {
                    Node(("Title", "fresh")),
                    Node(("Id", 7), ("Title", "edited")),
                })));

        ops.Should().HaveCount(3);
        ops[0].OperationType.Should().Be(TreeSyncOperationType.Insert);
        ops[0].Table.DbName.Should().Be("Posts");
        ops[1].OperationType.Should().Be(TreeSyncOperationType.Update);
        ops[1].Table.DbName.Should().Be("Blogs");
        ops[2].OperationType.Should().Be(TreeSyncOperationType.Update);
        ops[2].Table.DbName.Should().Be("Posts");
        // The child insert under a known parent got the FK written directly.
        ops[0].Data["BlogId"].Should().Be(1);
    }

    [Fact]
    public void ExplicitDelete_NeedsOnlyTheKey_AndEmitsKeyOnlyData()
    {
        var model = BuildModel();
        var ops = new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Posts"),
            Node(("Id", 9), ("_op", "delete"), ("Title", "ignored")));

        var op = ops.Should().ContainSingle().Which;
        op.OperationType.Should().Be(TreeSyncOperationType.Delete);
        op.Data.Should().HaveCount(1);
        op.Data["Id"].Should().Be(9);
    }

    [Fact]
    public void UnlistedChildren_AreUntouched_ProvenAgainstSyncOrphanInference()
    {
        var model = BuildModel();
        var blogs = model.GetTableFromDbName("Blogs");
        var submitted = Node(("Id", 1), ("Name", "kept"),
            ("Posts", new List<object?> { Node(("Id", 7), ("Title", "still here")) }));

        // Non-vacuity: the SYNC engine, given existing state with an extra child, infers
        // an orphan DELETE for the same submitted shape — save must not.
        var existing = Node(("Id", 1), ("Name", "old"),
            ("Posts", new List<object?>
            {
                Node(("Id", 7), ("Title", "old title")),
                Node(("Id", 8), ("Title", "would-be orphan")),
            }));
        var syncOps = new TreeSyncEngine(model).ComputeOperations(blogs, submitted, existing);
        syncOps.Should().Contain(o => o.OperationType == TreeSyncOperationType.Delete,
            "sync infers the orphan delete — proving the two writers genuinely differ");

        var saveOps = new SaveTreeBuilder().BuildOperations(blogs, submitted);
        saveOps.Should().NotContain(o => o.OperationType == TreeSyncOperationType.Delete,
            "save never infers deletes: unlisted children are untouched");
    }

    [Fact]
    public void NewParentWithNewChildren_DefersChildForeignKeys_PerInstance()
    {
        var model = BuildModel();
        var ops = new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Blogs"),
            Node(("Name", "new blog"),
                ("Posts", new List<object?> { Node(("Title", "child")) })));

        ops.Should().HaveCount(2);
        var parent = ops[0];
        var child = ops[1];
        parent.Table.DbName.Should().Be("Blogs");
        child.ForeignKeyAssignments.Should().ContainKey("BlogId");
        child.ParentInstanceId.Should().Be(parent.InstanceId,
            "the deferred FK binds to THIS parent instance, not the table's last insert");
    }

    [Fact]
    public void AForeignKeyWrittenIntoARowUnderANewParent_IsDropped()
    {
        var model = BuildModel();
        var ops = new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Blogs"),
            Node(("Name", "new blog"),
                ("Posts", new List<object?> { Node(("Title", "child"), ("BlogId", 999)) })));

        ops[1].Data.Should().NotContainKey("BlogId", "the nesting names the parent, not the caller");
        ops[1].ForeignKeyAssignments.Should().ContainKey("BlogId");
    }

    [Fact]
    public void UpdateWithoutKey_AndDeleteWithoutKey_AreCleanErrors()
    {
        var model = BuildModel();
        var builder = new SaveTreeBuilder();
        var posts = model.GetTableFromDbName("Posts");

        var updateAct = () => builder.BuildOperations(posts, Node(("_op", "update"), ("Title", "x")));
        updateAct.Should().Throw<BifrostExecutionError>().WithMessage("*primary key*");

        var deleteAct = () => builder.BuildOperations(posts, Node(("_op", "delete"), ("Title", "x")));
        deleteAct.Should().Throw<BifrostExecutionError>().WithMessage("*primary key*");
    }

    [Fact]
    public void UpdateWithOnlyKeyColumns_IsACleanError()
    {
        var model = BuildModel();
        var act = () => new SaveTreeBuilder().BuildOperations(
            model.GetTableFromDbName("Posts"), Node(("Id", 1), ("_op", "update")));
        act.Should().Throw<BifrostExecutionError>().WithMessage("*non-key column*");
    }

    [Fact]
    public void DepthBeyondMax_IsACleanError_NeverSilentTruncation()
    {
        var model = BuildModel();
        var act = () => new SaveTreeBuilder(new TreeSyncOptions { MaxDepth = 1 }).BuildOperations(
            model.GetTableFromDbName("Blogs"),
            Node(("Id", 1), ("Name", "x"),
                ("Posts", new List<object?> { Node(("Title", "too deep")) })));
        act.Should().Throw<BifrostExecutionError>().WithMessage("*maximum depth*");
    }

    [Fact]
    public void RootDelete_OrdersChildDeletesFirst()
    {
        var model = BuildModel();
        var ops = new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Blogs"),
            Node(("Id", 1), ("_op", "delete"),
                ("Posts", new List<object?> { Node(("Id", 7), ("_op", "delete")) })));

        ops.Should().HaveCount(2);
        ops[0].Table.DbName.Should().Be("Posts", "deletes run children-first");
        ops[1].Table.DbName.Should().Be("Blogs");
    }

    /// <summary>
    /// A write scope judges each row as it is written, so the manager row the same save holds must
    /// be written before the rows it admits, whichever order the model lists the tables in. The
    /// scope's table is named with its schema, bare, or in another case.
    /// </summary>
    [Theory]
    [InlineData("dbo.Members", true)]
    [InlineData("members", true)]
    [InlineData("dbo.Members", false)]
    public void MembershipRows_AreInsertedBeforeTheRowsAWriteScopeJudgesByThem(string memberTable, bool feesFirst)
    {
        var model = ScopedModel(memberTable, feesFirst, membersScope: null);

        InsertedTables(model).Should().Equal("Projects", "Members", "Fees", "Fees");
    }

    [Theory]
    [InlineData(true, "Fees,Fees,Members")]
    [InlineData(false, "Members,Fees,Fees")]
    public void TablesWhoseWriteScopesReadEachOther_KeepTheirOrder(bool feesFirst, string expected)
    {
        var model = ScopedModel("dbo.Members", feesFirst, membersScope: "ProjectId in dbo.Fees(ProjectId: CreatedBy = {person_id})");

        InsertedTables(model).Should().Equal(("Projects," + expected).Split(','));
    }

    /// <summary>
    /// Children of one new project, in the order the model lists them. <c>fk</c> is a foreign key
    /// from the first table to the second, <c>scope</c> a write scope of the first that reads the
    /// second.
    /// </summary>
    [Theory]
    // The members the fees are judged by need their role first.
    [InlineData("Fees,Roles,Members", "Members>Roles", "Fees>Members", "Roles,Members,Fees")]
    // A foreign key against the scope wins: the scope's other term may admit the row.
    [InlineData("A,B", "B>A", "A>B", "A,B")]
    [InlineData("A,B,C", "C>B,B>A", "A>C", "A,B,C")]
    // A cycle of reads keeps its order, and still comes before a table that reads into it.
    [InlineData("A,B,C", "", "A>B,B>C,C>A", "A,B,C")]
    [InlineData("F,A,B", "", "A>B,B>A,F>B", "A,B,F")]
    // Only what a read needs moves.
    [InlineData("X,Fees,Y,Members", "", "Fees>Members", "X,Y,Members,Fees")]
    // No scope read to honour: the order is as given, even against a foreign key.
    [InlineData("A,B", "A>B", "", "A,B")]
    [InlineData("A,B,C", "A>B", "B>C,C>B", "A,B,C")]
    // Foreign keys that form a cycle do not hang the sort.
    [InlineData("A,B,Fees,Members", "A>B,B>A", "Fees>Members", "A,B,Members,Fees")]
    public void Siblings_AreOrderedByForeignKeysThenScopeReads_TiesAsGiven(string tables, string fk, string scope, string expected)
    {
        static (string From, string To)[] Pairs(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => (pair.Split('>')[0], pair.Split('>')[1])).ToArray();
        var names = tables.Split(',');
        var fixture = DbModelTestFixture.Create()
            .WithTable("Projects", t => t.WithPrimaryKey("Id").WithColumn("Name", "nvarchar"));
        foreach (var name in names)
        {
            fixture.WithTable(name, t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("ProjectId", "int").WithColumn("PersonId", "int").WithColumn("OtherId", "int");
                var terms = Pairs(scope).Where(read => read.From == name)
                    .Select(read => $"ProjectId in dbo.{read.To}(ProjectId: PersonId = {{person_id}})").ToList();
                if (terms.Count > 0)
                    t.WithMetadata(MetadataKeys.Policy.WriteScope, "PersonId = {person_id} | " + string.Join(" | ", terms));
            });
            fixture.WithMultiLink("Projects", "Id", name, "ProjectId");
        }
        foreach (var (from, to) in Pairs(fk))
            fixture.WithSingleLink(from, "OtherId", to, "Id");
        var root = Node(("Name", "new"));
        foreach (var name in names)
            root[name] = new List<object?> { Node(("PersonId", 1)) };

        var ops = new SaveTreeBuilder().BuildOperations(fixture.Build().GetTableFromDbName("Projects"), root);

        ops.Select(op => op.Table.DbName).Should().Equal(("Projects," + expected).Split(','));
    }

    private static IDbModel ScopedModel(string memberTable, bool feesFirst, string? membersScope)
    {
        var fixture = DbModelTestFixture.Create()
            .WithTable("Projects", t => t.WithPrimaryKey("Id").WithColumn("Name", "nvarchar"))
            .WithTable("Fees", t => t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("ProjectId", "int").WithColumn("CreatedBy", "int")
                .WithMetadata(MetadataKeys.Policy.WriteScope, $"ProjectId in {memberTable}(ProjectId: PersonId = {{person_id}})"))
            .WithTable("Members", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("ProjectId", "int").WithColumn("PersonId", "int");
                if (membersScope is not null)
                    t.WithMetadata(MetadataKeys.Policy.WriteScope, membersScope);
            });
        foreach (var child in feesFirst ? new[] { "Fees", "Members" } : new[] { "Members", "Fees" })
            fixture.WithMultiLink("Projects", "Id", child, "ProjectId");
        return fixture.Build();
    }

    private static IEnumerable<string> InsertedTables(IDbModel model)
        => new SaveTreeBuilder().BuildOperations(model.GetTableFromDbName("Projects"),
                Node(("Name", "new"),
                    ("Fees", new List<object?> { Node(("CreatedBy", 1)), Node(("CreatedBy", 1)) }),
                    ("Members", new List<object?> { Node(("PersonId", 1)) })))
            .Select(op => op.Table.DbName);
}
