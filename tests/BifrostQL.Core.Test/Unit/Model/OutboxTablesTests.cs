using BifrostQL.Core.Model;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>Which tables a model treats as the outbox, whether it serves them, and that the writer still finds them.</summary>
public sealed class OutboxTablesTests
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
        var outboxes = new OutboxTables(rules);
        var model = DbModel.FromTables(
            [Table("dbo", "orders", "id", "org"), Table("dbo", "events", Contract)], rules, Array.Empty<DbForeignKey>(), null, SignInTables.None, outboxes);

        var advisories = outboxes.Advisories(model, null).Concat(ModelConfigValidator.PolicyAdvisories(model)
            .Where(a => a.Contains("dbo.events"))).ToList();

        if (reported is null)
            advisories.Should().BeEmpty();
        else
            advisories.Should().ContainSingle().Which.Should().Contain(reported).And.Contain("dbo.events");
    }

    private static DbModel Model(string[] rules, string[] hostReferences, params DbTable[] tables)
    {
        var loader = new MetadataLoader(rules);
        return DbModel.FromTables(
            [.. tables], loader, Array.Empty<DbForeignKey>(), null, SignInTables.None, new OutboxTables(loader, hostReferences));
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
