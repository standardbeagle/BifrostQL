using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Testing;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// A to-one relationship filter under <c>or</c>
    /// (<c>{ _or: [{ name: … }, { clients: { name: … } }] }</c>): each relationship branch
    /// renders as a parenthesized <c>fk IN (SELECT … FROM parent WHERE …)</c> predicate built
    /// from the same sub-query the AND path joins, so the OR composes in WHERE and the parent's
    /// own scope rides inside the sub-query. AND keeps the INNER JOIN form.
    /// </summary>
    public sealed class TableFilterOrRelationshipTests
    {
        private static readonly ISqlDialect Dialect = SqlServerDialect.Instance;

        private static IDbModel Model() => DbModelTestFixture.Create()
            .WithTable("Projects", t => t
                .WithPrimaryKey("id")
                .WithColumn("name", "nvarchar")
                .WithColumn("code", "nvarchar")
                .WithColumn("client_id", "int")
                .WithColumn("owner_id", "int"))
            .WithTable("Clients", t => t
                .WithPrimaryKey("id")
                .WithColumn("name", "nvarchar")
                .WithColumn("region_id", "int")
                .WithColumn("tenant_id", "int"))
            .WithTable("Regions", t => t
                .WithPrimaryKey("id")
                .WithColumn("label", "nvarchar"))
            .WithTable("People", t => t
                .WithPrimaryKey("id")
                .WithColumn("name", "nvarchar"))
            .WithSingleLink("Projects", "client_id", "Clients", "id", "clients")
            .WithSingleLink("Projects", "owner_id", "People", "id", "owner")
            .WithSingleLink("Clients", "region_id", "Regions", "id", "region")
            .WithMultiLink("Clients", "id", "Projects", "client_id", "projects")
            .Build();

        private static Dictionary<string, object?> Op(string op, object? value) => new() { { op, value } };
        private static Dictionary<string, object?> Col(string column, string op, object? value) => new() { { column, Op(op, value) } };
        private static Dictionary<string, object?> Link(string link, Dictionary<string, object?> inner) => new() { { link, inner } };
        private static Dictionary<string, object?> Or(params object?[] branches) => new() { { "or", branches.ToList() } };
        private static Dictionary<string, object?> And(params object?[] branches) => new() { { "and", branches.ToList() } };

        private const string ClientsIn =
            "[Projects].[client_id] IN (SELECT DISTINCT [id] AS [joinid] FROM [Clients] WHERE ([Clients].[name] = @p1))";

        [Fact]
        public void Or_OwnColumnAndToOneLink_RendersTheLinkAsAnInPredicate_NoJoin()
        {
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(Col("name", "_eq", "acme"), Link("clients", Col("name", "_eq", "acme"))),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().BeEmpty("a join cannot be ORed");
            parts.Where.Should().Be($"(([Projects].[name] = @p0) OR (({ClientsIn})))");
            parts.Parameters.Select(p => p.Value).Should().Equal("acme", "acme");
            SqlSyntax.AssertValid($"SELECT * FROM [Projects] [Projects] WHERE {parts.Where}", "OR over a to-one link");
        }

        [Fact]
        public void And_ToOneLink_KeepsTheInnerJoinForm()
        {
            // Control for the fact above: the same link under AND still joins, so the
            // predicate form is the OR's doing and not a blanket change.
            var model = Model();
            var filter = TableFilter.FromObject(
                And(Col("name", "_eq", "acme"), Link("clients", Col("name", "_eq", "acme"))),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().StartWith(" INNER JOIN (SELECT DISTINCT [id] AS [joinid] FROM [Clients]");
            parts.Where.Should().Be("[Projects].[name] = @p0");
        }

        [Fact]
        public void Or_TraversedTableScope_IsAndedInsideTheInSubquery()
        {
            // The parent's own row scope (tenant, soft-delete, policy) is attached by
            // QueryTransformerService on the hop node; the predicate form must render it
            // inside the sub-query exactly as the join form does, or a tenant-B parent row
            // satisfies tenant A's OR branch.
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(Col("name", "_eq", "x"), Link("clients", Col("name", "_eq", "acme"))),
                model.GetTableFromDbName("Projects"));
            filter.Or[1].TraversedTableFilter = TableFilterFactory.Equals(model.GetTableFromDbName("Clients"), "tenant_id", 7);

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Where.Should().Be(
                "(([Projects].[name] = @p0) OR (([Projects].[client_id] IN (SELECT DISTINCT [id] AS [joinid] FROM [Clients] " +
                "WHERE ([Clients].[name] = @p2) AND ([Clients].[tenant_id] = @p1)))))");
            parts.Parameters.Select(p => p.Value).Should().Equal("x", "acme", 7);
        }

        [Fact]
        public void AndOfOrAndLink_TheOrBranchIsAPredicate_TheAndLinkStaysAJoin()
        {
            // _and: [ { _or: [own, clients] }, owner ]
            var model = Model();
            var filter = TableFilter.FromObject(
                And(
                    Or(Col("code", "_eq", "P1"), Link("clients", Col("name", "_eq", "acme"))),
                    Link("owner", Col("name", "_eq", "ann"))),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().Be(
                " INNER JOIN (SELECT DISTINCT [id] AS [joinid] FROM [People] WHERE ([People].[name] = @p2)) [j0] ON [j0].[joinid] = [Projects].[owner_id]");
            parts.Where.Should().Be($"(([Projects].[code] = @p0) OR (({ClientsIn})))");
            SqlSyntax.AssertValid($"SELECT * FROM [Projects] [Projects]{parts.Joins} WHERE {parts.Where}", "AND of an OR and a link");
        }

        [Fact]
        public void OrOfAndContainingLink_TheNestedLinkInheritsThePredicateForm()
        {
            // _or: [ { _and: [own, clients] }, own2 ] — the link sits two levels under the OR.
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(
                    And(Col("code", "_eq", "P1"), Link("clients", Col("name", "_eq", "acme"))),
                    Col("name", "_eq", "solo")),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().BeEmpty();
            parts.Where.Should().Be(
                $"(((([Projects].[code] = @p0) AND (({ClientsIn})))) OR ([Projects].[name] = @p2))");
            SqlSyntax.AssertValid($"SELECT * FROM [Projects] [Projects] WHERE {parts.Where}", "OR of an AND holding a link");
        }

        [Fact]
        public void Or_TwoHopLink_RendersTheSecondHopAsAJoinInsideTheSubquery()
        {
            // The AND path supports multi-hop traversal; under OR the outer hop is the
            // predicate and the inner hop joins inside its sub-query.
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(Col("code", "_eq", "P1"), Link("clients", Link("region", Col("label", "_eq", "north")))),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().BeEmpty();
            parts.Where.Should().Be(
                "(([Projects].[code] = @p0) OR (([Projects].[client_id] IN (SELECT DISTINCT [id] AS [joinid] FROM [Clients] " +
                "INNER JOIN (SELECT DISTINCT [id] AS [joinid] FROM [Regions] WHERE ([Regions].[label] = @p1)) [j] " +
                "ON [j].[joinid] = [Clients].[region_id]))))");
            SqlSyntax.AssertValid($"SELECT * FROM [Projects] [Projects] WHERE {parts.Where}", "OR over a two-hop link");
        }

        [Fact]
        public void Or_ToManyLink_IsRefusedWithTheOneToManyHint()
        {
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(Col("name", "_eq", "acme"), Link("projects", Col("name", "_eq", "P"))),
                model.GetTableFromDbName("Clients"));

            var act = () => filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Clients");

            act.Should().Throw<BifrostExecutionError>()
                .WithMessage("*unknown single-link relationship 'projects'*one-to-many relationship*");
        }

        [Fact]
        public void Or_SingleBranch_KeepsTheJoinForm()
        {
            // An OR of one branch is that branch: nothing to OR against, so the join stays.
            var model = Model();
            var filter = TableFilter.FromObject(
                Or(Link("clients", Col("name", "_eq", "acme"))),
                model.GetTableFromDbName("Projects"));

            var parts = filter.RenderParts(model, Dialect, new SqlParameterCollection(), "Projects");

            parts.Joins.Should().Contain(" INNER JOIN (");
            parts.Where.Should().BeEmpty();
        }
    }
}
