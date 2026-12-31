using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// What is wrong with a table's computed columns is refused at model load, under the metadata key
/// that declares the column.
/// </summary>
public sealed class ComputedColumnConfigTests
{
    [Fact]
    public void Validate_ExpressionWithAnUnknownColumn_IsReportedUnderComputedExpr()
    {
        Problems((MetadataKeys.Computed.Expression, "x:String:UPPER(nope)")).Should().Equal(
            "  dbo.Orders [computed-expr]: 'nope' - computed column 'x' references a column that does not exist");
    }

    [Fact]
    public void Validate_ExpressionThatDoesNotParse_IsReportedUnderComputedExpr()
    {
        Problems((MetadataKeys.Computed.Expression, "x:Float:Total * 2")).Should().Equal(
            "  dbo.Orders [computed-expr]: 'x:Float:Total * 2' - Computed expression contains an unsupported character '*'.");
    }

    /// <summary>
    /// Every key is parsed by itself: a bad expression neither takes another key's name nor hides
    /// the other key's problem.
    /// </summary>
    [Fact]
    public void Validate_ProblemsInTwoKeys_AreEachReportedUnderTheirOwn()
    {
        Problems(
            (MetadataKeys.Computed.Provider, "score:Int:risk:depends=nope"),
            (MetadataKeys.FileStorage.Folder, "docs:JSON:local:folder=a,depends=gone"),
            (MetadataKeys.Computed.Expression, "x:Float:Total * 2")).Should().BeEquivalentTo(
            "  dbo.Orders [computed-expr]: 'x:Float:Total * 2' - Computed expression contains an unsupported character '*'.",
            "  dbo.Orders [computed-plugin]: 'nope' - computed column 'score' references a column that does not exist",
            "  dbo.Orders [file-folder]: 'gone' - computed column 'docs' references a column that does not exist");
    }

    private static string[] Problems(params (string Key, string Value)[] metadata) => Problems(rawSql: false, metadata);

    private static string[] Problems(bool rawSql, (string Key, string Value)[] metadata)
    {
        var fixture = DbModelTestFixture.Create();
        if (rawSql)
            fixture = fixture.WithModelMetadata(MetadataKeys.RawSql.Enabled, "enabled");
        var model = fixture
            .WithTable("Orders", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("Name", "nvarchar").WithColumn("Total", "decimal");
                foreach (var (key, value) in metadata)
                    t.WithMetadata(key, value);
            })
            .Build();
        try
        {
            ModelConfigValidator.Validate(model);
            return Array.Empty<string>();
        }
        catch (ModelConfigValidationException ex)
        {
            return ex.Message.Split(Environment.NewLine).Skip(1).ToArray();
        }
    }
}
