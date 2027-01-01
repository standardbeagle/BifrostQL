using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>Which tables a model treats as its own, whether it serves them, and that the writer still finds them.</summary>
public sealed class EngineTablesTests
{
    private static readonly string[] Contract = MetadataKeys.Cdc.OutboxColumns.ToArray();

    [Theory]
    [InlineData("dbo.events")]
    [InlineData("DBO.Events")]
    [InlineData("events")]
    public void TheConfiguredOutbox_IsClosed_AndItsWriterFindsIt(string reference)
    {
        var model = Model([$":root {{ outbox-table: {reference} }}"], [], Table("dbo", "orders", "id"), Table("dbo", "events", Contract));

        model.Tables.Select(t => t.DbName).Should().Equal("orders");
        ModelTableReference.Find(model, reference)!.DbName.Should().Be("events");
        ModelTableReference.Find(model, "dbo.events2").Should().BeNull();
        FluentActions.Invoking(() => model.GetTableFromDbName("dbo", "events")).Should().Throw<Exception>("no client name reaches it");
    }

    /// <summary>A reference without a schema means the table it meant before: the one that is served.</summary>
    [Fact]
    public void ABareReference_PrefersTheTableTheRulesDoNotHide()
    {
        var model = Model([":root { outbox-table: events }", "archive.events { visibility: hidden }"], [],
            Table("archive", "events", Contract), Table("dbo", "events", Contract));

        ModelTableReference.Find(model, "events")!.TableSchema.Should().Be("dbo");
    }

    [Fact]
    public void AnOutboxTheRulesHide_IsStillFoundByItsWriter()
    {
        var model = Model([":root { outbox-table: dbo.events }", "dbo.events { visibility: hidden }"], [], Table("dbo", "events", Contract));

        ModelTableReference.Find(model, "dbo.events").Should().NotBeNull();
    }

    [Theory]
    [InlineData("dbo.events", "dbo")]
    [InlineData("events", "dbo,sales")]
    public void AnOutboxTheHostKnows_IsClosed_InTheSchemasTheNameFits(string reference, string closed)
    {
        var model = Model([], [reference], Table("dbo", "events", Contract), Table("sales", "events", Contract));

        string.Join(",", model.HiddenTables.Select(t => t.TableSchema)).Should().Be(closed);
        ModelTableReference.Find(model, "dbo.events").Should().BeNull("this model configures no outbox of its own");
    }

    /// <summary>Another endpoint may serve another database, where the name means something else.</summary>
    [Fact]
    public void ATableOfThatNameWithoutTheOutboxColumns_IsServed()
    {
        var model = Model([], ["dbo.events"], Table("dbo", "events", "id", "title", "starts_at"));

        model.Tables.Should().ContainSingle();
    }

    /// <summary>A name in the endpoint's own database is that table; another endpoint's name needs the columns too.</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void AReferenceOfAnotherKind_ClosesItsTable(bool isOwn, bool hasColumns, bool closed)
    {
        var calls = new EngineTable("the call log", "the calls", ["source", "payload"]);
        var loader = new MetadataLoader([]);
        string[] columns = hasColumns ? ["id", "source", "payload"] : ["id", "title"];

        var model = DbModel.FromTables([Table("dbo", "calls", columns)], loader, Array.Empty<DbForeignKey>(), null, SignInTables.None,
            new EngineTables(loader, [new EngineTableReference(calls, "dbo.calls", isOwn)]));

        model.HiddenTables.Should().HaveCount(closed ? 1 : 0);
        EngineTables.KindOf(model, model.Tables.Concat(model.HiddenTables).Single()).Should().Be(closed ? calls : null);
    }

    [Theory]
    [InlineData("dbo.calls { visibility: hidden }", 0)]
    [InlineData("dbo.calls { policy-actions: read }", 1)]
    [InlineData("dbo.calls { visibility: visible }", 0)]
    public void OnlyListedActionsWithoutOpening_AreReportedForAnotherKind(string rule, int count)
    {
        var loader = new MetadataLoader(["dbo.orders { tenant-filter: org; emit-events: insert }", rule]);
        var tables = new EngineTables(loader, [new EngineTableReference(new EngineTable("the call log", "the calls", ["id"]), "dbo.calls", true)]);
        var model = DbModel.FromTables(
            [Table("dbo", "orders", "id", "org"), Table("dbo", "calls", "id")], loader, Array.Empty<DbForeignKey>(), null, SignInTables.None, tables);

        tables.Advisories(model, null).Should().HaveCount(count);
    }

    [Fact]
    public void AWildcardOperationIdRule_DoesNotRefuseTheClosedOutbox()
    {
        var model = Model(
            [":root { outbox-table: dbo.events }", "dbo.* { operation-id: required }", "dbo.notes { visibility: hidden }"], [],
            Table("dbo", "events", Contract), Table("dbo", "notes", "id"));

        FluentActions.Invoking(() => ModelConfigValidator.Validate(model)).Should().Throw<ModelConfigValidationException>()
            .Which.Message.Should().Contain("dbo.notes [operation-id]", "control").And.NotContain("dbo.events [operation-id]");
    }

