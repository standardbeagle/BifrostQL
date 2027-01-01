using BifrostQL.Core.Model;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>Which table a <c>schema.name</c> or a bare name means.</summary>
public sealed class ModelTableReferenceTests
{
    private static readonly IDbTable[] Tables =
    [
        Table("dbo", "Order.Details"), Table("dbo", "orders"), Table("sales", "invoices"), Table("", "notes"), Table("", "note.lines"),
        Table("a.b", "parts"),
    ];

    [Theory]
    [InlineData("dbo.Order.Details", "dbo", "Order.Details")]
    [InlineData(" DBO.order.details ", "dbo", "Order.Details")]
    [InlineData("dbo.orders", "dbo", "orders")]
    [InlineData("orders", "dbo", "orders")]
    [InlineData("a.b.parts", "a.b", "parts")]
    [InlineData("notes", "", "notes")]
    [InlineData(".notes", "", "notes")]
    [InlineData(".note.lines", "", "note.lines")]
    public void AReference_MeansTheTable(string reference, string schema, string name)
    {
        var found = ModelTableReference.Find(Tables, reference);

        found.Should().NotBeNull();
        (found!.TableSchema, found.DbName).Should().Be((schema, name));
    }

    [Theory]
    [InlineData("dbo.invoices")]
    [InlineData("sales.Order.Details")]
    [InlineData("Order.Details")]
    [InlineData("Details")]
    [InlineData("dbo.Details")]
    [InlineData("dbo.notes")]
    [InlineData("b.parts")]
    [InlineData("")]
    public void AReferenceToNoTable_FindsNone_InAnyOtherSchema(string reference)
        => ModelTableReference.Find(Tables, reference).Should().BeNull();

    private static IDbTable Table(string schema, string name) => new DbTable
    {
        DbName = name, GraphQlName = name.Replace('.', '_'), NormalizedName = name, TableSchema = schema, TableType = "BASE TABLE",
        ColumnLookup = new Dictionary<string, ColumnDto>(), GraphQlLookup = new Dictionary<string, ColumnDto>(),
    };
}
