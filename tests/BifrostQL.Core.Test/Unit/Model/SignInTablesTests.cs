using BifrostQL.Core.Model;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>Which sign-in tables a model serves, by schema, letter case and configured names.</summary>
public sealed class SignInTablesTests
{
    private static readonly SignInTable People = new("People", "Secret_Digest", "Groups");

    [Fact]
    public void ARule_OpensTheTableInTheSchemaItNames_Only()
    {
        var model = Model(["HR.people { visibility: visible }"], Table("hr"), Table("sales"));

        model.Tables.Select(t => t.TableSchema).Should().Equal("hr");
        var table = model.Tables.Single();
        table.ColumnLookup["secret_digest"].GetMetadataValue("visibility").Should().Be("hidden");
        table.ColumnLookup["groups"].GetMetadataValue("write-requires").Should().Be("");
        table.ColumnLookup["name"].GetMetadataValue("write-requires").Should().BeNull("control");
    }

    [Theory]
    [InlineData("hr.people.secret_digest { visibility: visible }")]
    [InlineData("hr.people.* { visibility: visible }")]
    public void NoColumnRule_ShowsThePasswordColumn(string rule)
    {
        var model = Model(["hr.people { visibility: visible }", rule], Table("hr"));

        model.Tables.Single().ColumnLookup["secret_digest"].GetMetadataValue("visibility").Should().Be("hidden");
    }

    [Fact]
    public void AWriterTheOperatorNames_IsKept()
    {
        var model = Model(["hr.people { visibility: visible }", "hr.people.groups { write-requires: hr-admin }"], Table("hr"));

        model.Tables.Single().ColumnLookup["groups"].GetMetadataValue("write-requires").Should().Be("hr-admin");
    }

    [Theory]
    [InlineData("dbo.people { visibility: visible }", true)]
    [InlineData("hr.people { visibility: visible }", false)]
    [InlineData("hr.people { visibility: hidden }", false)]
    [InlineData("*.people { visibility: visible }", false)]
    public void ARuleThatNamesAnotherSchema_IsReported(string rule, bool reported)
    {
        var advisory = new SignInTables([People], new MetadataLoader([rule])).SchemaAdvisory([Table("hr")], null);

        if (reported)
            advisory.Should().Contain("'hr.people'").And.Contain("names another schema");
        else
            advisory.Should().BeNull();
    }

    private static DbModel Model(string[] rules, params DbTable[] tables)
    {
        var loader = new MetadataLoader(rules);
        return DbModel.FromTables([.. tables], loader, Array.Empty<DbForeignKey>(), null, new SignInTables([People], loader));
    }

    private static DbTable Table(string schema)
    {
        var columns = new[] { "id", "name", "secret_digest", "groups" }.Select((name, i) => new ColumnDto
        {
            TableSchema = schema, TableName = "people", ColumnName = name, GraphQlName = name, NormalizedName = name,
            DataType = name == "id" ? "int" : "nvarchar", IsPrimaryKey = name == "id", OrdinalPosition = i + 1,
        }).ToList();
        return new DbTable
        {
            DbName = "people", GraphQlName = schema + "_people", NormalizedName = "people", TableSchema = schema, TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase),
            GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
        };
    }
}