    [Theory]
    [InlineData("dbo.events { policy-actions: read }", "is not served")]
    [InlineData("dbo.events { policy-actions: read; visibility: hidden }", null)]
    [InlineData("dbo.* { policy-actions: read }", null)]
    [InlineData("dbo.events { policy-default: deny }", null)]
    [InlineData("dbo.events { visibility: visible }", "served without a tenant-filter")]
    [InlineData("dbo.events { visibility: visible; tenant-filter: tenant }", null)]
    public void RulesThatDoNotDoWhatTheySay_AreReported(string rule, string? reported)
    {
        var rules = new MetadataLoader([":root { outbox-table: dbo.events }", "dbo.orders { tenant-filter: org; emit-events: insert }", rule]);
        var outboxes = new EngineTables(rules);
        var model = DbModel.FromTables(
            [Table("dbo", "orders", "id", "org"), Table("dbo", "events", Contract)], rules, Array.Empty<DbForeignKey>(), null, SignInTables.None, outboxes);

        var advisories = outboxes.Advisories(model, null).Concat(ModelConfigValidator.PolicyAdvisories(model)
            .Where(a => a.Contains("dbo.events"))).ToList();

        if (reported is null)
            advisories.Should().BeEmpty();
        else
            advisories.Should().ContainSingle().Which.Should().Contain(reported).And.Contain("dbo.events");
    }

    /// <summary>The release pass of an endpoint without undo ends the holds another endpoint's writes began.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("visible")]
    public void TheUndoStore_IsFoundByItsEngines_AndNoPurgeWritesIt(string? visibility)
    {
        string[] rules = visibility is null ? [] : [$"dbo.change_sets {{ visibility: {visibility} }}"];
        var model = Model(rules, [], Table("dbo", "orders", "id"), UndoTable("change_sets"), UndoTable("change_set_deltas"));

        model.Tables.Select(t => t.DbName).Should().Equal(visibility is null ? ["orders"] : ["orders", "change_sets"]);
        foreach (var name in new[] { "change_sets", "change_set_deltas" })
        {
            var store = ModelTableReference.Find(model, name);
            store.Should().NotBeNull(name);
            FluentActions.Invoking(() => TableMutationPipeline.GuardNotHistoryTarget(store!, model, byEngine: true))
                .Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        }
    }

    /// <summary>Every read of <c>change_set_deltas</c> is refused in such a model, so it stays in it and no rule is asked.</summary>
    [Theory]
    [InlineData("dbo.change_sets { policy-actions: read }", true)]
    [InlineData("dbo.change_sets { visibility: visible }", true)]
    [InlineData("*.change_sets { policy-actions: read }", false)]
    [InlineData("dbo.change_sets { tenant-filter: tenant }", false)]
    public void AModelWithADeferrableTable_ServesChangeSetsWhereARuleNamesThem(string rule, bool served)
    {
        var model = Model(["dbo.orders { deferrable: enabled; undo-window: 1h }", rule], [],
            Table("dbo", "orders", "id"), UndoTable("change_sets"), UndoTable("change_set_deltas"));

        model.Tables.Select(t => t.DbName).Should().BeEquivalentTo(
            served ? ["orders", "change_sets", "change_set_deltas"] : new[] { "orders", "change_set_deltas" });
        model.EngineTables.Keys.Select(t => t.DbName).Should().Equal("change_sets");
    }

    private static DbTable UndoTable(string name) => Table("dbo", name, (name == "change_sets"
        ? MetadataKeys.Deferred.ChangeSet.Columns : MetadataKeys.Deferred.ChangeSetDelta.Columns).ToArray());

    private static DbModel Model(string[] rules, string[] hostReferences, params DbTable[] tables)
    {
        var loader = new MetadataLoader(rules);
        return DbModel.FromTables(
            [.. tables], loader, Array.Empty<DbForeignKey>(), null, SignInTables.None, new EngineTables(
                loader, [.. hostReferences.Select(r => new EngineTableReference(EngineTable.Outbox, r))]));
    }

    private static DbTable Table(string schema, string name, params string[] columnNames)
    {
        var columns = columnNames.Select((column, i) => new ColumnDto
        {
            TableSchema = schema, TableName = name, ColumnName = column, GraphQlName = column, NormalizedName = column,
            DataType = column == "id" ? "int" : "nvarchar", IsPrimaryKey = column == "id", OrdinalPosition = i + 1,
        }).ToList();
        return new DbTable
        {
            DbName = name, GraphQlName = schema + "_" + name, NormalizedName = name, TableSchema = schema, TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase),
            GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
        };
    }
}
