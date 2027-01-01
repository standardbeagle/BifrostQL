using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// A bare name two schemas both define cannot be resolved by guessing; the caller
    /// addresses it as <c>schema.name</c> instead. The pre-fix FirstOrDefault silently bound the caller's
    /// operation to whichever schema's table enumerated first — with THAT table's
    /// policy/tenant scope — the same silent mis-binding DbModel.GetTableFromDbName
    /// fails fast on. Every ToolJson resolver must answer the ambiguity instead.
    /// </summary>
    public sealed class ToolJsonAmbiguityTests
    {
        private static DbTable Table(string schema, string name, string? policyActions = null)
        {
            var columns = new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", OrdinalPosition = 1, IsPrimaryKey = true },
            };
            return new DbTable
            {
                DbName = name,
                GraphQlName = name,
                NormalizedName = name,
                TableSchema = schema,
                TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(c => c.DbName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
                Metadata = policyActions is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?> { [MetadataKeys.Policy.Actions] = policyActions },
            };
        }

        private static IDbModel ModelWithDuplicateName() => new DbModel
        {
            Tables = [Table("dbo", "items"), Table("sales", "items")],
            Metadata = new Dictionary<string, object?>(),
        };

        [Fact]
        public void ResolveTable_ThrowsOnACrossSchemaDuplicateName()
        {
            var model = ModelWithDuplicateName();
            var userContext = new Dictionary<string, object?>();
            var visible = SchemaReadVisibility.Project(model, userContext);

            var viaContext = () => ToolJson.ResolveTable(model, userContext, "items", PolicyAction.Update);
            var viaVisible = () => ToolJson.ResolveVisibleTable(model, visible, "items");

            viaContext.Should().Throw<ToolPromptException>().WithMessage("*ambiguous*");
            viaVisible.Should().Throw<ToolPromptException>().WithMessage("*ambiguous*");
        }

        [Fact]
        public void ResolveVisibleTable_ThrowsOnACrossSchemaDuplicateName()
        {
            var model = ModelWithDuplicateName();
            var visible = SchemaReadVisibility.Project(model, new Dictionary<string, object?>());

            var act = () => ToolJson.ResolveVisibleTable(model, visible, "items");

            act.Should().Throw<ToolPromptException>().WithMessage("*ambiguous*");
        }

        [Fact]
        public void DuplicateName_WithExactlyOneReadableCandidate_ResolvesToIt()
        {
            // A caller who may read only ONE of the two same-named tables can only mean
            // that one: the tools stay usable, agree across raw and visible resolution,
            // and the refusal path never reveals the hidden twin.
            var readable = Table("dbo", "items");
            var hidden = Table("sales", "items", policyActions: "create"); // read denied
            var model = new DbModel { Tables = [readable, hidden], Metadata = new Dictionary<string, object?>() };
            var userContext = new Dictionary<string, object?>();
            var visible = SchemaReadVisibility.Project(model, userContext);

            ToolJson.ResolveTable(model, userContext, "items", PolicyAction.Update).Should().BeSameAs(readable);
            ToolJson.ResolveVisibleTable(model, visible, "items").Table.Should().BeSameAs(readable);
        }

        [Fact]
        public void DuplicateName_WithNoReadableCandidate_AnswersUnknownTable_NotAmbiguous()
        {
            // Zero readable candidates: "ambiguous" would disclose that TWO hidden tables
            // share the name. The caller gets the visibility-scoped unknown-table prompt,
            // indistinguishable from a name that does not exist (invariant 4).
            var model = new DbModel
            {
                Tables = [Table("dbo", "items", policyActions: "create"), Table("sales", "items", policyActions: "create")],
                Metadata = new Dictionary<string, object?>(),
            };
            var userContext = new Dictionary<string, object?>();

            var act = () => ToolJson.ResolveTable(model, userContext, "items", PolicyAction.Update);

            act.Should().Throw<ToolPromptException>()
                .WithMessage("*Unknown table*").And.Message.Should().NotContain("ambiguous");
        }

        [Theory]
        [InlineData("items", PolicyAction.Create, true)]
        [InlineData("sales.items", PolicyAction.Create, true)]
        [InlineData("items", PolicyAction.Delete, false)]
        [InlineData("sales.items", PolicyAction.Delete, false)]
        public void AWriteOnlyTable_ResolvesForTheActionItsPolicyGrants(string name, PolicyAction action, bool resolves)
        {
            var table = Table("sales", "items", policyActions: "create");
            var model = new DbModel { Tables = [table], Metadata = new Dictionary<string, object?>() };

            var act = () => ToolJson.ResolveTable(model, new Dictionary<string, object?>(), name, action);

            if (resolves) act().Should().BeSameAs(table);
            else act.Should().Throw<ToolPromptException>().WithMessage("*Unknown table*");
        }

        [Fact]
        public void ADottedTableName_ResolvesWhenTheQualifiedReadingIsClosedToTheCaller()
        {
            var closed = Table("hr", "items", policyActions: "create");
            var dotted = Table("dbo", "hr.items");
            var model = new DbModel { Tables = [closed, dotted], Metadata = new Dictionary<string, object?>() };

            ToolJson.ResolveTable(model, new Dictionary<string, object?>(), "hr.items", PolicyAction.Update)
                .Should().BeSameAs(dotted);
        }

        [Fact]
        public void UniqueBareName_StillResolves()
        {
            var only = Table("dbo", "orders");
            var model = new DbModel { Tables = [only], Metadata = new Dictionary<string, object?>() };
            var visible = SchemaReadVisibility.Project(model, new Dictionary<string, object?>());

            ToolJson.ResolveTable(model, new Dictionary<string, object?>(), "orders", PolicyAction.Update).Should().BeSameAs(only);
            ToolJson.ResolveVisibleTable(model, visible, "orders").Table.Should().BeSameAs(only);
        }

        [Fact]
        public void QualifiedName_ResolvesTheExactTable_OnEveryResolver()
        {
            // The unknown-table list and resource URIs offer 'sales.items' for a shared name
            // (SchemaReadVisibility.ClientName). The data tools must accept what they list, or
            // the caller is sent a name that never resolves.
            var dbo = Table("dbo", "items");
            var sales = Table("sales", "items");
            var model = new DbModel { Tables = [dbo, sales], Metadata = new Dictionary<string, object?>() };
            var userContext = new Dictionary<string, object?>();
            var visible = SchemaReadVisibility.Project(model, userContext);

            ToolJson.ResolveTable(model, userContext, "sales.items", PolicyAction.Update).Should().BeSameAs(sales);
            ToolJson.ResolveTable(model, userContext, "dbo.items", PolicyAction.Update).Should().BeSameAs(dbo);
            ToolJson.ResolveVisibleTable(model, visible, "sales.items").Table.Should().BeSameAs(sales);

            foreach (var listed in visible.Select(v => SchemaReadVisibility.ClientName(visible, v.Table)))
                ToolJson.ResolveVisibleTable(model, visible, listed).Should().NotBeNull();
        }

        [Fact]
        public void AmbiguousBareName_NamesTheQualifiedFormToUse()
        {
            var model = ModelWithDuplicateName();
            var visible = SchemaReadVisibility.Project(model, new Dictionary<string, object?>());

            var act = () => ToolJson.ResolveVisibleTable(model, visible, "items");

            act.Should().Throw<ToolPromptException>().WithMessage("*'schema.name'*");
        }
    }
}
