using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// A validation rule the server cannot apply fails model load, named with its table, column and
/// key. It used to load, and every write with a value then answered a database error.
/// </summary>
public sealed class ValidationRuleConfigTests
{
    [Theory]
    [InlineData(@"(a)\1")]
    [InlineData("(?=a)a")]
    [InlineData("(?<!b)a")]
    [InlineData("(?>a+)b")]
    public void Validate_PatternTheMatcherDoesNotSupport_FailsLoad(string pattern)
    {
        Problems(MetadataKeys.Validation.Pattern, pattern).Should().Equal(
            $"  dbo.Users.Code [pattern]: '{pattern}' - the pattern uses a construct the linear-time matcher does not " +
            "support: a backreference, a lookahead, a lookbehind, an atomic group or a conditional.");
    }

    [Fact]
    public void Validate_PatternThatDoesNotCompile_FailsLoad()
    {
        Problems(MetadataKeys.Validation.Pattern, "(").Should().ContainSingle()
            .Which.Should().StartWith("  dbo.Users.Code [pattern]: '(' - the pattern does not compile: ");
    }

    [Fact]
    public void Validate_UsablePattern_Loads()
        => Problems(MetadataKeys.Validation.Pattern, "^[A-Z]{3}$").Should().BeEmpty();

    /// <summary>With validation off the server never matches the pattern; clients still read it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Validate_UnsupportedPattern_WithValidationOff_Loads(bool onTable)
        => Problems(MetadataKeys.Validation.Pattern, "(?=a)a", offOnTable: onTable, offOnColumn: !onTable).Should().BeEmpty();

    [Theory]
    [InlineData(MetadataKeys.Validation.MinLength)]
    [InlineData(MetadataKeys.Validation.MaxLength)]
    public void Validate_LengthThatIsNoPositiveInteger_FailsLoad(string key)
    {
        Problems(key, "ten").Should().Equal(
            $"  dbo.Users.Code [{key}]: Metadata '{key}' must be a positive integer, but was 'ten'.");
    }

    private static string[] Problems(string key, string value, bool offOnTable = false, bool offOnColumn = false)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("Code", "nvarchar")
                    .WithColumnMetadata("Code", key, value);
                if (offOnTable)
                    t.WithMetadata(MetadataKeys.Validation.Server, "off");
                if (offOnColumn)
                    t.WithColumnMetadata("Code", MetadataKeys.Validation.Server, "off");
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
